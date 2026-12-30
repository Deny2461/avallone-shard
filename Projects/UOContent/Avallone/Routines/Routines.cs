using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Server.Avallone.AI;
using Server.Avallone.Townsfolk;
using Server.Commands;
using Server.Logging;
using Server.Mobiles;
using Server.Network;
using Server.Items;

namespace Server.Avallone.Routines;

// What one routine resident is doing now. RAM only: a restart starts each from where it stands.
public sealed class RoutineState
{
    public RoutineResident Def;
    public BaseCreature Mobile;
    public string Place;              // spot key it should be at now (the home key when home)
    public int Block = -1;            // index into Def.Blocks, -1 at home
    public string Kind;               // the block's kind, null at home
    public Point3D Goal;
    public Direction? Face;
    public RoutineTask Task;          // the task in hand at the place
    public int TaskIndex;
    public int TaskStayMs;
    public Point3D Hop;          // a stroll stop between tasks (Zero = at a task)
    public int HopsLeft;
    public int TaskTries;
    public long TaskSince;            // tick it reached the task in hand; 0 = still on the way to it
    public bool TaskActed;
    public List<Point3D> Stones;
    public int StoneAt;
    public bool Arrived;
    public DateTime HoldUntil;
    public int SceneDay = -1;         // the game day and block whose scene chance was used
    public int SceneBlock = -1;
    public string Missing;            // why it cannot get there (logged once per place)

    public void Arrive() => Arrived = true;

    public void NoWay(string why)
    {
        if (Missing != Place)
        {
            Missing = Place;
            Routines.Log.Warning("Routines: {Key} cannot reach {Place} - {Why}; it waits", Def.Key, Place, why);
        }
    }
}

// The controller (2026-12-27): one per shard, ticking once a second. For each resident in the file it works out where
// the morning plan wants it, lends it a ResidentAI while that is away from home, and hands the stock AI back at home.
// With no player near (its sector asleep) the morning moves on paper: the resident is moved only where no player -
// hidden, dead or staff included - is within ViewRange of either end, so nobody ever sees one appear.
// Switches (modernuo.json), all off by default: avallone.routines.enabled; avallone.routines.talk (greetings and
// scenes). Greetings and scenes take the town's turn shared with the residents' passing lines.
public static class Routines
{
    internal static readonly ILogger Log = LogFactory.GetLogger(typeof(Routines));

    public const double TravelPace = 0.42;   // seconds a step: the wanderers' walking pace (just slower than the walk animation)
    private const int ViewRange = 24;        // a client sees 18; margin
    private const int SpeakRange = 5;
    private const int HopStayMin = 4;        // real seconds at a stroll stop
    private const int HopStayMax = 12;
    private const int HopReach = 28;         // inside the stock pathfinder's reach from wherever it stands
    private const int WatchRange = 10;
    private static int TalkLines => 2 + Roll(3);   // an AI-written talk: the answer and one to three more lines

    private const string FilePath = "Data/Avallone/routines.json";
    private const string RoutesPath = "Data/Avallone/routine-routes.json";

    public static bool Enabled { get; private set; }
    public static bool TalkOn { get; private set; }
    public static int GreetOneIn { get; private set; } = 3;
    public static int SceneOneIn { get; private set; } = 2;
    public static TimeSpan GreetQuiet { get; private set; } = TimeSpan.FromMinutes(30);
    public static TimeSpan GreetReroll { get; private set; } = TimeSpan.FromMinutes(5);
    public static int TalkGapSeconds { get; private set; } = 90;   // in one town, NPC-to-NPC talk no closer than this

    internal static RoutineFile File;
    internal static RouteFile RoutesFile;
    private static readonly Dictionary<string, RoutineState> _states = new(StringComparer.Ordinal);
    internal static int ClockOffset;          // game minutes added by [Routine hour (staff, RAM only)

    internal static Func<int, int> Roll { get; set; } = n => Utility.Random(n);

    public static void Configure()
    {
        Enabled = ServerConfiguration.GetOrUpdateSetting("avallone.routines.enabled", false);
        TalkOn = ServerConfiguration.GetOrUpdateSetting("avallone.routines.talk", false);
        GreetOneIn = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.routines.greetOneIn", 3), 1, 100);
        SceneOneIn = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.routines.sceneOneIn", 2), 1, 100);
        GreetQuiet = TimeSpan.FromMinutes(Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.routines.greetQuietMinutes", 30), 1, 1440));
        TalkGapSeconds = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.routines.talkGapSeconds", 90), 20, 3600);

        File = RoutineData.Read(Path.Combine(Core.BaseDirectory, FilePath));
        RoutesFile = RoutineData.ReadRoutes(Path.Combine(Core.BaseDirectory, RoutesPath));
        CommandSystem.Register("Routine", AccessLevel.Administrator, OnCommand);
    }

    public static void Initialize()
    {
        if (File == null)
        {
            if (Enabled)
            {
                Log.Warning("Routines: switched on but {Path} is missing or left out - routines stay off", FilePath);
            }

            return;
        }

        foreach (var r in File.Residents)
        {
            _states[r.Key] = new RoutineState { Def = r };
        }

        Log.Information("Routines: {Count} resident(s) in the file; {On}; routes {Routes}", _states.Count,
            Enabled ? "ON" : "off", RoutesFile == null ? "none" : $"{RoutesFile.Routes.Count} ({RoutesFile.Built})");

        Timer.StartTimer(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(1), Tick);
    }

    // ---- the plan --------------------------------------------------------------------------------------------------

    internal static void Now(RoutineResident r, Map map, out int minuteOfDay, out int day)
    {
        var town = File.Towns[r.Town];
        Server.Items.Clock.GetTime(map, town.ClockX, town.ClockY, out _, out _, out var total);
        total += ClockOffset;
        minuteOfDay = (total % 1440 + 1440) % 1440;
        day = (int)Math.Floor(total / 1440.0);
    }

    private static Point3D? HomeOf(RoutineResident r) =>
        File.Spots.TryGetValue(r.Home, out var s) ? s.Location : null;

    // ---- the tick ----------------------------------------------------------------------------------------------------

    private static bool _started;

    // Once, on the first tick (the residents are known by then, whatever order the start-up hooks ran in).
    private static void Start()
    {
        _started = true;
        if (Environment.GetEnvironmentVariable("AVALLONE_ROUTINE_BUILD") == "1")
        {
            BuildRoutes(); // dev rig only
        }

        // Left away from home by an earlier run (a save mid-morning, or routines switched off since). Nothing is moved
        // on a guess (Codex Routines 6; the owner's choice 2026-12-29): the log names them and staff send them with
        // [Routine home.
        if (!Enabled && File?.Spots != null)
        {
            foreach (var st in _states.Values)
            {
                var c = Residents.Find(st.Def.Key);
                if (c != null && HomeOf(st.Def) is { } home && !c.InRange(home, 6))
                {
                    Log.Warning("Routines: off, and {Key} is away from home at {At} - [Routine home sends it back", st.Def.Key, c.Location);
                }
            }
        }
    }

    // [Routine home, routines off: every resident away from home is set down at home, where no PLAYER can see either
    // end (staff may watch). One line per resident for whoever asked.
    internal static List<string> SendHome()
    {
        var said = new List<string>();
        if (Enabled)
        {
            said.Add("Routines are on: the residents walk home by themselves.");
            return said;
        }

        foreach (var st in _states.Values)
        {
            var c = Residents.Find(st.Def.Key);
            if (c == null || c.Map == null || c.Map == Map.Internal || HomeOf(st.Def) is not { } home)
            {
                said.Add($"{st.Def.Key}: not in the world.");
            }
            else if (!OnItsOwnMap(c))
            {
                said.Add($"{c.Name}: on another map than its spawner - left alone.");
            }
            else if (c.InRange(home, 6))
            {
                said.Add($"{c.Name}: at home.");
            }
            else if (SeenByPlayer(c.Map, c.Location) || SeenByPlayer(c.Map, home))
            {
                said.Add($"{c.Name}: a player can see it or its home - try again later.");
            }
            else if (PutUnseen(c, home))
            {
                said.Add($"{c.Name}: sent home.");
                Log.Information("Routines: {Key} sent home by staff (routines off)", st.Def.Key);
            }
            else
            {
                said.Add($"{c.Name}: its home spot is blocked.");
            }
        }

        return said;
    }

    private static bool SeenByPlayer(Map map, Point3D p)
    {
        foreach (var ns in map.GetClientsInRange(p, ViewRange))
        {
            if (ns.Mobile is { AccessLevel: AccessLevel.Player })
            {
                return true;
            }
        }

        return false;
    }

    // The spots are written for the map the resident was placed on; anywhere else the routine keeps its hands off.
    internal static bool OnItsOwnMap(BaseCreature c) => c.Spawner is not Item sp || sp.Map == c.Map;

    // The one way a resident is ever set down without walking (R5-03). The caller has made sure nobody can see either
    // end; this makes sure the tile is still fit to stand on - right level, nothing and nobody in the way. If it is
    // not, nothing happens and the caller waits.
    internal static bool PutUnseen(BaseCreature c, Point3D p)
    {
        var map = c.Map;
        if (map == null || map == Map.Internal || c.Location == p ||
            !map.CanSpawnMobile(p.X, p.Y, p.Z - 2, p.Z + 2, false, false, out var z))
        {
            return false;
        }

        c.MoveToWorld(new Point3D(p.X, p.Y, z), map);
        return true;
    }

    private static void Tick()
    {
        if (!_started)
        {
            Start();
        }

        foreach (var st in _states.Values)
        {
            try
            {
                Step(st);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Routines: {Key} - tick failed", st.Def.Key);
            }
        }

        if (Enabled && TalkOn)
        {
            Scenes();
        }
    }

    private static void Step(RoutineState st)
    {
        var c = Residents.Find(st.Def.Key);
        if (c == null || !c.Alive || c.Map == null || c.Map == Map.Internal || !OnItsOwnMap(c))
        {
            st.Mobile = null;
            return;
        }

        st.Mobile = c;
        var lent = c.AIObject is ResidentAI ai && ai.State == st;

        if (!Enabled && !lent)
        {
            return;   // off, and already on its stock AI
        }

        Now(st.Def, c.Map, out var minute, out var day);
        var block = -1;
        var place = Enabled ? RoutineData.PlaceAt(st.Def, minute, day, out block) : null;

        place ??= st.Def.Home;

        if (place != st.Place)
        {
            SetPlace(st, c, place, block);
        }

        // Home again: the stock AI back (its home wander), the routine's hold released.
        if (place == st.Def.Home && c.InRange(st.Goal, 6))   // the stock home wander keeps within 4
        {
            if (lent)
            {
                c.ChangeAIType(c.AI);
                Log.Information("Routines: {Key} is home; stock AI back", st.Def.Key);
            }

            return;
        }

        if (!lent)
        {
            c.UseAI(new ResidentAI(c, st));
        }

        OnPaper(st, c);

        if (Enabled && TalkOn)
        {
            Greet(st, c);
        }
    }

    private static void SetPlace(RoutineState st, BaseCreature c, string place, int block)
    {
        var spot = File.Spots[place];
        var from = NearestKnownPlace(st.Def, c.Location);
        st.Place = place;
        st.Block = block;
        st.Kind = block >= 0 ? st.Def.Blocks[block].Kind : null;
        st.Goal = spot.Location;
        st.Face = spot.Facing;
        st.TaskIndex = 0;
        st.Task = block >= 0 ? st.Def.Blocks[block].Tasks[0] : null;
        st.TaskStayMs = block >= 0 ? StayMs(st.Def.Blocks[block]) : 0;
        st.Hop = Point3D.Zero;
        st.HopsLeft = 0;
        st.TaskTries = 0;
        st.TaskSince = 0;
        st.TaskActed = false;
        st.Arrived = false;
        st.StoneAt = 0;
        st.Stones = Route(from, place);
        Log.Information("Routines: {Key} -> {Place} ({Kind}) from near {From}{Route}", st.Def.Key, place, st.Kind ?? "home",
            from, st.Stones == null ? "" : $", {st.Stones.Count} stones");
    }

    // The home or block spot nearest to where it stands: the start of the stored route.
    private static string NearestKnownPlace(RoutineResident r, Point3D at)
    {
        var best = r.Home;
        var bestD = double.MaxValue;
        foreach (var key in PlacesOf(r))
        {
            var p = File.Spots[key].Location;
            var d = Math.Sqrt(Math.Pow(p.X - at.X, 2) + Math.Pow(p.Y - at.Y, 2));
            if (d < bestD)
            {
                (best, bestD) = (key, d);
            }
        }

        return best;
    }

    private static IEnumerable<string> PlacesOf(RoutineResident r)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { r.Home };
        yield return r.Home;
        foreach (var b in r.Blocks)
        {
            foreach (var t in b.Tasks)
            {
                if (seen.Add(t.Spot))
                {
                    yield return t.Spot;
                }
            }
        }
    }

    private static List<Point3D> Route(string from, string to)
    {
        if (from == to || RoutesFile?.Routes == null || !RoutesFile.Routes.TryGetValue($"{from}>{to}", out var pts))
        {
            return null;   // close spots walk direct; a far one with no stored route waits (logged by the AI)
        }

        var list = new List<Point3D>(pts.Count);
        foreach (var p in pts)
        {
            list.Add(new Point3D(p[0], p[1], p[2]));
        }

        return list;
    }

    // ---- on paper ----------------------------------------------------------------------------------------------------

    private static void OnPaper(RoutineState st, BaseCreature c)
    {
        if (c.InRange(st.Goal, 2) || c.Map.GetSector(c.Location).Active || Seen(c.Map, c.Location))
        {
            return;   // close enough, or someone near enough that it walks for real
        }

        if (!Seen(c.Map, st.Goal))
        {
            if (!PutUnseen(c, st.Goal))
            {
                return;   // the spot is blocked just now: it waits where it is
            }

            st.Arrived = false;
            Log.Information("Routines: {Key} reached {Place} on paper (nobody near)", st.Def.Key, st.Place);
            return;
        }

        // Someone is at the far end: put it on the route just out of their sight, to walk in from there.
        if (st.Stones == null)
        {
            return;
        }

        for (var i = st.Stones.Count - 2; i >= st.StoneAt; i--)
        {
            if (!Seen(c.Map, st.Stones[i]))
            {
                if (!PutUnseen(c, st.Stones[i]))
                {
                    return;   // already on that stone, or it is blocked: nothing to do this tick
                }

                st.StoneAt = i;
                Log.Information("Routines: {Key} set on its way to {Place} out of sight (stone {Stone})", st.Def.Key, st.Place, i);
                return;
            }
        }
    }

    // Any client near: a player, hidden, dead or staff alike.
    internal static bool Seen(Map map, Point3D p)
    {
        foreach (var ns in map.GetClientsInRange(p, ViewRange))
        {
            if (ns.Mobile != null)
            {
                return true;
            }
        }

        return false;
    }

    // A visible, living player close enough to watch both, who can see at least one.
    private static bool Watched(Mobile a, Mobile b) => Watcher(a, b) != null;

    private static PlayerMobile Watcher(Mobile a, Mobile b)
    {
        foreach (var ns in a.Map.GetClientsInRange(a.Location, WatchRange))
        {
            if (ns.Mobile is PlayerMobile p && p.Alive && !p.Hidden && p.InRange(b, WatchRange) && (p.InLOS(a) || p.InLOS(b)))
            {
                return p;
            }
        }

        return null;
    }

    private static string WhereOf(RoutineState st) => st is { Block: >= 0 } ? st.Def.Blocks[st.Block].Where : null;

    internal static void Stuck(BaseCreature c, RoutineState st)
    {
        if (!Seen(c.Map, c.Location) && !Seen(c.Map, st.Goal) && PutUnseen(c, st.Goal))
        {
            Log.Information("Routines: {Key} stuck on the way to {Place}; moved there unseen", st.Def.Key, st.Place);
        }
        else
        {
            Log.Information("Routines: {Key} stuck on the way to {Place}; someone can see it, so it waits", st.Def.Key, st.Place);
        }
    }

    // Stand still: a player is talking with it, or a greeting or scene is under way.
    internal static bool Holding(BaseCreature c, RoutineState st) =>
        Conversation.HasPartner(c) || st.HoldUntil > Core.Now || Exchange.Involves(c);

    // ---- tasks at the place ------------------------------------------------------------------------------------------

    internal static RoutineSpot SpotOf(RoutineTask t) => File.Spots[t.Spot];

    private static int StayMs(RoutineBlock b) => 1000 * (b.StayMin + Roll(b.StayMax - b.StayMin + 1));

    internal static void NextTask(RoutineState st)
    {
        if (st.Block < 0)
        {
            return;
        }

        var b = st.Def.Blocks[st.Block];

        // Between tasks: one to three short strolls about the place (the owner, chat, 2026-12-28: they stood in one place;
        // more like a pachinko machine - let them move more, and more often).
        st.Hop = Point3D.Zero;
        if (b.Roam > 0 && st.HopsLeft > 0 && (st.Hop = PickHop(st, b)) != Point3D.Zero)
        {
            st.HopsLeft--;
            st.TaskStayMs = 1000 * (HopStayMin + Roll(HopStayMax - HopStayMin + 1));
            st.TaskTries = 0;
            st.TaskSince = 0;
            st.TaskActed = true;
            return;
        }

        st.HopsLeft = b.Roam > 0 ? 1 + Roll(3) : 0;
        if (b.Tasks.Count > 1)
        {
            var i = Roll(b.Tasks.Count - 1);
            st.TaskIndex = i >= st.TaskIndex ? i + 1 : i;   // never the same task twice running
        }

        st.Task = b.Tasks[st.TaskIndex];
        st.TaskStayMs = StayMs(b);
        st.TaskTries = 0;
        st.TaskSince = 0;
        st.TaskActed = false;
    }

    // A stroll stop: a road, dock or pier tile near the place that it can walk to from here, and from which every task
    // of the block is still inside the pathfinder's reach. Never indoors, never off the roads.
    internal static Func<RoutineState, RoutineBlock, Point3D> PickHop { get; set; } = FindHop;

    internal static Point3D FindHop(RoutineState st, RoutineBlock b)
    {
        var c = st.Mobile;
        var map = c?.Map;
        if (map == null || map == Map.Internal)
        {
            return Point3D.Zero;
        }

        var centre = File.Spots[b.Tasks[0].Spot].Location;
        for (var i = 0; i < 12; i++)
        {
            var x = centre.X - b.Roam + Roll(2 * b.Roam + 1);
            var y = centre.Y - b.Roam + Roll(2 * b.Roam + 1);
            if (!RoadRoutes.IsRoad(map, x, y) || !map.CanSpawnMobile(x, y, c.Z - 12, c.Z + 12, false, false, out var z))
            {
                continue;
            }

            var p = new Point3D(x, y, z);
            if (c.InRange(p, 3) || !c.InRange(p, HopReach) || b.Tasks.Exists(t => !Utility.InRange(File.Spots[t.Spot].Location, p, HopReach)) ||
                !new MovementPath(c, p).Success)
            {
                continue;
            }

            return p;
        }

        return Point3D.Zero;
    }

    // Arrived at a stroll stop: a greeting for whoever is beside it.
    internal static void AtHop(BaseCreature c, RoutineState st)
    {
        if (Enabled && TalkOn)
        {
            Greet(st, c, true);
        }
    }

    // The host of a meeting goes to its spot and stays there while the visitor's break lasts.
    private static void Summon(RoutineState h, string spot)
    {
        if (h.Block < 0 || (h.Task?.Spot == spot && h.Hop == Point3D.Zero))
        {
            if (h.Task?.Spot == spot)
            {
                h.TaskStayMs = Math.Max(h.TaskStayMs, (int)Math.Min(int.MaxValue, Core.TickCount - h.TaskSince + 20000));
            }

            return;
        }

        var i = h.Def.Blocks[h.Block].Tasks.FindIndex(t => t.Spot == spot);
        if (i < 0)
        {
            return;
        }

        h.TaskIndex = i;
        h.Hop = Point3D.Zero;
        h.HopsLeft = 0;
        h.Task = h.Def.Blocks[h.Block].Tasks[i];
        h.TaskStayMs = 60000;
        h.TaskTries = 0;
        h.TaskSince = 0;
        h.TaskActed = false;
    }

    // Arrived at a task: maybe an action line where a player can see it; beside a townsperson, try a greeting.
    internal static void AtTask(BaseCreature c, RoutineState st, RoutineTask task)
    {
        if (!Enabled || !TalkOn)
        {
            return;
        }

        st.TaskActed = TryAct(c, st, task);

        if (task.Visit)
        {
            Greet(st, c, true);
        }
    }

    // An action line where a player can see it, two times in three.
    internal static bool TryAct(BaseCreature c, RoutineState st, RoutineTask task)
    {
        if (!Enabled || !TalkOn || task.Acts.Count == 0 || Holding(c, st) || !WatchedAlone(c) || Roll(3) == 0)
        {
            return false;
        }

        var act = PickLine($"act:{st.Def.Key}:{task.Spot}", task.Acts);
        c.PublicOverheadMessage(MessageType.Emote, 0x3B2, false, act);
        Log.Information("Routines: {Key} at {Spot}: {Act}", st.Def.Key, task.Spot, act);
        return true;
    }

    private static bool WatchedAlone(Mobile a)
    {
        foreach (var ns in a.Map.GetClientsInRange(a.Location, WatchRange))
        {
            if (ns.Mobile is PlayerMobile p && p.Alive && !p.Hidden && p.InLOS(a))
            {
                return true;
            }
        }

        return false;
    }

    // Off its stored route (a change of plan mid-walk): take the stored route to its place whose stone it can reach
    // from here and that is nearest, and carry on from that stone.
    internal static bool Rejoin(RoutineState st, Point3D at)
    {
        if (RoutesFile?.Routes == null || st.Mobile == null)
        {
            return false;
        }

        List<Point3D> best = null;
        var bestAt = -1;
        var bestD = double.MaxValue;
        foreach (var (key, pts) in RoutesFile.Routes)
        {
            if (!key.EndsWith($">{st.Place}", StringComparison.Ordinal))
            {
                continue;
            }

            for (var i = 0; i < pts.Count; i++)
            {
                var p = new Point3D(pts[i][0], pts[i][1], pts[i][2]);
                var d = Math.Sqrt(Math.Pow(p.X - at.X, 2) + Math.Pow(p.Y - at.Y, 2));
                if (d < bestD && d <= 30 && new MovementPath(st.Mobile, p).Success)
                {
                    (bestD, bestAt) = (d, i);
                    best = pts.ConvertAll(q => new Point3D(q[0], q[1], q[2]));
                }
            }
        }

        if (best == null)
        {
            return false;
        }

        st.Stones = best;
        st.StoneAt = bestAt;
        Log.Information("Routines: {Key} rejoined a stored route to {Place} at stone {Stone}", st.Def.Key, st.Place, bestAt);
        return true;
    }

    private static readonly Dictionary<string, DateTime> _talkNext = new(StringComparer.Ordinal);

    // Greetings and scenes have their own turn per town, apart from the residents' passing lines to players.
    private static string TownOf(Mobile m)
    {
        var region = m.Region;
        while (region != null && string.IsNullOrEmpty(region.Name))
        {
            region = region.Parent;
        }

        return region?.Name ?? "";
    }

    private static bool TalkTurnFree(Mobile m) =>
        !(_talkNext.TryGetValue(TownOf(m), out var next) && next > Core.Now);

    private static bool TryTalkTurn(Mobile m)
    {
        var town = TownOf(m);
        var now = Core.Now;
        if (_talkNext.TryGetValue(town, out var next) && next > now)
        {
            return false;
        }

        _talkNext[town] = now + TimeSpan.FromSeconds(TalkGapSeconds);
        return true;
    }

    // ---- greetings ---------------------------------------------------------------------------------------------------

    private static readonly Dictionary<(Serial, Serial), DateTime> _greetUntil = new();
    private static readonly HashSet<(Serial, Serial)> _near = new();
    private static readonly Dictionary<string, int> _lastLine = new(StringComparer.Ordinal);

    private static void Greet(RoutineState st, BaseCreature c, bool visit = false)
    {
        if (Holding(c, st) || st.Def.Greetings.Count == 0 || !TownsfolkTalk.IsTownsperson(c))
        {
            return;
        }

        var now = Core.Now;
        var stillNear = new HashSet<Serial>();
        foreach (var m in c.Map.GetMobilesInRange(c.Location, SpeakRange))
        {
            if (m == c || m is not BaseCreature o || !TownsfolkTalk.IsTownsperson(o) || o.Combatant != null ||
                string.IsNullOrWhiteSpace(o.Name) || Conversation.HasPartner(o) || !c.InLOS(o))
            {
                continue;
            }

            stillNear.Add(o.Serial);
            var k = (c.Serial, o.Serial);
            if (!_near.Add(k) && !visit)
            {
                continue;   // one chance per approach
            }

            if (_greetUntil.TryGetValue(k, out var until) && until > now)
            {
                continue;
            }

            if (!visit && Roll(GreetOneIn) != 0)
            {
                _greetUntil[k] = now + GreetReroll;
                continue;
            }

            if (!Watched(c, o) || !TryTalkTurn(c))
            {
                continue;
            }

            _greetUntil[k] = now + GreetQuiet;
            var name = o.Name.Trim().Split(' ')[0];
            var line = PickLine($"greet:{st.Def.Key}", st.Def.Greetings).Replace("{name}", name, StringComparison.Ordinal);
            c.Direction = c.GetDirectionTo(o);
            c.Say(line);
            st.HoldUntil = now + TimeSpan.FromSeconds(4);
            Log.Information("Routines: {Key} greeted {Other}", st.Def.Key, o.Serial);

            var reply = PickLine("reply", File.Replies);
            var other = StateOf(o);
            if (other != null)
            {
                other.HoldUntil = now + TimeSpan.FromSeconds(4);
            }

            // The AI writes the answer and a line or two more when it can (the owner, 2026-12-27); otherwise the fixed reply.
            if (!Exchange.TryStartBetween(c, o, Watcher(c, o), line, reply, WhereOf(st), st.Task?.Doing,
                    other?.Task?.Doing ?? "at work here", TalkLines))
            {
                Timer.StartTimer(TimeSpan.FromSeconds(1.5), () =>
                {
                    if (MayStillAnswer(o, c, 6))
                    {
                        o.Direction = o.GetDirectionTo(c);
                        o.Say(reply);
                    }
                });
            }

            return;   // one greeting a tick
        }

        _near.RemoveWhere(k => k.Item1 == c.Serial && !stillNear.Contains(k.Item2));
    }

    // A fixed reply is said a moment after its opening line. In that moment either of them may have been spoken to by a
    // player, drawn into another talk, or ruled out as a speaker: then the reply is dropped (R5-04).
    internal static bool MayStillAnswer(Mobile answerer, Mobile opener, int range) =>
        Enabled && TalkOn && !answerer.Deleted && answerer.Alive && !opener.Deleted && opener.Alive &&
        answerer.Map == opener.Map && answerer.InRange(opener, range) &&
        TownsfolkTalk.IsTownsperson(answerer) && TownsfolkTalk.IsTownsperson(opener) &&
        !Conversation.HasPartner(answerer) && !Conversation.HasPartner(opener) &&
        !Exchange.Involves(answerer) && !Exchange.Involves(opener) &&
        answerer is BaseCreature { Combatant: null };

    private static RoutineState StateOf(Mobile m)
    {
        foreach (var st in _states.Values)
        {
            if (st.Mobile == m)
            {
                return st;
            }
        }

        return null;
    }

    // A line not said last time by this voice.
    private static string PickLine(string voice, List<string> lines)
    {
        var last = _lastLine.TryGetValue(voice, out var l) ? l : -1;
        var i = lines.Count == 1 ? 0 : Roll(lines.Count - 1);
        if (lines.Count > 1 && i >= last && last >= 0)
        {
            i++;
        }

        _lastLine[voice] = i;
        return lines[i];
    }

    // ---- scenes ------------------------------------------------------------------------------------------------------

    private static void Scenes(bool force = false, Mobile by = null)
    {
        foreach (var sc in File.Scenes ?? [])
        {
            if (!_states.TryGetValue(sc.Visitor, out var v) || !_states.TryGetValue(sc.Host, out var h) ||
                v.Mobile == null || h.Mobile == null)
            {
                continue;
            }

            if (v.Place == sc.Place && v.Kind == "break" && h.Arrived)
            {
                Summon(h, sc.HostSpot);   // the host is at its spot for the visitor's break
            }

            var ready = v.Arrived && v.Place == sc.Place && v.Kind == "break" && h.Arrived && h.Task?.Spot == sc.HostSpot &&
                        h.TaskSince != 0 &&
                        v.Mobile.InRange(h.Mobile, 6) && !Holding(v.Mobile, v) && !Holding(h.Mobile, h);
            if (!ready)
            {
                if (force)
                {
                    by?.SendMessage($"Scene not ready: {sc.Visitor} {(v.Arrived ? "at" : "heading to")} {v.Place} ({v.Kind ?? "home"}), {sc.Host} {(h.Arrived ? "at" : "heading to")} {h.Place}.");
                }

                continue;
            }

            Now(v.Def, v.Mobile.Map, out _, out var day);
            if (!force)
            {
                if (v.SceneDay == day && v.SceneBlock == v.Block)
                {
                    continue;   // this break's chance is used
                }

                if (!Watched(v.Mobile, h.Mobile))
                {
                    continue;   // the chance waits for someone to watch
                }

                if (!TalkTurnFree(v.Mobile))
                {
                    continue;   // the chance waits for the town's talk turn
                }

                v.SceneDay = day;
                v.SceneBlock = v.Block;
                if (Roll(SceneOneIn) != 0 || !TryTalkTurn(v.Mobile))
                {
                    continue;
                }
            }

            Play(sc, v, h);
        }
    }

    private static void Play(RoutineScene sc, RoutineState v, RoutineState h)
    {
        var lines = new List<string>(sc.Pairs.Count);
        for (var i = 0; i < sc.Pairs.Count; i++)
        {
            lines.Add(i.ToString());
        }

        var pair = sc.Pairs[int.Parse(PickLine($"scene:{sc.Visitor}:{sc.Host}", lines))];
        var (a, b) = pair.First == "host" ? (h.Mobile, v.Mobile) : (v.Mobile, h.Mobile);
        if (!TownsfolkTalk.IsTownsperson(a) || !TownsfolkTalk.IsTownsperson(b) || Conversation.HasPartner(a) || Conversation.HasPartner(b))
        {
            return;
        }

        var now = Core.Now;
        v.HoldUntil = h.HoldUntil = now + TimeSpan.FromSeconds(8);
        a.Direction = a.GetDirectionTo(b);
        a.Say(pair.Line1);
        Log.Information("Routines: scene {Visitor} / {Host} played", sc.Visitor, sc.Host);
        var (sa, sb) = pair.First == "host" ? (h, v) : (v, h);
        if (Exchange.TryStartBetween(a, b, Watcher(a, b), pair.Line1, pair.Line2, WhereOf(v), sa.Task?.Doing, sb.Task?.Doing, TalkLines))
        {
            return;   // the AI answers; the approved second line is its fallback
        }

        Timer.StartTimer(TimeSpan.FromSeconds(3), () =>
        {
            if (MayStillAnswer(b, a, 5))
            {
                b.Direction = b.GetDirectionTo(a);
                b.Say(pair.Line2);
            }
        });
    }

    // ---- staff command -----------------------------------------------------------------------------------------------

    [Usage("Routine <status|hour HH:MM|clear|scene>")]
    [Description("Routines (residents' days): status = where each is and why; hour HH:MM = run every routine as if the " +
                 "game time were HH:MM (until clear or a restart); clear = back to the real game time; scene = play a " +
                 "meeting now if both are in place.")]
    private static void OnCommand(CommandEventArgs e)
    {
        var from = e.Mobile;
        if (File == null)
        {
            from.SendMessage("Routines: no usable routines file.");
            return;
        }

        switch (e.GetString(0).ToLowerInvariant())
        {
            case "hour":
                {
                    if (!RoutineData.TryMinutes(e.GetString(1), out var want))
                    {
                        from.SendMessage("Usage: [Routine hour HH:MM");
                        return;
                    }

                    var any = File.Residents[0];
                    ClockOffset = 0;
                    Now(any, from.Map ?? Map.Trammel, out var minute, out _);
                    ClockOffset = ((want - minute) % 1440 + 1440) % 1440;
                    from.SendMessage($"Routines now run as if it were {e.GetString(1)} (offset {ClockOffset} game minutes).");
                    Log.Information("Routines: staff set the routine hour to {Hour} (offset {Offset})", e.GetString(1), ClockOffset);
                    break;
                }
            case "clear":
                {
                    ClockOffset = 0;
                    from.SendMessage("Routines run on the real game time again.");
                    break;
                }
            case "scene":
                {
                    Scenes(true, from);
                    break;
                }
            case "home":
                {
                    SendHome().ForEach(line => from.SendMessage(line));
                    break;
                }
            default:
                {
                    from.SendMessage($"Routines {(Enabled ? "ON" : "off")}, talk {(TalkOn ? "on" : "off")}, offset {ClockOffset}.");
                    foreach (var st in _states.Values)
                    {
                        if (st.Mobile == null)
                        {
                            from.SendMessage($"{st.Def.Key}: not in the world.");
                            continue;
                        }

                        Now(st.Def, st.Mobile.Map, out var minute, out _);
                        from.SendMessage($"{st.Mobile.Name} at {st.Mobile.Location}: game {minute / 60:00}:{minute % 60:00}, " +
                                         $"{(st.Arrived ? "at" : "to")} {st.Place ?? "?"} ({st.Kind ?? "home"}), " +
                                         $"{(st.Mobile.AIObject is ResidentAI ? "routine AI" : "stock AI")}.");
                    }

                    break;
                }
        }
    }

    // ---- dev rig: the stored routes ----------------------------------------------------------------------------------

    // AVALLONE_ROUTINE_BUILD=1: search a walkable route between each resident's home and each of its spots, both ways,
    // with the game's own movement rules for that resident, and write Data/Avallone/routine-routes.json. Never live.
    private static void BuildRoutes()
    {
        var routes = new Dictionary<string, List<int[]>>(StringComparer.Ordinal);
        foreach (var r in File.Residents)
        {
            var c = Residents.Find(r.Key);
            if (c == null)
            {
                Log.Warning("Routines build: {Key} is not in the world; no routes", r.Key);
                continue;
            }

            foreach (var spot in PlacesOf(r))
            {
                if (spot == r.Home)
                {
                    continue;
                }

                foreach (var (a, b) in new[] { (r.Home, spot), (spot, r.Home) })
                {
                    var stones = RoadRoutes.Find(c, File.Spots[a].Location, File.Spots[b].Location, out var road, out var off);
                    var offText = string.Join(", ", System.Linq.Enumerable.Take(
                        System.Linq.Enumerable.OrderByDescending(off, kv => kv.Value), 4)).Replace("[", "").Replace("]", "");
                    Log.Information("Routines build: {A}>{B}: {N}; off-road ground: {Off}", a, b,
                        stones == null ? "none found" : $"{stones.Count} stones, {road:P0} of the steps on road, bridge or dock", offText);
                    if (stones != null)
                    {
                        routes[$"{a}>{b}"] = stones.ConvertAll(p => new[] { p.X, p.Y, p.Z });
                    }
                }
            }
        }

        var file = new RouteFile { Version = 1, Built = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'"), Routes = routes };
        var path = Path.Combine(Core.BaseDirectory, RoutesPath);
        System.IO.File.WriteAllText(path, JsonSerializer.Serialize(file, RoutineData.Json));
        RoutesFile = file;
        Log.Information("Routines build: wrote {Count} routes to {Path}", routes.Count, path);
    }

    // ---- tests -------------------------------------------------------------------------------------------------------
    internal static void ResetForTests()
    {
        _states.Clear();
        _greetUntil.Clear();
        _near.Clear();
        _talkNext.Clear();
        _lastLine.Clear();
        ClockOffset = 0;
        PickHop = FindHop;
        _started = false;
        Roll = n => Utility.Random(n);
    }

    internal static IDisposable SettingsForTests(bool enabled, bool talk, RoutineFile file, RouteFile routes = null)
    {
        var was = (Enabled, TalkOn, File, RoutesFile);
        (Enabled, TalkOn, File, RoutesFile) = (enabled, talk, file, routes);
        return new Restore(() => (Enabled, TalkOn, File, RoutesFile) = was);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
