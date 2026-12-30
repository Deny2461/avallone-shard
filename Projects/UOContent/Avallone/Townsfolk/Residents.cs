using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Server.Engines.Spawners;
using Server.Items;
using Server.Logging;
using Server.Misc;
using Server.Mobiles;

namespace Server.Avallone.Townsfolk;

// Phase 6 step 1 (2026-12; the owner, chat, 2026-12-26: the sixteen residents, their homes and their lines approved): ordinary
// people who keep no shop, each living in a house that stood empty. Data/Avallone/residents.json holds, per spawner key
// of Data/Avallone/spawners.json: a title, an outfit, a short note for the brain, and the lines said in passing.
//   - Each one is the stock Actor (no new saved class), named once by the post rule (AvalloneSpawns.FixIdentity) and
//     DRESSED HERE every time it is made: seats keep a face, not clothes (Seats.ApplyLooks).
//   - The stock Actor carries 250-300 gold and can be killed: the gold is removed and the resident is Blessed, like a
//     shopkeeper (the owner, chat, 2026-12-26).
//   - Passing lines are said by CODE from the approved list, never by the model: one chance per approach, about one in
//     four, and only when the resident can see the player (the owner, 2026-12-26); then quiet to that player for half an hour; in one town no line sooner than three to five minutes after the
//     last; no line again until that resident's others have been said; silence when nothing fits (the owner, chat,
//     2026-12-26). They never use a player's name or say anything about the player.
// Switches, all off by default: avallone.residents.placed (the spawners are made), avallone.residents.lines,
// avallone.residents.notes (the note rides to the brain). The way back is the switches: a resident already made stays
// a stock Actor, which any older build loads.
public static class Residents
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(Residents));

    private const string FilePath = "Data/Avallone/residents.json";

    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public sealed class LineData
    {
        public string When { get; set; }
        public string Text { get; set; }
    }

    public sealed class Resident
    {
        public string Key { get; set; }
        public string Title { get; set; }
        public List<string> Outfit { get; set; }
        public string Note { get; set; }
        public List<LineData> Lines { get; set; }
    }

    private static readonly Regex _plainKey = new(@"^[a-z][a-z0-9\-]{2,63}$");
    private static readonly Regex _plainTitle = new(@"^the [a-z][a-z' \-]{1,40}$");
    private static readonly Regex _plainNote = new(@"^[A-Za-z][A-Za-z0-9' ,.;:!?\-]{0,799}$");
    private static readonly Regex _plainLine = new(@"^[A-Za-z][A-Za-z0-9' ,.;:!?\-]{0,79}$");
    private static readonly HashSet<string> _whens = new(StringComparer.Ordinal) { "any", "morning", "evening", "night", "rain" };

    private static readonly Dictionary<string, Resident> _bySpawner = new(StringComparer.Ordinal); // "Avallone: <key>"

    // Every key the file names, usable or not: a key named here whose entry is not usable is NEVER placed (dev try,
    // 2026-12-26: entries left out by the checks were still placed from spawners.json, undressed and with the gold).
    private static readonly HashSet<string> _listed = new(StringComparer.Ordinal);

    public static bool Placed { get; private set; }
    public static bool LinesOn { get; private set; }
    public static bool Notes { get; private set; }
    public static int OneIn { get; private set; } = 4;
    public static TimeSpan Quiet { get; private set; } = TimeSpan.FromMinutes(30);
    public static TimeSpan Reroll { get; private set; } = TimeSpan.FromMinutes(5);
    public static int TownGapMin { get; private set; } = 180;
    public static int TownGapMax { get; private set; } = 300;
    public static int Range { get; private set; } = 5;
    public static bool Sight { get; private set; } = true;

    public static int Count => _bySpawner.Count;

    public static void Configure()
    {
        Placed = ServerConfiguration.GetOrUpdateSetting("avallone.residents.placed", false);
        LinesOn = ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines", false);
        Notes = ServerConfiguration.GetOrUpdateSetting("avallone.residents.notes", false);
        OneIn = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.oneIn", 4), 1, 100);
        Quiet = TimeSpan.FromMinutes(Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.quietMinutes", 30), 1, 1440));
        Reroll = TimeSpan.FromMinutes(Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.rerollMinutes", 5), 1, 1440));
        TownGapMin = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.townGapMinSeconds", 180), 60, 86400);
        TownGapMax = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.townGapMaxSeconds", 300), TownGapMin, 86400);
        Range = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.range", 5), 1, 12);
        // the owner, chat, 2026-12-26: a resident speaks in passing only when it can see the player.
        Sight = ServerConfiguration.GetOrUpdateSetting("avallone.residents.lines.sight", true);

        Load(Path.Combine(Core.BaseDirectory, FilePath));
    }

    // Reads the file. A resident with anything not plain is left out WHOLE (logged), never used half.
    internal static void Load(string path)
    {
        _bySpawner.Clear();
        _listed.Clear();
        if (!File.Exists(path))
        {
            return;
        }

        List<Resident> list;
        try
        {
            list = JsonSerializer.Deserialize<List<Resident>>(File.ReadAllText(path), _json) ?? [];
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Residents: could not read {Path}", path);
            return;
        }

        foreach (var r in list)
        {
            if (!string.IsNullOrEmpty(r?.Key))
            {
                _listed.Add(r.Key);
            }

            var why = Problem(r);
            if (why != null)
            {
                logger.Warning("Residents: {Key} left out - {Why}", r?.Key ?? "(no key)", why);
                continue;
            }

            if (!_bySpawner.TryAdd($"Avallone: {r.Key}", r))
            {
                logger.Warning("Residents: {Key} left out - listed twice", r.Key);
            }
        }
    }

    internal static string Problem(Resident r)
    {
        if (r == null || string.IsNullOrEmpty(r.Key) || !_plainKey.IsMatch(r.Key))
        {
            return "key not plain";
        }

        if (string.IsNullOrEmpty(r.Title) || !_plainTitle.IsMatch(r.Title))
        {
            return "title not plain";
        }

        if (string.IsNullOrEmpty(r.Note) || !_plainNote.IsMatch(r.Note))
        {
            return "note not plain";
        }

        if (r.Outfit == null || r.Outfit.Count is 0 or > 8)
        {
            return "outfit missing";
        }

        foreach (var t in r.Outfit)
        {
            var type = string.IsNullOrEmpty(t) ? null : AssemblyHandler.FindTypeByName(t);
            if (type == null || !typeof(BaseClothing).IsAssignableFrom(type) || PlainConstructor(type) == null)
            {
                return $"outfit item {t} is not plain clothing";
            }
        }

        if (r.Lines == null || r.Lines.Count is 0 or > 20)
        {
            return "lines missing";
        }

        foreach (var l in r.Lines)
        {
            if (l == null || string.IsNullOrEmpty(l.When) || !_whens.Contains(l.When) || string.IsNullOrEmpty(l.Text) ||
                !_plainLine.IsMatch(l.Text))
            {
                return "a line is not plain";
            }
        }

        return null;
    }

    public static bool IsResidentKey(string key) => key != null && _bySpawner.ContainsKey($"Avallone: {key}");

    // Codex Residents 2 F01/F02: a resident is known by its spawner key alone ("<town>-resident-<name>"), never by
    // whether residents.json loaded - so a missing, unreadable or empty file cannot turn the off switch into "place a
    // stock Actor", and a spawner already in the world is caught on every spawn.
    public const string KeyMark = "-resident-";
    private const string SpawnerPrefix = "Avallone: ";

    public static bool IsResidentSpawnerKey(string key) => key != null && key.Contains(KeyMark, StringComparison.Ordinal);

    // AvalloneSpawns: a resident's spawner is made only while the switch is on AND the resident has a sound entry.
    public static bool HoldBack(string key) => IsResidentSpawnerKey(key) && (!Placed || !IsResidentKey(key));

    // Clothing is made with every constructor argument at its default (the stock clothes take an optional hue).
    private static System.Reflection.ConstructorInfo PlainConstructor(Type type)
    {
        foreach (var ctor in type.GetConstructors())
        {
            var ok = true;
            foreach (var p in ctor.GetParameters())
            {
                ok &= p.HasDefaultValue;
            }

            if (ok)
            {
                return ctor;
            }
        }

        return null;
    }

    private static Item Make(Type type)
    {
        var ctor = PlainConstructor(type);
        if (ctor == null)
        {
            return null;
        }

        var ps = ctor.GetParameters();
        var args = new object[ps.Length];
        for (var i = 0; i < ps.Length; i++)
        {
            args[i] = ps[i].DefaultValue;
        }

        return ctor.Invoke(args) as Item;
    }

    public static Resident Of(Mobile m) =>
        m is BaseCreature { Spawner: BaseSpawner s } && s.Name != null && _bySpawner.TryGetValue(s.Name, out var r) ? r : null;

    // ---- Made: called from BaseSpawner.Spawn after the seat engine, in the same call that made the Mobile.
    private static readonly HashSet<BaseCreature> _people = [];

    private static DateTime _nextRefusedLog;

    public static void OnSpawned(BaseSpawner spawner, Mobile m)
    {
        if (spawner?.Name == null || m is not BaseCreature c || c.Deleted ||
            !spawner.Name.StartsWith(SpawnerPrefix, StringComparison.Ordinal) ||
            !IsResidentSpawnerKey(spawner.Name[SpawnerPrefix.Length..]))
        {
            return;
        }

        // Safe first, before anything that can fail: no gold, cannot be harmed (Codex Residents 2 F02).
        try
        {
            Protect(c);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Residents: could not protect a resident from {Spawner}; it is removed", spawner.Name);
            c.Delete();
            return;
        }

        if (!_bySpawner.TryGetValue(spawner.Name, out var r))
        {
            // No sound entry (file missing, unreadable, or this resident left out): the Actor is not left in the world.
            c.Delete();
            if (DateTime.UtcNow >= _nextRefusedLog)
            {
                _nextRefusedLog = DateTime.UtcNow.AddMinutes(10);
                logger.Warning("Residents: {Spawner} made an Actor with no sound resident entry; it was removed", spawner.Name);
            }

            return;
        }

        try
        {
            Dress(c, r);
        }
        catch (Exception ex)
        {
            // Cosmetic work failed: the resident stays, already protected, without all its clothes or its title.
            logger.Error(ex, "Residents: dressing {Key} failed; it stays protected", r.Key);
        }

        _people.Add(c);
    }

    // No gold, Blessed. Called first on every resident spawn, and again at the end of Dress.
    internal static void Protect(BaseCreature c)
    {
        c.Blessed = true;
        var gold = new List<Gold>();
        if (c.Backpack != null)
        {
            foreach (var g in c.Backpack.FindItemsByType<Gold>())
            {
                gold.Add(g);
            }
        }

        foreach (var g in gold)   // deleted after the walk, never during it
        {
            g.Delete();
        }
    }

    internal static void Dress(BaseCreature c, Resident r)
    {
        Protect(c);
        foreach (var item in new List<Item>(c.Items))
        {
            if (item is BaseClothing or BaseArmor or BaseWeapon or BaseJewel)
            {
                item.Delete();
            }
        }

        foreach (var t in r.Outfit)
        {
            if (AssemblyHandler.FindTypeByName(t) is { } type && Make(type) is { } item)
            {
                item.Hue = Utility.RandomNeutralHue();
                if (!c.EquipItem(item))
                {
                    item.Delete();
                }
            }
        }

        c.Title = r.Title;
        Protect(c);
    }

    // ---- The note for the brain (TownsfolkTalk), or null: switch off, not a resident.
    public static Server.Avallone.AI.ResidentAsk AskFor(Mobile npc) =>
        Notes && Of(npc) is { } r ? new Server.Avallone.AI.ResidentAsk(r.Note) : null;

    // ---- Passing lines
    private sealed class Meeting
    {
        public bool Near;
        public DateTime Until;   // no new chance for this player from this resident before this
    }

    private static readonly Dictionary<(Serial, Serial), Meeting> _meetings = new();
    private static readonly Dictionary<string, DateTime> _townNext = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, HashSet<int>> _said = new(StringComparer.Ordinal);   // by key
    private static readonly Dictionary<string, int> _last = new(StringComparer.Ordinal);
    private static int _ticks;

    public static void Initialize()
    {
        // Residents made in an earlier run: found once, after the world has loaded.
        foreach (var m in World.Mobiles.Values)
        {
            if (m is BaseCreature c && Of(c) != null)
            {
                _people.Add(c);
            }
        }

        Timer.StartTimer(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), Tick);
    }

    internal static Func<DateTime> Clock { get; set; } = () => Core.Now;
    internal static Func<int, int> Roll { get; set; } = n => Utility.Random(n);
    internal static Func<Mobile, bool> Listening { get; set; } = p => p.NetState != null;

    private static void Tick()
    {
        if (!LinesOn || _people.Count == 0)
        {
            return;
        }

        var now = Clock();
        var gone = new List<BaseCreature>();

        foreach (var c in _people)
        {
            if (c.Deleted)
            {
                gone.Add(c);
                continue;
            }

            if (!c.Alive || c.Map == null || c.Map == Map.Internal)
            {
                continue;
            }

            var near = new HashSet<Serial>();
            foreach (var m in c.Map.GetMobilesInRange(c.Location, Range))
            {
                // Coming into the resident's sight is the approach; out of sight counts as gone.
                if (m is PlayerMobile p && p.Alive && !p.Hidden && Listening(p) && (!Sight || c.InLOS(p)))
                {
                    near.Add(p.Serial);
                    Approach(c, p, now);
                }
            }

            foreach (var (k, meet) in _meetings)
            {
                if (k.Item1 == c.Serial && !near.Contains(k.Item2))
                {
                    meet.Near = false;
                }
            }
        }

        foreach (var c in gone)
        {
            _people.Remove(c);
            // Codex Residents 2 N03: its meetings go with it (one still Near was otherwise never visited again).
            var mine = new List<(Serial, Serial)>();
            foreach (var (k, _) in _meetings)
            {
                if (k.Item1 == c.Serial)
                {
                    mine.Add(k);
                }
            }

            foreach (var k in mine)
            {
                _meetings.Remove(k);
            }
        }

        if (++_ticks % 600 == 0)   // every ten minutes: forget meetings that are over
        {
            var old = new List<(Serial, Serial)>();
            foreach (var (k, meet) in _meetings)
            {
                if (!meet.Near && meet.Until <= now)
                {
                    old.Add(k);
                }
            }

            foreach (var k in old)
            {
                _meetings.Remove(k);
            }
        }
    }

    // One approach = one chance, whatever its outcome: a player who stays near, or steps out and back in before the
    // lock runs out, gets no second roll.
    internal static string Approach(BaseCreature c, Mobile p, DateTime now)
    {
        var k = (c.Serial, p.Serial);
        if (!_meetings.TryGetValue(k, out var meet))
        {
            _meetings[k] = meet = new Meeting();
        }

        if (meet.Near)
        {
            return null;
        }

        meet.Near = true;

        if (meet.Until > now)
        {
            return null;
        }

        var r = Of(c);
        var town = TownOf(c);

        if (r == null || _townNext.TryGetValue(town, out var next) && next > now || Roll(OneIn) != 0 ||
            Server.Avallone.AI.TownsfolkTalk.InConversation(p))
        {
            meet.Until = now + Reroll;
            return null;
        }

        var text = Pick(c, r);
        if (text == null)
        {
            meet.Until = now + Reroll;
            return null;
        }

        c.Direction = c.GetDirectionTo(p);
        c.Say(text);
        meet.Until = now + Quiet;
        _townNext[town] = now + TimeSpan.FromSeconds(TownGapMin + Roll(TownGapMax - TownGapMin + 1));
        logger.Information("Residents: {Name} ({Key}) said a passing line to {Player}", c.Name, r.Key, p.Serial);
        return text;
    }

    // A line that fits now and that this resident has not said since its lines were last all used; null = silence.
    internal static string Pick(BaseCreature c, Resident r)
    {
        var fits = Fits(c);
        if (!_said.TryGetValue(r.Key, out var said))
        {
            _said[r.Key] = said = [];
        }

        if (said.Count >= r.Lines.Count)
        {
            said.Clear();   // every line has been said: start again, but never with the one just said
        }

        var open = new List<int>();
        for (var i = 0; i < r.Lines.Count; i++)
        {
            if (!said.Contains(i) && fits.Contains(r.Lines[i].When) && !(_last.TryGetValue(r.Key, out var l) && l == i))
            {
                open.Add(i);
            }
        }

        if (open.Count == 0)
        {
            return null;
        }

        var pick = open[Roll(open.Count)];
        said.Add(pick);
        _last[r.Key] = pick;
        return r.Lines[pick].Text;
    }

    internal static Func<BaseCreature, HashSet<string>> FitsOverride { get; set; }

    // Which tags fit at the resident's spot now: the game clock there, and rain only where the game shows rain.
    internal static HashSet<string> Fits(BaseCreature c)
    {
        if (FitsOverride != null)
        {
            return FitsOverride(c);
        }

        var fits = new HashSet<string>(StringComparer.Ordinal) { "any" };
        Server.Items.Clock.GetTime(c.Map, c.X, c.Y, out int hours, out int _);
        if (hours is >= 5 and <= 10)
        {
            fits.Add("morning");
        }
        else if (hours is >= 17 and <= 21)
        {
            fits.Add("evening");
        }
        else if (hours >= 22 || hours < 5)
        {
            fits.Add("night");
        }

        if (Weather.FallingAt(c.Map, c.Location) == Weather.Falling.Rain)
        {
            fits.Add("rain");
        }

        return fits;
    }

    private static string TownOf(Mobile m)
    {
        var region = m.Region;
        while (region != null && string.IsNullOrEmpty(region.Name))
        {
            region = region.Parent;
        }

        return region?.Name ?? "";
    }

    // ---- Routines (2026-12-27)
    // The resident made from this key, if it is in the world.
    internal static BaseCreature Find(string key)
    {
        var name = $"Avallone: {key}";
        foreach (var c in _people)
        {
            if (!c.Deleted && c.Spawner is BaseSpawner s && s.Name == name)
            {
                return c;
            }
        }

        return null;
    }

    // ---- Tests
    internal static void ResetForTests()
    {
        _meetings.Clear();
        _townNext.Clear();
        _said.Clear();
        _last.Clear();
        _people.Clear();
    }

    internal static void LeftForTests(BaseCreature c, Mobile p)
    {
        if (_meetings.TryGetValue((c.Serial, p.Serial), out var meet))
        {
            meet.Near = false;
        }
    }

    internal static IDisposable SettingsForTests(bool placed, bool lines, bool notes)
    {
        var was = (Placed, LinesOn, Notes);
        (Placed, LinesOn, Notes) = (placed, lines, notes);
        return new Restore(() => (Placed, LinesOn, Notes) = was);
    }

    internal static IDisposable AddForTests(Resident r)
    {
        var name = $"Avallone: {r.Key}";
        _bySpawner[name] = r;
        return new Restore(() => _bySpawner.Remove(name));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
