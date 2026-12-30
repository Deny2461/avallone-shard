using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Server.Engines.Spawners;
using Server.Logging;

namespace Server.Avallone;

// Extra permanent townsfolk for this shard, as data (same idea as Companions/CompanionPlacement: Claude places,
// the owner adjusts in game). Data/Avallone/spawners.json lists them; at startup each one that does not exist yet gets
// an ordinary Spawner (so the NPC comes back if it is ever lost). An existing one is left exactly where it is -
// moving the spawner in game with [move sticks across restarts. Found again by its name, "Avallone: <key>".
// An entry with "items" instead of "type" scatters single pick-up items over the wilderness the way the stock
// reagent spawners do (arrows and bolts, the owner 2026-10-04): it sits on the exact tile given and fills homeRange.
// For those, the amounts in the file are the amounts in the world: an existing one whose amounts differ is
// brought into line at startup (its place and range are still left alone).
public static class AvalloneSpawns
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(AvalloneSpawns));

    private const string FilePath = "Data/Avallone/spawners.json";

    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public sealed class Entry
    {
        public string Key { get; set; }
        public string Type { get; set; }
        public string Map { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Z { get; set; }
        public int WalkingRange { get; set; } = 2;
        public Dictionary<string, int> Items { get; set; } // item type -> most of it on the ground at once
        public int HomeRange { get; set; }
        public int MinMinutes { get; set; } = 5;
        public int MaxMinutes { get; set; } = 10;
        public string Note { get; set; }

        // A post (dungeon healers, 2026-12): facts about the one townsperson this spawner makes. All optional.
        // Name / Female: the person is always this one (the owner, chat, 2026-12-13: the first-level healer of Deceit is
        // always Svetlana). Place / Level / Where: where the post is, in words that code owns - the game has no
        // levels in a dungeon, so the level is said here and nowhere else. HomeTown: the town the person belongs to
        // for family and news. Story: the person's own past, in a few plain sentences.
        public string Name { get; set; }
        public bool? Female { get; set; }
        public string Place { get; set; }
        public int Level { get; set; }
        public string Where { get; set; }
        public string HomeTown { get; set; }
        public string Story { get; set; }

        // Who shares the place with the person - the creatures of that level, in a few plain words written by us
        // (the owner, chat, 2026-12-14: the healers should give an idea of what lives in their dungeon).
        public string Company { get; set; }

        // Piece 2: the town the post is supplied from - where its news comes from, late, with the supplies.
        public string SupplyTown { get; set; }
    }

    private static readonly Dictionary<string, Entry> _posts = new(StringComparer.Ordinal); // by spawner name

    private static readonly System.Text.RegularExpressions.Regex _plainName = new(
        @"^[A-Za-z][A-Za-z '\-]{0,39}\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled
    );

    // The data-file entry behind a townsperson, or null: found through the spawner that made it.
    public static Entry PostOf(Mobile m) =>
        m is Server.Mobiles.BaseCreature { Spawner: Spawner { Deleted: false, Name: not null } s } &&
        _posts.TryGetValue(s.Name, out var e)
            ? e
            : null;

    private static readonly System.Text.RegularExpressions.Regex _plainWhere = new(
        @"^[A-Za-z][A-Za-z' ]{0,79}\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled
    );

    private static readonly System.Text.RegularExpressions.Regex _plainStory = new(
        @"^[A-Za-z][A-Za-z0-9' ,.;\-]{0,399}\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled
    );

    private static readonly System.Text.RegularExpressions.Regex _plainCompany = new(
        @"^[A-Za-z][A-Za-z' ,\-]{0,159}\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled
    );

    public static bool PostsEnabled { get; private set; }

    // Piece 2: are the people at posts listed, in a list of their own, in the document the town list sends?
    public static bool PostsRoster { get; private set; }

    public static void Configure()
    {
        PostsEnabled = ServerConfiguration.GetOrUpdateSetting("avallone.ai.posts", false);
        PostsRoster = ServerConfiguration.GetOrUpdateSetting("avallone.ai.posts.roster", false);
    }

    // What the list of posts says about one post. Null unless EVERY fact is there and plain: an entry of the data file
    // is not a post just because it is in the file (ordinary townsfolk are made from it too - Codex Dungeon Healers 3,
    // note 4). The brain refuses a document whole, so a post that cannot be carried is left off, never sent half.
    // Fixed: the owner has fixed this person's past (the entry has a story), so nothing may be generated beside it.
    public sealed record PostListing(string Place, int Level, string Home, string Supply, bool Fixed);

    public static PostListing PostListingOf(Entry e) =>
        e != null && e.Level is >= 1 and <= 99 &&
        !string.IsNullOrEmpty(e.Place) && _plainName.IsMatch(e.Place) &&
        !string.IsNullOrEmpty(e.Where) && _plainWhere.IsMatch(e.Where) &&
        !string.IsNullOrEmpty(e.HomeTown) && _plainName.IsMatch(e.HomeTown) &&
        !string.IsNullOrEmpty(e.SupplyTown) && _plainName.IsMatch(e.SupplyTown)
            ? new PostListing(e.Place, e.Level, e.HomeTown, e.SupplyTown, !string.IsNullOrEmpty(e.Story))
            : null;

    internal static IDisposable PostForTests(string spawnerName, Entry e)
    {
        _posts[spawnerName] = e;
        return new Restore(() => _posts.Remove(spawnerName));
    }

    internal static IDisposable PostsRosterForTests(bool on)
    {
        var was = PostsRoster;
        PostsRoster = on;
        return new Restore(() => PostsRoster = was);
    }

    // What a townsperson at a post tells the brain about its post, or null: no post, the switch off, or a "where" that
    // is not plain words. A home town or story that is not plain is left out rather than sent (the brain checks again).
    public static Server.Avallone.AI.PostAsk PostAskFor(Mobile m) => PostsEnabled ? PostAskOf(PostOf(m)) : null;

    internal static Server.Avallone.AI.PostAsk PostAskOf(Entry e)
    {
        if (e == null || string.IsNullOrEmpty(e.Where) || !_plainWhere.IsMatch(e.Where))
        {
            return null;
        }

        return new Server.Avallone.AI.PostAsk(
            e.Where,
            !string.IsNullOrEmpty(e.HomeTown) && _plainName.IsMatch(e.HomeTown) ? e.HomeTown : null,
            !string.IsNullOrEmpty(e.Story) && _plainStory.IsMatch(e.Story) ? e.Story : null,
            !string.IsNullOrEmpty(e.Company) && _plainCompany.IsMatch(e.Company) ? e.Company : null
        );
    }

    internal static IDisposable PostsEnabledForTests(bool on)
    {
        var was = PostsEnabled;
        PostsEnabled = on;
        return new Restore(() => PostsEnabled = was);
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    // Called by the seat engine just before it records a NEW seat's looks: a post with a fixed name (and sex) makes
    // its first occupant that person, so the seat - and every later occupant of it - is that person too.
    public static void FixIdentity(BaseSpawner spawner, Mobile m)
    {
        if (spawner?.Name == null || m == null || m.Deleted || !_posts.TryGetValue(spawner.Name, out var e) ||
            string.IsNullOrEmpty(e.Name) || !_plainName.IsMatch(e.Name))
        {
            return;
        }

        var now = Server.Avallone.Townsfolk.Seats.Capture(m);
        var female = e.Female ?? now.Female;
        Server.Avallone.Townsfolk.Seats.ApplyLooks(
            m,
            now with { Name = e.Name, Female = female, Body = female ? 401 : 400, Beard = female ? 0 : now.Beard }
        );
    }

    // After the world has loaded.
    public static void Initialize()
    {
        var path = Path.Combine(Core.BaseDirectory, FilePath);
        if (!File.Exists(path))
        {
            return;
        }

        List<Entry> entries;
        try
        {
            entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), _json) ?? [];
        }
        catch (Exception ex)
        {
            logger.Error(ex, "Avallone spawners: could not read {Path}", path);
            return;
        }

        var existing = new Dictionary<string, Spawner>();
        foreach (var item in World.Items.Values)
        {
            if (item is Spawner s && item.Name?.StartsWith("Avallone: ", StringComparison.Ordinal) == true)
            {
                existing[item.Name] = s;
            }
        }

        var adjusted = 0;

        foreach (var e in entries)
        {
            var name = $"Avallone: {e.Key}";
            if (string.IsNullOrWhiteSpace(e.Key))
            {
                continue;
            }

            if (e.Items == null || e.Items.Count == 0)
            {
                _posts[name] = e;
            }

            // Phase 6 step 1: a resident's spawner is made only while avallone.residents.placed is on. One already made
            // is left alone either way (the way back is a GM removing it; it is a stock spawner of a stock Actor).
            if (!existing.ContainsKey(name) && Server.Avallone.Townsfolk.Residents.HoldBack(e.Key))
            {
                continue;
            }

            if (existing.TryGetValue(name, out var have))
            {
                if (e.Items?.Count > 0 && AdjustScatter(have, e))
                {
                    adjusted++;
                }

                continue;
            }

            if (e.Items?.Count > 0)
            {
                PlaceScatter(e, name);
                continue;
            }

            var map = Server.Map.Parse(e.Map);
            if (map == null || map == Server.Map.Internal || AssemblyHandler.FindTypeByName(e.Type) == null)
            {
                logger.Warning("Avallone spawners: {Key} skipped - unknown map {Map} or type {Type}", e.Key, e.Map, e.Type);
                continue;
            }

            var spot = FindSpot(map, new Point3D(e.X, e.Y, e.Z));
            var spawner = new Spawner(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, e.Type)
            {
                Name = name,
                WalkingRange = e.WalkingRange
            };
            spawner.MoveToWorld(spot, map);
            spawner.HomeRange = 0;

            // No Respawn() here (it was here until 2026-12): Initialize runs before the seat engine is up
            // (Seats.AfterLoad, on ServerStarted), and a townsperson made now is passed over by Seats.OnSpawned and never
            // gets a seat (dev try of the first dungeon healer, 2026-12-12). The spawner's own start timer (InitSpawn,
            // one second) makes the first occupant once timers run, which is after ServerStarted - one fill, made once
            // (Codex Dungeon Healers 2, note 1: a forced Respawn beside that timer could make and replace it).
            logger.Information(
                "Avallone spawners: placed {Key} ({Type}) at {Spot} {Map}{Moved}",
                e.Key,
                e.Type,
                spot,
                map,
                spot == new Point3D(e.X, e.Y, e.Z) ? "" : " (nearest free tile to the one asked for)"
            );
        }

        if (adjusted > 0)
        {
            logger.Information("Avallone spawners: {Count} scatter spawner(s) brought into line with the file's amounts", adjusted);
        }
    }

    // True if the spawner's amounts had to be changed to match the file. Item types are not added or removed here.
    private static bool AdjustScatter(Spawner spawner, Entry e)
    {
        var total = 0;
        var changed = false;
        foreach (var (type, max) in e.Items)
        {
            if (max < 1)
            {
                return false;
            }

            total += max;
            foreach (var entry in spawner.Entries)
            {
                if (string.Equals(entry.SpawnedName, type, StringComparison.OrdinalIgnoreCase) && entry.SpawnedMaxCount != max)
                {
                    entry.SpawnedMaxCount = max;
                    changed = true;
                }
            }
        }

        if (spawner.Count != total)
        {
            spawner.Count = total;
            changed = true;
        }

        if (changed)
        {
            spawner.Respawn();
        }

        return changed;
    }

    private static void PlaceScatter(Entry e, string name)
    {
        var map = Server.Map.Parse(e.Map);
        if (map == null || map == Server.Map.Internal)
        {
            logger.Warning("Avallone spawners: {Key} skipped - unknown map {Map}", e.Key, e.Map);
            return;
        }

        var total = 0;
        foreach (var (type, max) in e.Items)
        {
            if (max < 1 || AssemblyHandler.FindTypeByName(type) == null)
            {
                logger.Warning("Avallone spawners: {Key} skipped - unknown type {Type} or bad count", e.Key, type);
                return;
            }

            total += max;
        }

        var spawner = new Spawner(total, TimeSpan.FromMinutes(e.MinMinutes), TimeSpan.FromMinutes(e.MaxMinutes))
        {
            Name = name
        };
        foreach (var (type, max) in e.Items)
        {
            spawner.AddEntry(type, 100, max, false);
        }

        spawner.MoveToWorld(new Point3D(e.X, e.Y, e.Z), map);
        spawner.HomeRange = e.HomeRange;
        spawner.Respawn();
        logger.Information(
            "Avallone spawners: placed {Key} ({Total} items, range {Range}) at {Spot} {Map}",
            e.Key,
            total,
            e.HomeRange,
            spawner.Location,
            map
        );
    }

    // The tile asked for if a mobile can stand there, otherwise the nearest one within three tiles that it can.
    private static Point3D FindSpot(Map map, Point3D want)
    {
        for (var range = 0; range <= 3; range++)
        {
            for (var dx = -range; dx <= range; dx++)
            {
                for (var dy = -range; dy <= range; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != range)
                    {
                        continue;
                    }

                    var p = new Point3D(want.X + dx, want.Y + dy, want.Z);
                    if (map.CanSpawnMobile(p))
                    {
                        return p;
                    }
                }
            }
        }

        return want;
    }
}
