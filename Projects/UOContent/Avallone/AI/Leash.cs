using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Server.Engines.Spawners;
using Server.Logging;
using Server.Mobiles;

namespace Server.Avallone.AI;

// Ordinary townsfolk off the leash a little (the owner, chat, 2026-12-28): those whose home spot is indoors may wander one or
// two tiles further than their own range, even if that takes them out of the door; those outdoors three or four.
//
// Nothing is saved (Codex Routines 5, R5-01): the extra is kept here, in memory, beside the NPC's own RangeHome, which
// this file never writes - so a staff-set range stays as staff set it, and with the switch off, or on an older build,
// every NPC is exactly as it was. Off by default (avallone.townsfolk.leash).
//
// The stock wander is a random step one decision in four, in a random direction - it drifts about the home tile
// however wide the range is (the owner: still as bunched up as ever). So a townsperson on the leash walks instead: a spot
// somewhere inside its range, stand there a while, then another.
public static class Leash
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(Leash));

    private const int ViewRange = 24;
    private const int WalkedKept = 6;

    public static bool Enabled { get; private set; }
    public static int IndoorMax { get; private set; }
    public static int OutdoorMax { get; private set; }
    public static string OnlyRegion { get; private set; } = "";   // "" = every town; else only NPCs whose home is in it

    private sealed class Stroll
    {
        public int Extra;
        public Point3D To;
        public int Blocked;
        public long RestUntil;
        public long PlacedAt;
        public List<Point3D> Walked;   // the last few spots it reached on its own feet
    }

    private static readonly ConditionalWeakTable<BaseCreature, Stroll> _strolls = new();
    private static int _enrolled;

    public static void Configure()
    {
        Enabled = ServerConfiguration.GetOrUpdateSetting("avallone.townsfolk.leash", false);
        IndoorMax = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.townsfolk.leashIndoorMax", 2), 0, 6);
        OutdoorMax = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.townsfolk.leashOutdoorMax", 4), 0, 10);
        OnlyRegion = (ServerConfiguration.GetOrUpdateSetting("avallone.townsfolk.leashRegion", "") ?? "").Trim();
    }

    public static void Initialize()
    {
        if (Enabled)
        {
            Timer.DelayCall(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5), Sweep);   // again for the newly spawned
        }
    }

    // Asked afresh every time it is about to be moved (R5-02): enrolment is only "was a spawner-placed townsperson at
    // the last sweep"; since then it may have been hired as an escort, lent a routine, drawn into a fight or a talk.
    private static bool Eligible(BaseCreature m) =>
        Enabled && m is { Deleted: false, Alive: true, Controlled: false, ControlMaster: null, Combatant: null } &&
        m.Map != null && m.Map != Map.Internal && m.Home != Point3D.Zero && TownsfolkTalk.IsTownspersonType(m) &&
        m.AIObject is not Server.Avallone.Routines.ResidentAI && !Conversation.HasPartner(m);

    private static int RangeOf(BaseCreature m, Stroll s) => Math.Max(0, m.RangeHome) + s.Extra;

    public static bool TryStroll(BaseAI ai)
    {
        var m = ai.Mobile;
        if (!Enabled || m == null || !_strolls.TryGetValue(m, out var s) || !Eligible(m))
        {
            return false;
        }

        var r = RangeOf(m, s);
        if (r <= 0)
        {
            return false;   // told to stand at its post, and no extra: the stock rule
        }

        var now = Core.TickCount;
        if (now < s.RestUntil)
        {
            return true;
        }

        var there = s.To != Point3D.Zero && m.X == s.To.X && m.Y == s.To.Y;
        if (there || s.Blocked > 6)
        {
            // Arrived, or the way is shut (a wall, a counter): stand a while, then somewhere else.
            if (there)
            {
                s.Walked ??= new List<Point3D>(WalkedKept);
                s.Walked.Remove(m.Location);
                s.Walked.Add(m.Location);
                if (s.Walked.Count > WalkedKept)
                {
                    s.Walked.RemoveAt(0);
                }
            }

            s.To = Point3D.Zero;
            s.Blocked = 0;
            s.RestUntil = now + (there ? 3000 + Utility.Random(9000) : 500 + Utility.Random(1500));
            return true;
        }

        if (s.To == Point3D.Zero)
        {
            // Somewhere well away from where it stands, when the range allows: the better of two draws.
            var best = Point3D.Zero;
            for (var i = 0; i < 2; i++)
            {
                var p = new Point3D(m.Home.X - r + Utility.Random(2 * r + 1), m.Home.Y - r + Utility.Random(2 * r + 1), m.Z);
                if (best == Point3D.Zero || m.GetDistanceToSqrt(p) > m.GetDistanceToSqrt(best))
                {
                    best = p;
                }
            }

            s.To = best;
        }

        var res = ai.DoMoveImpl(m.GetDirectionTo(s.To), false);
        if (res == MoveResult.Blocked)
        {
            s.Blocked++;
        }
        else if (res is MoveResult.Success or MoveResult.SuccessAutoTurn)
        {
            s.Blocked = 0;
        }

        return true;
    }

    // Town NPCs only move while a player is near, so each arrival found them where they last stood (the owner: it takes a
    // while for them to spread out). When their part of the map wakes, each may be set down on a spot inside its range.
    public static void OnActivate(BaseCreature m)
    {
        if (!Enabled || m == null || !_strolls.TryGetValue(m, out var s))
        {
            return;
        }

        var now = Core.TickCount;
        if (s.PlacedAt != 0 && now - s.PlacedAt < 60000)
        {
            return;
        }

        s.PlacedAt = now;
        Timer.StartTimer(TimeSpan.FromMilliseconds(Utility.Random(2000)), () => Place(m, s));
    }

    private static bool Seen(Map map, Point3D p)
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

    // Set down only on a spot it has itself walked to since the shard started (Codex Routines 6, the owner's choice
    // 2026-12-29): it got there on its own feet and walked on from there, so the spot is part of its own ground - no
    // guess about floors, doors, drops or decks. After a restart nobody has walked anywhere yet, so nobody is set down
    // until they have. Everything else is asked again here, after the delay: who it is now, whether the spot is free,
    // and whether anyone can see where it stands OR where it would appear.
    private static void Place(BaseCreature m, Stroll s)
    {
        if (!Eligible(m) || s.Walked == null || s.Walked.Count == 0)
        {
            return;
        }

        var map = m.Map;
        if (Seen(map, m.Location))
        {
            return;   // someone can see it: it walks, it never pops
        }

        var p = s.Walked[Utility.Random(s.Walked.Count)];
        if (p == m.Location || !Utility.InRange(p, m.Home, RangeOf(m, s)) || Seen(map, p) ||
            !map.CanSpawnMobile(p.X, p.Y, p.Z, p.Z, false, false, out var z) || z != p.Z)
        {
            return;
        }

        m.MoveToWorld(p, map);
        s.To = Point3D.Zero;
        s.Blocked = 0;
    }

    internal static void Enroll(BaseCreature m, int extra) => _strolls.GetOrCreateValue(m).Extra = extra;

    internal static void SetForTests(bool enabled, int indoorMax, int outdoorMax) =>
        (Enabled, IndoorMax, OutdoorMax) = (enabled, indoorMax, outdoorMax);

    internal static void SetRegionForTests(string region) => OnlyRegion = region ?? "";

    internal static void PlaceForTests(BaseCreature m) => Place(m, _strolls.GetOrCreateValue(m));

    internal static void WalkedForTests(BaseCreature m, Point3D p) => (_strolls.GetOrCreateValue(m).Walked ??= []).Add(p);

    // Which NPCs the wider range is for: every spawner-placed townsperson, or only those at home in one named region.
    internal static bool InScope(Map map, Point3D home) =>
        OnlyRegion.Length == 0 || Region.Find(home, map).IsPartOf(OnlyRegion);

    // A roof or an upper floor over the tile, above head height.
    public static bool Indoors(Map map, Point3D p)
    {
        foreach (var t in map.Tiles.GetStaticTiles(p.X, p.Y))
        {
            if (t.Z >= p.Z + 16 && (TileData.ItemTable[t.ID & TileData.MaxItemValue].Flags & (TileFlag.Roof | TileFlag.Surface)) != 0)
            {
                return true;
            }
        }

        return false;
    }

    // The higher or the one below it, fixed per person: indoors 1-2, outdoors 3-4 at the default settings.
    public static int Extra(bool indoors, uint serial)
    {
        var max = indoors ? IndoorMax : OutdoorMax;
        return max <= 0 ? 0 : Math.Max(1, max - (int)(serial % 2));
    }

    private static void Sweep()
    {
        int seen = 0, inside = 0;
        foreach (var m in World.Mobiles.Values)
        {
            if (!TownsfolkTalk.IsTownspersonType(m) || m is not BaseCreature { Spawner: BaseSpawner } bc || bc.Map == null ||
                bc.Map == Map.Internal || bc.Home == Point3D.Zero || !InScope(bc.Map, bc.Home))
            {
                continue;
            }

            seen++;
            var indoors = Indoors(bc.Map, bc.Home);
            if (indoors)
            {
                inside++;
            }

            Enroll(bc, Extra(indoors, bc.Serial.Value));
        }

        if (seen != _enrolled)
        {
            _enrolled = seen;
            logger.Information("Leash: {Seen} townsfolk in {Where} ({Inside} indoors, up to +{In}; the rest up to +{Out}); nothing saved",
                seen, OnlyRegion.Length == 0 ? "every town" : OnlyRegion, inside, IndoorMax, OutdoorMax);
        }
    }
}
