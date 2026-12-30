using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Server.Logging;

namespace Server.Avallone.Routines;

// Phase 6 routines, first slice (2026-12-27; the owner, chat: Wenna and Corin at Britain's west dock, the seven spots, the five
// meeting pairs and the greetings approved). Data/Avallone/routines.json holds the spots, each resident's morning as
// blocks of game time, the greetings, the replies and the meeting scenes. Data/Avallone/routine-routes.json holds the
// stepping stones between a resident's home and its spots, worked out on the dev rig ahead of time (no map search on a
// running live shard). Anything not plain or not consistent leaves the WHOLE file out (logged): routines stay off.
public sealed class RoutineSpot
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    public string Face { get; set; }

    public Point3D Location => new(X, Y, Z);

    public Direction? Facing => Face != null && Enum.TryParse<Direction>(Face, false, out var d) ? d : null;
}

public sealed class RoutineTask
{
    public string Spot { get; set; }
    public List<string> Acts { get; set; }   // short action lines, said as an emote: "*checks a knot*"
    public bool Visit { get; set; }          // beside another townsperson: a greeting is tried on arrival
    public string Doing { get; set; }        // what it is doing there, for the brain: "checking the mooring ropes"
}

public sealed class RoutineBlock
{
    public string From { get; set; }
    public string To { get; set; }
    public string Kind { get; set; }      // work, watch, break
    public string Where { get; set; }     // for the brain: "at the west dock in Britain"
    public List<RoutineTask> Tasks { get; set; }   // the first is where it goes first; then it turns about them
    public int StayMin { get; set; }      // real seconds at each task
    public int StayMax { get; set; }
    public int Roam { get; set; }         // tiles: between tasks it strolls to road tiles this near the first task (0 = never)
}

public sealed class RoutineResident
{
    public string Key { get; set; }
    public string Town { get; set; }
    public string Home { get; set; }
    public int StartJitter { get; set; }  // game minutes: the day starts up to this much later
    public int EndJitter { get; set; }
    public List<RoutineBlock> Blocks { get; set; }
    public List<string> Greetings { get; set; }
}

public sealed class RoutinePair
{
    public string First { get; set; }     // "host" or "visitor"
    public string Line1 { get; set; }
    public string Line2 { get; set; }
}

public sealed class RoutineScene
{
    public string Visitor { get; set; }   // resident key: on a break at Place
    public string Host { get; set; }      // resident key: at HostSpot
    public string Place { get; set; }
    public string HostSpot { get; set; }
    public List<RoutinePair> Pairs { get; set; }
}

public sealed class RoutineTown
{
    public int ClockX { get; set; }
    public int ClockY { get; set; }
}

public sealed class RoutineFile
{
    public int Version { get; set; }
    public Dictionary<string, RoutineTown> Towns { get; set; }
    public Dictionary<string, RoutineSpot> Spots { get; set; }
    public List<RoutineResident> Residents { get; set; }
    public List<string> Replies { get; set; }
    public List<RoutineScene> Scenes { get; set; }
}

public sealed class RouteFile
{
    public int Version { get; set; }
    public string Built { get; set; }
    public Dictionary<string, List<int[]>> Routes { get; set; }   // "H1>W1" -> [[x,y,z], ...], last = the spot
}

public static class RoutineData
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(RoutineData));

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true
    };

    private static readonly Regex _plainKey = new(@"^[a-z][a-z0-9\-]{2,63}\z");
    private static readonly Regex _plainSpot = new(@"^[A-Z][A-Z0-9]{0,7}\z");
    private static readonly Regex _plainLine = new(@"^[A-Za-z][A-Za-z0-9' ,.;:!?\-]{0,79}\z");
    private static readonly Regex _plainAct = new(@"^\*[a-z][a-z' ,\-]{2,60}\*\z");
    private static readonly Regex _plainScene = new(@"^[A-Za-z][A-Za-z' ,\-]{2,60}\z");   // the brain checks the same shape
    private static readonly HashSet<string> _kinds = new(StringComparer.Ordinal) { "work", "watch", "break" };

    // A line is plain once "{name}" is filled: the same check as the residents' passing lines.
    public static bool PlainLine(string text) =>
        text != null && _plainLine.IsMatch(text.Replace("{name}", "Name", StringComparison.Ordinal)) &&
        text.IndexOf('{') == text.LastIndexOf('{') && (text.IndexOf('{') < 0 || text.Contains("{name}", StringComparison.Ordinal));

    public static bool PlainAct(string text) => text != null && _plainAct.IsMatch(text);

    public static bool PlainScene(string text) => text != null && _plainScene.IsMatch(text);

    public static bool TryMinutes(string hhmm, out int minutes)
    {
        minutes = 0;
        return hhmm != null && TimeSpan.TryParseExact(hhmm, @"hh\:mm", CultureInfo.InvariantCulture, out var t) &&
               (minutes = (int)t.TotalMinutes) is >= 0 and < 1440;
    }

    public static RoutineFile Read(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var file = JsonSerializer.Deserialize<RoutineFile>(File.ReadAllText(path), Json);
            var why = Problem(file);
            if (why != null)
            {
                logger.Warning("Routines: {Path} left out - {Why}", path, why);
                return null;
            }

            return file;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Routines: could not read {Path}", path);
            return null;
        }
    }

    public static RouteFile ReadRoutes(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var file = JsonSerializer.Deserialize<RouteFile>(File.ReadAllText(path), Json);
            if (file?.Routes == null || file.Version != 1)
            {
                logger.Warning("Routines: {Path} left out - not a version 1 route file", path);
                return null;
            }

            foreach (var (k, pts) in file.Routes)
            {
                if (pts == null || pts.Count == 0 || pts.Exists(p => p is not { Length: 3 }))
                {
                    logger.Warning("Routines: {Path} left out - route {Key} is malformed", path, k);
                    return null;
                }
            }

            return file;
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Routines: could not read {Path}", path);
            return null;
        }
    }

    // Why the file cannot be used, or null.
    public static string Problem(RoutineFile f)
    {
        if (f == null || f.Version != 1)
        {
            return "not a version 1 routines file";
        }

        if (f.Towns == null || f.Spots == null || f.Residents == null || f.Replies == null || f.Replies.Count == 0 ||
            f.Towns.ContainsValue(null) || f.Spots.ContainsValue(null))
        {
            return "a section is missing";
        }

        foreach (var (k, s) in f.Spots)
        {
            if (!_plainSpot.IsMatch(k ?? "") || s == null || s.Face != null && s.Facing == null)
            {
                return $"spot {k} is not plain";
            }
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in f.Residents)
        {
            if (r == null || !_plainKey.IsMatch(r.Key ?? "") || !keys.Add(r.Key))
            {
                return $"resident {r?.Key} is not plain or is listed twice";
            }

            if (r.Town == null || !f.Towns.ContainsKey(r.Town) || r.Home == null || !f.Spots.ContainsKey(r.Home))
            {
                return $"{r.Key}: town or home unknown";
            }

            if (r.StartJitter is < 0 or > 120 || r.EndJitter is < 0 or > 120 || r.Blocks == null || r.Blocks.Count == 0)
            {
                return $"{r.Key}: jitter or blocks out of range";
            }

            var last = -1;
            foreach (var b in r.Blocks)
            {
                if (b == null || !TryMinutes(b.From, out var from) || !TryMinutes(b.To, out var to) || from >= to ||
                    from < last || !_kinds.Contains(b.Kind ?? "") || b.Tasks == null || b.Tasks.Count == 0 ||
                    b.StayMin < 10 || b.StayMax < b.StayMin || b.StayMax > 600 || b.Roam < 0 || b.Roam > 24 || !PlainScene(b.Where) ||
                    b.Tasks.Exists(t => t?.Spot == null || !f.Spots.ContainsKey(t.Spot) || t.Acts == null ||
                                        !PlainScene(t.Doing) || t.Acts.Exists(a => !PlainAct(a))))
                {
                    return $"{r.Key}: a block is not plain (times in order, kind, known spots, stays 10-600 s, acts like *checks a knot*)";
                }

                last = to;
            }

            if (r.Greetings == null || r.Greetings.Exists(g => !PlainLine(g)))
            {
                return $"{r.Key}: a greeting is not plain";
            }
        }

        if (f.Replies.Exists(t => !PlainLine(t) || t.Contains('{')))
        {
            return "a reply is not plain";
        }

        foreach (var sc in f.Scenes ?? [])
        {
            if (sc == null || !keys.Contains(sc.Visitor ?? "") || !keys.Contains(sc.Host ?? "") ||
                !f.Spots.ContainsKey(sc.Place ?? "") || !f.Spots.ContainsKey(sc.HostSpot ?? "") || sc.Pairs == null ||
                sc.Pairs.Count == 0 || sc.Pairs.Exists(p => p == null || p.First is not ("host" or "visitor") ||
                                                           !PlainLine(p.Line1) || !PlainLine(p.Line2) ||
                                                           p.Line1.Contains('{') || p.Line2.Contains('{')))
            {
                return "a scene is not plain";
            }
        }

        return null;
    }

    // ---- The plan: pure, so the same person on the same game day always does the same thing.

    // Stable across runs and machines (string.GetHashCode is not).
    public static uint Seed(string key, int day, string tag)
    {
        var h = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes($"{key}|{day}|{tag}"))
        {
            h = (h ^ b) * 16777619u;
        }

        return h;
    }

    // Where the resident should be at this minute of the game day: a spot key, or null for home. `block` is the block
    // index (-1 at home).
    public static string PlaceAt(RoutineResident r, int minuteOfDay, int day, out int block)
    {
        block = -1;
        var startShift = (int)(Seed(r.Key, day, "start") % (uint)(r.StartJitter + 1));
        var endShift = (int)(Seed(r.Key, day, "end") % (uint)(r.EndJitter + 1));

        for (var i = 0; i < r.Blocks.Count; i++)
        {
            var b = r.Blocks[i];
            TryMinutes(b.From, out var from);
            TryMinutes(b.To, out var to);
            if (i == 0)
            {
                from += startShift;
            }

            if (i == r.Blocks.Count - 1)
            {
                to += endShift;
            }

            if (minuteOfDay < from || minuteOfDay >= to)
            {
                continue;
            }

            block = i;
            return b.Tasks[0].Spot;   // where it goes first; at the place it turns about the tasks in real time
        }

        return null;
    }
}
