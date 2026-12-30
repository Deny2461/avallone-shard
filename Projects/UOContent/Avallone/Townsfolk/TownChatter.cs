using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Server.Avallone.AI;
using Server.Logging;
using Server.Mobiles;
using Server.Network;

namespace Server.Avallone.Townsfolk;

// Town chatter, step 1 (the owner, chat, 2026-12-30: the ordinary townsfolk should talk to one another, and call out, emote
// or do something as people pass - waiters yell out, bards sing, seamstresses prick their fingers, bakers knead dough).
//
// What it does, and only beside a player who can see it:
// - a small ACT of the NPC's own trade, shown as an emote, or a CALL-OUT, spoken - every line from the approved file
//   Data/Avallone/town-acts.json, picked by the NPC's trade (its title);
// - an OPENER said to another townsperson standing close, by name. With avallone.chatter.talk on, the talk engine
//   (Exchange.TryStartBetween - the same starter the residents' meetings use) lets the model write the answer and a few
//   lines more; otherwise, or when the model gives nothing, the other one says a fixed approved reply.
// What it never does: speak for an NPC a player is talking or trading words with, or one in a fight, a hired escort, a
// resident on its routine, or a quarantined seat; speak beside a player who is in a conversation; move anybody; save
// anything. It writes to no saved field: all of its state is in memory and is gone at a restart.
//
// Switches, all off by default: avallone.chatter.acts (the fixed acts, call-outs and openers), avallone.chatter.talk
// (the model continues an opener) and avallone.chatter.follow (step 2, below). avallone.chatter.region: "" = every
// town, else only NPCs at home in that region.
//
// Step 2 (the owner, chat, 2026-12-30: when he sees one of these and stops, or moves towards it, something more should happen,
// and the model may take over). After an act or a call-out, a player who is within FollowRange tiles of that NPC and
// has stood still for two seconds, or has come two tiles closer, in the few seconds after it, gets ONE follow-up:
// - with another townsperson standing close to the one who acted, that one remarks on it and the two talk - the model
//   writes every line (Exchange.TryStartBetween; what was done is the record's first line, in asterisks);
// - with nobody close, the one who acted says one line to the player - the model's (Exchange.TryStartAside), or one of
//   its own approved call-outs if the model gives nothing or talk is off;
// - and if the player then speaks to it, the ordinary conversation is told what it was just doing (AskFor).
//
// Batch 2 (the owner, chat, 2026-12-30: they need to talk to one another more; and lines from the lore of the land - the
// Virtues, the shrines, the old tales - with each town of Virtue speaking of its own).
// - Two who talk may stand PairRange tiles apart (a setting now, 5; it was 3 in code), and one who has only done an act
//   may open or be opened to: on live an opener came due about ten times in a look and found a pair twice.
// - A share of the call-outs, the act-and-line pairs and the openers (avallone.chatter.lorePercent, 12) is drawn from
//   the file's LORE lines - the NPC's own town of Virtue, its trade's lore lines, the old tales, the lore openers -
//   instead of the everyday ones. One dial for all of it (the owner's look on dev, 2026-12-30: at 25 in 100, with the trades'
//   Virtue lines mixed in among the everyday ones as well, it was a little too much of the Virtues and the lore).
//   Same approved-file rule: every word is in the file.
public sealed class ChatterFamily
{
    public string Key { get; set; }
    public string[] Roles { get; set; }
    public string[] Work { get; set; }
    public string[] Acts { get; set; }
    public string[] Calls { get; set; }
    public string[][] Both { get; set; }
    public string[] Lore { get; set; }         // batch 2: this trade's lore-flavoured call-outs; may be absent
    public string[][] LoreBoth { get; set; }   // batch 2: and its lore-flavoured act-and-line pairs; may be absent
}

// Batch 2: the lines anyone at home in one town of Virtue may say ("Honor is Trinsic's Virtue. We even argue politely.").
public sealed class ChatterTown
{
    public string Town { get; set; }
    public string Virtue { get; set; }
    public string[] Calls { get; set; }
}

public sealed class ChatterFile
{
    public int Version { get; set; }
    public string Note { get; set; }
    public string[] Openers { get; set; }
    public string[] Replies { get; set; }
    public ChatterFamily[] Families { get; set; }
    public ChatterTown[] Towns { get; set; }   // batch 2; may be absent (an older file)
    public string[] Tales { get; set; }        // batch 2: old tales anyone may say; may be absent
    public string[] LoreOpeners { get; set; }  // batch 2: openers that touch the lore; may be absent
    public string[] LoreReplies { get; set; }  // batch 2: the fixed replies to those; may be absent
}

public static class TownChatter
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(TownChatter));

    internal const string FilePath = "Data/Avallone/town-acts.json";
    private const int RecentKept = 8;      // an NPC does not repeat any of its last few lines
    private const int QuietMs = 4000;      // one who has just done an act neither opens nor is opened to for this long
    private const int TownOfLore = 40;     // of the lore call-outs, this many in 100 are the town's own ...
    private const int TradeOfLore = 30;    // ... this many the trade's own lore lines, and the rest old tales
    private const int HoldMs = 5000;       // the two stand still this long from an opener (renewed while they talk)
    private const int FollowRange = 6;     // step 2: the player is this close to the one who acted ...
    private const int FollowStillMs = 2000;    // ... and has not moved for this long since the act ...
    private const int FollowCloser = 2;        // ... or has come this many tiles closer ...
    private const int FollowWindowMs = 8000;   // ... within this long after it
    private const int JustMs = 90000;      // a conversation is told of an act this recent

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip
    };

    // The same plain-text rule the routines file uses for a spoken line, a little longer (a verse of a song).
    private static readonly Regex _plainLine = new(@"^[A-Za-z][A-Za-z0-9' ,.;:!?\-]{0,99}\z");
    // What the brain accepts as a scene's "doing" (brain/exchange.py _SCENE) - checked here so a bad file never ships.
    private static readonly Regex _plainDoing = new(@"^[A-Za-z][A-Za-z' ,\-]{2,60}\z");
    private static readonly Regex _plainKey = new(@"^[a-z][a-z ]{1,30}\z");

    public static bool ActsOn { get; private set; }
    public static bool TalkOn { get; private set; }
    public static string OnlyRegion { get; private set; } = "";
    public static int Range { get; private set; } = 8;
    public static int ActGapMs { get; private set; } = 12000;
    public static int ActRestMs { get; private set; } = 40000;
    public static int TalkGapMs { get; private set; } = 45000;
    public static int TalkRestMs { get; private set; } = 120000;
    public static bool FollowOn { get; private set; }
    public static int FollowGapMs { get; private set; } = 25000;
    public static int PairRange { get; private set; } = 5;     // two townsfolk this close may exchange an opener
    public static int LorePercent { get; private set; } = 12;  // of call-outs, pairs and openers, this many in 100 are lore

    internal static ChatterFile File { get; private set; }
    private static readonly Dictionary<string, ChatterFamily> _byRole = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string[]> _byTown = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Npc
    {
        public long RestUntil;
        public long TalkUntil;     // rest after a talk only - a neighbour who has merely done an act may still answer
        public long QuietUntil;    // batch 2: it has this moment done an act (its spoken half may still be to come)
        public readonly List<string> Recent = new(RecentKept);
        // Step 2: the last thing it was watched doing, by whom and when - for that player's conversation with it.
        public PlayerMobile Watcher;
        public long JustAt;
        public string Work, Did, Called, SaidAfter;
    }

    private sealed class Seen
    {
        public bool Known;
        public long NextAct;
        public long NextTalk;
        public Point3D Last;
        // Step 2: the act this player may still stop to watch (one at a time), and when the next follow-up may be.
        public BaseCreature ActBy;
        public long ActAt;
        public Point3D ActFrom;
        public int ActDist;
        public string Did, Called;
        public long NextFollow;
    }

    private static readonly ConditionalWeakTable<Mobile, Npc> _npcs = new();
    private static readonly ConditionalWeakTable<PlayerMobile, Seen> _seen = new();

    // Seams for the tests: the dice, and every line as it is said (who, the words, whether it was an emote).
    internal static Func<int, int> Roll = Utility.Random;
    internal static Func<long> Clock = () => Core.TickCount;
    internal static Action<Mobile, string, bool> Said;

    private static int _acts, _calls, _openers, _talks, _followTalks, _asides, _followFixed;
    // Batch 2: how often an opener or a neighbour's remark was due, and how often nobody was in reach for it.
    private static int _lore, _loreOpeners, _pairDue, _pairNone, _followDue, _followAlone;

    public static void Configure()
    {
        ActsOn = ServerConfiguration.GetOrUpdateSetting("avallone.chatter.acts", false);
        TalkOn = ServerConfiguration.GetOrUpdateSetting("avallone.chatter.talk", false);
        OnlyRegion = (ServerConfiguration.GetOrUpdateSetting("avallone.chatter.region", "") ?? "").Trim();
        Range = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.range", 8), 3, 12);
        ActGapMs = 1000 * Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.actGapSeconds", 12), 4, 600);
        ActRestMs = 1000 * Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.actRestSeconds", 40), 5, 3600);
        TalkGapMs = 1000 * Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.talkGapSeconds", 45), 20, 3600);
        TalkRestMs = 1000 * Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.talkRestSeconds", 120), 20, 3600);
        FollowOn = ServerConfiguration.GetOrUpdateSetting("avallone.chatter.follow", false);
        FollowGapMs = 1000 * Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.followGapSeconds", 25), 10, 3600);
        PairRange = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.pairRange", 5), 2, 8);
        LorePercent = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.chatter.lorePercent", 12), 0, 60);

        var path = Path.Combine(Core.BaseDirectory, FilePath);
        var file = Read(path, out var why);
        if (file == null)
        {
            if (ActsOn || TalkOn)
            {
                logger.Warning("Chatter: switched on but {Path} is left out - {Why}; chatter stays off", FilePath, why);
            }

            return;
        }

        Use(file);
    }

    public static void Initialize()
    {
        if (File == null || !(ActsOn || TalkOn))
        {
            return;
        }

        var lines = 0;
        foreach (var f in File.Families)
        {
            lines += f.Acts.Length + f.Calls.Length + f.Both.Length;
        }

        var townLines = 0;
        foreach (var t in File.Towns)
        {
            townLines += t.Calls.Length;
        }

        var tradeLore = 0;
        foreach (var f in File.Families)
        {
            tradeLore += f.Lore.Length + f.LoreBoth.Length;
        }

        logger.Information(
            "Chatter: {Families} trades, {Lines} lines; acts {Acts}, talk {Talk}, stop-and-watch {Follow}; {Where}; a bit every ~{Gap} s, an opener every ~{TalkGap} s, a follow-up at most every ~{FollowGap} s",
            File.Families.Length, lines, ActsOn ? "ON" : "off", TalkOn ? "ON" : "off", FollowOn ? "ON" : "off",
            OnlyRegion.Length == 0 ? "every town" : $"only {OnlyRegion}", ActGapMs / 1000, TalkGapMs / 1000, FollowGapMs / 1000);
        logger.Information(
            "Chatter: lore - {TownLines} lines for {Towns} towns of Virtue, {TradeLore} trade lore lines, {Tales} old tales, {Openers} lore openers; {Share} in 100; two may talk {Reach} tiles apart",
            townLines, File.Towns.Length, tradeLore, File.Tales.Length, File.LoreOpeners.Length, LorePercent, PairRange);
        Timer.DelayCall(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), Tick);
        Timer.DelayCall(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(10), Tally);
    }

    // ---- the file --------------------------------------------------------------------------------------------------

    internal static ChatterFile Read(string path, out string why)
    {
        why = null;
        try
        {
            if (!System.IO.File.Exists(path))
            {
                why = "no such file";
                return null;
            }

            var file = JsonSerializer.Deserialize<ChatterFile>(System.IO.File.ReadAllText(path), _json);
            why = Problem(file);
            return why == null ? file : null;
        }
        catch (Exception e)
        {
            why = $"not readable ({e.GetType().Name})";
            return null;
        }
    }

    // null = usable. The first thing wrong otherwise: the whole file is left out, never half of it.
    internal static string Problem(ChatterFile file)
    {
        if (file?.Families is not { Length: > 0 })
        {
            return "no trades";
        }

        if (file.Openers is not { Length: > 0 } || file.Replies is not { Length: > 0 })
        {
            return "no openers or no replies";
        }

        foreach (var o in file.Openers)
        {
            if (o == null || o.Split("{name}").Length != 2 || !_plainLine.IsMatch(o.Replace("{name}", "Osric", StringComparison.Ordinal)))
            {
                return $"opener not plain, or without exactly one {{name}}: {o}";
            }
        }

        foreach (var r in file.Replies)
        {
            if (r == null || !_plainLine.IsMatch(r))
            {
                return $"reply not plain: {r}";
            }
        }

        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in file.Families)
        {
            if (f?.Key == null || !_plainKey.IsMatch(f.Key) || !keys.Add(f.Key))
            {
                return $"a trade with no key, a key that is not plain, or a key twice: {f?.Key}";
            }

            if (f.Roles is not { Length: > 0 } || f.Work is not { Length: > 0 } || f.Acts == null || f.Calls == null || f.Both == null ||
                f.Acts.Length + f.Calls.Length + f.Both.Length == 0)
            {
                return $"{f.Key}: roles, work and at least one line are needed";
            }

            foreach (var r in f.Roles)
            {
                if (string.IsNullOrWhiteSpace(r) || !roles.Add(r.Trim()))
                {
                    return $"{f.Key}: an empty role, or a role in two trades: {r}";
                }
            }

            foreach (var w in f.Work)
            {
                if (w == null || !_plainDoing.IsMatch(w))
                {
                    return $"{f.Key}: work not plain: {w}";
                }
            }

            foreach (var t in f.Acts)
            {
                if (t == null || !_plainLine.IsMatch(t))
                {
                    return $"{f.Key}: act not plain: {t}";
                }
            }

            foreach (var t in f.Calls)
            {
                if (t == null || !_plainLine.IsMatch(t))
                {
                    return $"{f.Key}: call-out not plain: {t}";
                }
            }

            foreach (var b in f.Both)
            {
                if (b is not { Length: 2 } || b[0] == null || b[1] == null || !_plainLine.IsMatch(b[0]) || !_plainLine.IsMatch(b[1]))
                {
                    return $"{f.Key}: an act-and-line pair that is not two plain lines";
                }
            }

            foreach (var t in f.Lore ?? [])
            {
                if (t == null || !_plainLine.IsMatch(t))
                {
                    return $"{f.Key}: lore line not plain: {t}";
                }
            }

            foreach (var b in f.LoreBoth ?? [])
            {
                if (b is not { Length: 2 } || b[0] == null || b[1] == null || !_plainLine.IsMatch(b[0]) || !_plainLine.IsMatch(b[1]))
                {
                    return $"{f.Key}: a lore act-and-line pair that is not two plain lines";
                }
            }
        }

        // Batch 2. Both parts may be absent (an older file); present, every line obeys the same rule.
        var towns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in file.Towns ?? [])
        {
            if (string.IsNullOrWhiteSpace(t?.Town) || !towns.Add(t.Town.Trim()) || t.Calls is not { Length: > 0 })
            {
                return $"a town with no name, a town twice, or a town with no lines: {t?.Town}";
            }

            foreach (var c in t.Calls)
            {
                if (c == null || !_plainLine.IsMatch(c))
                {
                    return $"{t.Town}: town line not plain: {c}";
                }
            }
        }

        foreach (var c in file.Tales ?? [])
        {
            if (c == null || !_plainLine.IsMatch(c))
            {
                return $"old tale not plain: {c}";
            }
        }

        foreach (var o in file.LoreOpeners ?? [])
        {
            if (o == null || o.Split("{name}").Length != 2 || !_plainLine.IsMatch(o.Replace("{name}", "Osric", StringComparison.Ordinal)))
            {
                return $"lore opener not plain, or without exactly one {{name}}: {o}";
            }
        }

        foreach (var r in file.LoreReplies ?? [])
        {
            if (r == null || !_plainLine.IsMatch(r))
            {
                return $"lore reply not plain: {r}";
            }
        }

        return null;
    }

    private static void Use(ChatterFile file)
    {
        File = file;
        _byRole.Clear();
        _byTown.Clear();
        if (file == null)
        {
            return;
        }

        file.Towns ??= [];
        file.Tales ??= [];
        file.LoreOpeners ??= [];
        file.LoreReplies ??= [];
        foreach (var f in file.Families)
        {
            f.Lore ??= [];
            f.LoreBoth ??= [];
            foreach (var r in f.Roles)
            {
                _byRole[r.Trim()] = f;
            }
        }

        foreach (var t in file.Towns)
        {
            _byTown[t.Town.Trim()] = t.Calls;
        }
    }

    internal static ChatterFamily FamilyOf(BaseCreature bc) =>
        File != null && _byRole.TryGetValue(TownsfolkTalk.RoleOf(bc), out var f) ? f : null;

    // ---- who may -----------------------------------------------------------------------------------------------------

    private static bool InScope(BaseCreature bc) =>
        OnlyRegion.Length == 0 ||
        Region.Find(bc.Home != Point3D.Zero ? bc.Home : bc.Location, bc.Map).IsPartOf(OnlyRegion);

    // Asked afresh before every line, the delayed ones too.
    internal static bool Fit(BaseCreature bc) =>
        bc is { Deleted: false, Alive: true, Combatant: null, ControlMaster: null, Hidden: false } &&
        bc.Map != null && bc.Map != Map.Internal && TownsfolkTalk.IsTownsperson(bc) && !Conversation.HasPartner(bc) &&
        bc.AIObject is not Server.Avallone.Routines.ResidentAI && FamilyOf(bc) != null && InScope(bc);

    private static bool Rested(Mobile m, long now) => !_npcs.TryGetValue(m, out var n) || now >= n.RestUntil;

    private static bool TalkRested(Mobile m, long now) => !_npcs.TryGetValue(m, out var n) || now >= n.TalkUntil;

    // Batch 2: free for an opener - rested from talk, and not this very moment in the middle of an act of its own.
    private static bool FreeToTalk(Mobile m, long now) =>
        !_npcs.TryGetValue(m, out var n) || now >= n.TalkUntil && now >= n.QuietUntil;

    private static void RestFromTalk(Mobile m, long until)
    {
        Rest(m, until);
        var n = _npcs.GetOrCreateValue(m);
        if (until > n.TalkUntil)
        {
            n.TalkUntil = until;
        }
    }

    private static void Rest(Mobile m, long until)
    {
        var n = _npcs.GetOrCreateValue(m);
        if (until > n.RestUntil)
        {
            n.RestUntil = until;
        }
    }

    // ---- the tick ----------------------------------------------------------------------------------------------------

    private static void Tick()
    {
        if (File == null || !(ActsOn || TalkOn))
        {
            return;
        }

        var now = Clock();
        foreach (var ns in NetState.Instances)
        {
            if (ns.Mobile is PlayerMobile p)
            {
                Near(p, now);
            }
        }
    }

    private static void Tally()
    {
        if (_acts + _calls + _openers + _talks + _followTalks + _asides + _followFixed + _pairDue + _followDue > 0)
        {
            logger.Information(
                "Chatter: in the last ten minutes {Acts} act(s), {Calls} call-out(s), {Openers} opener(s), {Talks} of them carried on by the model; " +
                "stop-and-watch: {FollowTalks} talk(s) between two, {Asides} line(s) to the watcher from the model, {Fixed} fixed",
                _acts, _calls, _openers, _talks, _followTalks, _asides, _followFixed);
            logger.Information(
                "Chatter: of those {Lore} call-out(s) or act(s) and {LoreOpeners} opener(s) were lore lines; an opener was due {PairDue} time(s) and found no two in reach {PairNone} time(s); " +
                "a stop-and-watch was due {FollowDue} time(s) and found no neighbour in reach {FollowAlone} time(s)",
                _lore, _loreOpeners, _pairDue, _pairNone, _followDue, _followAlone);
            _acts = _calls = _openers = _talks = _followTalks = _asides = _followFixed = 0;
            _lore = _loreOpeners = _pairDue = _pairNone = _followDue = _followAlone = 0;
        }
    }

    private static readonly List<BaseCreature> _free = [];

    // One player's surroundings, once: at most one thing is started per call.
    internal static void Near(PlayerMobile p, long now)
    {
        if (File == null || !(ActsOn || TalkOn) || p is not { Deleted: false, Alive: true, Hidden: false } || p.Map == null ||
            p.Map == Map.Internal || Conversation.Partner(p) != null)
        {
            return;
        }

        var seen = _seen.GetOrCreateValue(p);
        var moving = seen.Known && seen.Last != p.Location;
        seen.Last = p.Location;
        if (!seen.Known)
        {
            seen.Known = true;
            seen.NextAct = now + 2000 + Roll(4000);
            seen.NextTalk = now + 6000 + Roll(10000);
        }

        _free.Clear();
        var talking = false;
        foreach (var bc in p.Map.GetMobilesInRange<BaseCreature>(p.Location, Range))
        {
            if (Exchange.Involves(bc))
            {
                Hold(bc, now, 3000);   // two who are talking stand still while they do
                talking = true;
                continue;
            }

            if (Fit(bc) && p.CanSee(bc) && p.InLOS(bc))
            {
                _free.Add(bc);
            }
        }

        if (_free.Count == 0)
        {
            seen.ActBy = null;
            return;
        }

        if (seen.ActBy != null && TryFollow(p, seen, now))
        {
            seen.NextFollow = now + Spread(FollowGapMs);
            seen.NextAct = Math.Max(seen.NextAct, now + 6000);
            seen.NextTalk = Math.Max(seen.NextTalk, now + 15000);
            return;
        }

        if (now >= seen.NextTalk && !Exchange.Running && TryPair(p, now))
        {
            seen.NextTalk = now + Spread(TalkGapMs);
            seen.NextAct = Math.Max(seen.NextAct, now + 6000);
            return;
        }

        if (ActsOn && now >= seen.NextAct && TryAct(p, seen, moving, talking, now))
        {
            seen.NextAct = now + Spread(ActGapMs);
        }
    }

    private static int Tiles(Mobile a, Mobile b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

    private static string PlaceOf(BaseCreature bc)
    {
        var town = TownsfolkCensus.TownAt(bc.Map, bc.Home != Point3D.Zero ? bc.Home : bc.Location);
        return town != null && _plainDoing.IsMatch($"in {town}") ? $"in {town}" : "in town";
    }

    // ---- step 2: the player has stopped to watch ------------------------------------------------------------------------

    // True when a follow-up was started. The act is used up by its first try, started or not.
    private static bool TryFollow(PlayerMobile p, Seen seen, long now)
    {
        var a = seen.ActBy;
        if (!FollowOn || now - seen.ActAt > FollowWindowMs || !_free.Contains(a))
        {
            seen.ActBy = null;   // too late, or the one who acted is no longer free, in sight and in range
            return false;
        }

        var tiles = Tiles(p, a);
        if (now - seen.ActAt < FollowStillMs || tiles > FollowRange ||
            !(p.Location == seen.ActFrom || tiles <= seen.ActDist - FollowCloser))
        {
            return false;        // not yet: walking by, or too far off - looked at again until the window closes
        }

        seen.ActBy = null;
        if (now < seen.NextFollow || Exchange.Running)
        {
            return false;
        }

        var fa = FamilyOf(a);
        var work = fa.Work[Roll(fa.Work.Length)];
        var place = PlaceOf(a);
        var note = _npcs.GetOrCreateValue(a);
        note.Work = work;

        // Somebody close to the one who acted says a word about it, and the two talk. What was done goes in as the
        // record's first line, in asterisks: the brain reads such a line as seen, not as said to anybody.
        if (TalkOn)
        {
            _followDue++;
            BaseCreature b = null;
            foreach (var x in _free)
            {
                // First look in game (2026-12-30): five follow-ups, every one a line to the player and none a remark
                // from a neighbour - in a busy shop most neighbours had done an act of their own in the last 40 s. So
                // the one who answers needs only to be rested from TALK.
                if (x != a && TalkRested(x, now) && !string.IsNullOrWhiteSpace(x.Name) && x.InRange(a, PairRange) &&
                    (b == null || Tiles(x, a) < Tiles(b, a)))
                {
                    b = x;
                }
            }

            if (b == null)
            {
                _followAlone++;
            }
            else
            {
                var fb = FamilyOf(b);
                var opening = seen.Did != null ? $"*{seen.Did}*" : $"*calls out to the street: {seen.Called}*";
                if (Exchange.TryStartBetween(a, b, p, opening, null, place, work, fb.Work[Roll(fb.Work.Length)], 2 + Roll(3)))
                {
                    RestFromTalk(a, now + TalkRestMs);
                    RestFromTalk(b, now + TalkRestMs);
                    Hold(a, now, HoldMs);
                    Hold(b, now, HoldMs);
                    b.Direction = b.GetDirectionTo(a);
                    _followTalks++;
                    return true;
                }
            }
        }

        // Nobody close (or no talk was to be had): one line to the player. The model's if it will; else a call-out of
        // its own trade, which is also what it says when the model gives nothing.
        var fallback = fa.Calls.Length > 0 ? Pick(a, fa.Calls) : null;
        if (fallback == seen.Called)
        {
            fallback = fa.Calls.Length > 1 ? Pick(a, fa.Calls) : null;   // never the call-out it has just made
        }

        if (TalkOn && Exchange.TryStartAside(a, p, place, work, seen.Did, seen.Called, fallback, said => NoteSaid(a, p, said)))
        {
            Rest(a, now + ActRestMs);
            Hold(a, now, HoldMs);
            a.Direction = a.GetDirectionTo(p);
            _asides++;
            return true;
        }

        if (fallback == null || Conversation.Partner(p) != null)
        {
            return false;
        }

        Rest(a, now + ActRestMs);
        Hold(a, now, HoldMs);
        a.Direction = a.GetDirectionTo(p);
        Timer.StartTimer(TimeSpan.FromSeconds(1.0), () => SayToWatcher(a, p, fallback));
        _followFixed++;
        return true;
    }

    // The fixed follow-up line, a moment after the player stopped - unless anything has changed meanwhile.
    internal static bool SayToWatcher(BaseCreature bc, PlayerMobile p, string line)
    {
        if (!SayIfStill(bc, p, line))
        {
            return false;
        }

        NoteSaid(bc, p, line);
        return true;
    }

    private static void NoteSaid(BaseCreature bc, PlayerMobile p, string said)
    {
        if (_npcs.TryGetValue(bc, out var n) && n.Watcher == p)
        {
            n.SaidAfter = said;
            n.JustAt = Clock();
        }
    }

    // What `from`'s conversation with `npc` is told: what this player has just watched it do. Null for nearly everyone.
    public static ChatterAsk AskFor(Mobile npc, Mobile from) => AskFor(npc, from, Clock());

    internal static ChatterAsk AskFor(Mobile npc, Mobile from, long now)
    {
        if (!FollowOn || File == null || npc is not BaseCreature bc || from is not PlayerMobile p || !_npcs.TryGetValue(npc, out var n) ||
            n.Watcher != p || now - n.JustAt > JustMs || now < n.JustAt || n.Did == null && n.Called == null)
        {
            return null;
        }

        var work = n.Work ?? FamilyOf(bc)?.Work[0];
        return work == null ? null : new ChatterAsk(work, n.Did, n.Called, n.SaidAfter);
    }

    private static int Spread(int ms) => ms * 7 / 10 + Roll(ms * 6 / 10 + 1);   // 70% to 130%

    private static void Hold(BaseCreature bc, long now, int ms)
    {
        // Codex Routines 8, note 5: never one that somebody commands (a companion in a talk of its own nearby) - a
        // follow order given the moment its talk is cut off must not find it held.
        if (bc.ControlMaster == null && bc.AIObject is { } ai and not Server.Avallone.Routines.ResidentAI && ai.NextMove - now < ms)
        {
            ai.NextMove = now + ms;
        }
    }

    // ---- an act or a call-out ----------------------------------------------------------------------------------------

    private static bool TryAct(PlayerMobile p, Seen seen, bool moving, bool talking, long now)
    {
        // Batch 2 (the owner on live, 2026-12-30: the lines come faster than he can read them): while two are talking beside
        // this player nobody else SPEAKS - the rest of the street keeps to silent acts until they have done.
        var rested = _free.FindAll(bc => Rested(bc, now) && (!talking || FamilyOf(bc).Acts.Length > 0));
        if (rested.Count == 0)
        {
            return false;
        }

        var bc = rested[Roll(rested.Count)];
        var f = FamilyOf(bc);
        // Someone walking past is called to; someone standing by sees the work.
        var roll = Roll(100);
        var kind = talking ? 'a' : moving ? roll < 55 ? 'c' : roll < 80 ? 'b' : 'a' : roll < 50 ? 'a' : roll < 80 ? 'b' : 'c';
        if (kind == 'c' && f.Calls.Length == 0 || kind == 'a' && f.Acts.Length == 0 || kind == 'b' && f.Both.Length == 0)
        {
            kind = f.Acts.Length > 0 ? 'a' : f.Calls.Length > 0 ? 'c' : 'b';
        }

        Rest(bc, now + ActRestMs);
        _npcs.GetOrCreateValue(bc).QuietUntil = now + QuietMs;
        string did = null, called = null;
        switch (kind)
        {
            case 'a':
                {
                    did = Pick(bc, f.Acts);
                    Emote(bc, did);
                    _acts++;
                    break;
                }
            case 'c':
                {
                    bc.Direction = bc.GetDirectionTo(p);
                    called = Pick(bc, CallsFor(bc, f));
                    Say(bc, called);
                    _calls++;
                    break;
                }
            default:
                {
                    // Batch 2: within the lore share, one of the trade's lore pairs (the dice only where it has any).
                    var pairs = f.Both;
                    if (f.LoreBoth.Length > 0 && Roll(100) < LorePercent)
                    {
                        pairs = f.LoreBoth;
                        _lore++;
                    }

                    var first = new string[pairs.Length];
                    for (var i = 0; i < first.Length; i++)
                    {
                        first[i] = pairs[i][1];   // remembered by the spoken half: the same lead-in may open two lines
                    }

                    var line = Pick(bc, first);
                    var act = Array.Find(pairs, b => b[1] == line)[0];
                    did = act;
                    Emote(bc, act);
                    _acts++;
                    Timer.StartTimer(TimeSpan.FromSeconds(1.3), () => SayAfterAct(bc, p, act, line));
                    break;
                }
        }

        if (FollowOn)
        {
            // Step 2: this player may now stop to watch it; and a conversation they begin with it is told of it.
            seen.ActBy = bc;
            seen.ActAt = now;
            seen.ActFrom = p.Location;
            seen.ActDist = Tiles(p, bc);
            seen.Did = did;
            seen.Called = called;
            var n = _npcs.GetOrCreateValue(bc);
            n.Watcher = p;
            n.JustAt = now;
            n.Work = null;
            n.Did = did;
            n.Called = called;
            n.SaidAfter = null;
        }

        return true;
    }

    // Batch 2: which lines a call-out is drawn from. Mostly the NPC's everyday trade lines; LorePercent in 100 are lore -
    // the lines of its own town of Virtue, its trade's own lore lines, or an old tale. The dice are thrown only when
    // there is lore to draw, so a file without any behaves exactly as before.
    internal static string[] CallsFor(BaseCreature bc, ChatterFamily f)
    {
        var tales = File.Tales.Length > 0;
        var trade = f.Lore.Length > 0;
        if (f.Calls.Length > 0 && (LorePercent == 0 || _byTown.Count == 0 && !tales && !trade))
        {
            return f.Calls;
        }

        string[] town = null;
        var name = TownsfolkCensus.TownAt(bc.Map, bc.Home != Point3D.Zero ? bc.Home : bc.Location);
        if (name != null)
        {
            _byTown.TryGetValue(name, out town);
        }

        if (town == null && !tales && !trade || Roll(100) >= LorePercent)
        {
            return f.Calls;
        }

        _lore++;
        return LoreKind(Roll(100), town != null, trade, tales) switch
        {
            't' => town,
            'f' => f.Lore,
            _   => File.Tales
        };
    }

    // Which lore a lore call-out is: 't' = the town's own lines, 'f' = the trade's (its family's), 'o' = an old tale.
    // Of a roll in 100 the first TownOfLore are the town's, the next TradeOfLore the trade's, the rest old tales; a
    // kind there is none of gives its share to the next one there is. At least one of the three must be there.
    internal static char LoreKind(int roll, bool town, bool trade, bool tales)
    {
        if (town && (roll < TownOfLore || !trade && !tales))
        {
            return 't';
        }

        if (trade && (roll < TownOfLore + TradeOfLore || !tales))
        {
            return 'f';
        }

        return tales ? 'o' : town ? 't' : 'f';
    }

    // The spoken half of an act-and-line pair. Codex Routines 8, note 3: once it is really said, a conversation this
    // player then begins with the NPC is told of the line as well as of the act.
    internal static bool SayAfterAct(BaseCreature bc, PlayerMobile p, string act, string line)
    {
        if (!SayIfStill(bc, p, line))
        {
            return false;
        }

        if (_npcs.TryGetValue(bc, out var n) && n.Watcher == p && n.Did == act && n.Called == null)
        {
            n.Called = line;
        }

        return true;
    }

    // The spoken half of an act-and-line pair, a moment after the act - unless anything has changed meanwhile.
    internal static bool SayIfStill(BaseCreature bc, PlayerMobile p, string line)
    {
        if (!Fit(bc) || Exchange.Involves(bc) || p is not { Deleted: false } || Conversation.Partner(p) != null ||
            bc.Map != p.Map || !bc.InRange(p, Range + 4))
        {
            return false;
        }

        Say(bc, line);
        return true;
    }

    // One of the lines this NPC has not used lately.
    internal static string Pick(Mobile m, string[] lines)
    {
        var n = _npcs.GetOrCreateValue(m);
        var fresh = Array.FindAll(lines, l => !n.Recent.Contains(l));
        var line = fresh.Length > 0 ? fresh[Roll(fresh.Length)] : lines[Roll(lines.Length)];
        n.Recent.Remove(line);
        n.Recent.Add(line);
        if (n.Recent.Count > RecentKept)
        {
            n.Recent.RemoveAt(0);
        }

        return line;
    }

    private static void Emote(Mobile m, string text)
    {
        m.Emote($"*{text}*");
        Said?.Invoke(m, text, true);
    }

    private static void Say(Mobile m, string text)
    {
        m.Say(text);
        Said?.Invoke(m, text, false);
    }

    // ---- an opener between two ---------------------------------------------------------------------------------------

    private static bool TryPair(PlayerMobile p, long now)
    {
        BaseCreature a = null, b = null;
        var found = 0;
        _pairDue++;
        foreach (var x in _free)
        {
            // Batch 2 (the owner on live, 2026-12-30: they need to talk to one another more): rested from TALK is enough. The
            // 40 s rest after an act used to count here too, and beside a player most of a shop had done one.
            if (!FreeToTalk(x, now) || string.IsNullOrWhiteSpace(x.Name))
            {
                continue;
            }

            foreach (var y in _free)
            {
                // Each pair is met twice, once each way round, so who opens is drawn fairly. Reservoir pick of one.
                if (y != x && FreeToTalk(y, now) && !string.IsNullOrWhiteSpace(y.Name) && x.InRange(y, PairRange) && Roll(++found) == 0)
                {
                    a = x;
                    b = y;
                }
            }
        }

        if (a == null)
        {
            _pairNone++;
            return false;
        }

        // Batch 2: within the lore share, an opener that touches the lore - and the fixed reply that fits one.
        var lore = File.LoreOpeners.Length > 0 && Roll(100) < LorePercent;
        var line = Pick(a, lore ? File.LoreOpeners : File.Openers).Replace("{name}", b.Name.Trim(), StringComparison.Ordinal);
        if (!_plainLine.IsMatch(line))
        {
            return false;   // a name the plain-text rule cannot carry: nothing is said
        }

        var reply = Pick(b, lore && File.LoreReplies.Length > 0 ? File.LoreReplies : File.Replies);
        if (lore)
        {
            _loreOpeners++;
        }
        var fa = FamilyOf(a);
        var fb = FamilyOf(b);
        var place = PlaceOf(a);

        RestFromTalk(a, now + TalkRestMs);
        RestFromTalk(b, now + TalkRestMs);
        Hold(a, now, HoldMs);
        Hold(b, now, HoldMs);
        a.Direction = a.GetDirectionTo(b);
        b.Direction = b.GetDirectionTo(a);
        Say(a, line);
        _openers++;

        if (TalkOn && Exchange.TryStartBetween(a, b, p, line, reply, place, fa.Work[Roll(fa.Work.Length)],
                fb.Work[Roll(fb.Work.Length)], 2 + Roll(3)))
        {
            _talks++;
            return true;   // the model answers; the fixed reply is its fallback
        }

        Timer.StartTimer(TimeSpan.FromSeconds(1.5), () => ReplyIfStill(a, b, p, reply));
        return true;
    }

    // The fixed reply to an opener, a moment later - dropped if either has been spoken to, or anything else has changed.
    internal static bool ReplyIfStill(BaseCreature a, BaseCreature b, PlayerMobile p, string reply)
    {
        if (!Fit(b) || !Fit(a) || Exchange.Involves(b) || Exchange.Involves(a) || a.Map != b.Map || !b.InRange(a, PairRange + 3) ||
            p is not { Deleted: false } || Conversation.Partner(p) != null || p.Map != b.Map || !b.InRange(p, Range + 4))
        {
            return false;
        }

        Say(b, reply);
        return true;
    }

    // ---- tests -------------------------------------------------------------------------------------------------------

    internal static void SetForTests(bool acts, bool talk, string region = "", bool follow = false)
    {
        ActsOn = acts;
        TalkOn = talk;
        OnlyRegion = region ?? "";
        FollowOn = follow;
    }

    internal static void LoadForTests(ChatterFile file) => Use(file);

    internal static void SetReachForTests(int pairRange, int lorePercent)
    {
        PairRange = pairRange;
        LorePercent = lorePercent;
    }

    internal static (int Lore, int LoreOpeners, int PairDue, int PairNone, int FollowDue, int FollowAlone) CountsForTests =>
        (_lore, _loreOpeners, _pairDue, _pairNone, _followDue, _followAlone);

    internal static void ResetForTests()
    {
        ActsOn = TalkOn = FollowOn = false;
        FollowGapMs = 25000;
        OnlyRegion = "";
        Range = 8;
        ActGapMs = 12000;
        ActRestMs = 40000;
        TalkGapMs = 45000;
        TalkRestMs = 120000;
        PairRange = 5;
        LorePercent = 12;
        Roll = Utility.Random;
        Clock = () => Core.TickCount;
        Said = null;
        _npcs.Clear();
        _seen.Clear();
        _acts = _calls = _openers = _talks = _followTalks = _asides = _followFixed = 0;
        _lore = _loreOpeners = _pairDue = _pairNone = _followDue = _followAlone = 0;
        Use(null);
    }
}
