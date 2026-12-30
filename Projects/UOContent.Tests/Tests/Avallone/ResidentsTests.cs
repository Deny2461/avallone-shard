using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Server;
using Server.Avallone.Townsfolk;
using Server.Engines.Spawners;
using Server.Items;
using Server.Mobiles;
using Xunit;

namespace UOContent.Tests;

// Phase 6 step 1, stage 1 (Townsfolk/Residents.cs). What must never happen: a resident left with the stock actor's gold
// or open to harm; a resident the checks left out placed anyway; a second roll for one approach; a passing line sooner
// than the quiet or the town gap allows; a line said twice before the others; a line that does not fit the moment.
[Collection("Sequential UOContent Tests")]
public class ResidentsTests : IDisposable
{
    private static readonly Point3D Spot = new(5810, 210, 0);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "residents-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IEntity> _made = [];
    private readonly List<IDisposable> _undo = [];
    private readonly Queue<int> _rolls = new();
    private DateTime _now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
    private readonly Func<DateTime> _clock = Residents.Clock;
    private readonly Func<int, int> _roll = Residents.Roll;
    private readonly Func<Mobile, bool> _listening = Residents.Listening;
    private HashSet<string> _fits = ["any"];

    public ResidentsTests()
    {
        Directory.CreateDirectory(_dir);
        Residents.ResetForTests();
        Residents.Clock = () => _now;
        Residents.Roll = n => _rolls.Count > 0 ? _rolls.Dequeue() % n : 0;
        Residents.Listening = _ => true;
        Residents.FitsOverride = _ => _fits;
    }

    public void Dispose()
    {
        _undo.ForEach(u => u.Dispose());
        Residents.Clock = _clock;
        Residents.Roll = _roll;
        Residents.Listening = _listening;
        Residents.FitsOverride = null;
        Residents.ResetForTests();
        Residents.Load(Path.Combine(_dir, "none.json"));
        foreach (var e in _made)
        {
            if (!e.Deleted)
            {
                e.Delete();
            }
        }

        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // a leftover temp folder is harmless
        }
    }

    private static Residents.Resident Sample(string key = "test-resident-ann") => new()
    {
        Key = key, Title = "the fisher", Outfit = ["Shirt", "LongPants", "Boots"], Note = "You fish. You keep no shop.",
        Lines =
        [
            new() { When = "any", Text = "Line one." }, new() { When = "any", Text = "Line two." },
            new() { When = "any", Text = "Line three." }, new() { When = "rain", Text = "Wet today." }
        ]
    };

    private static string Shipped(string name)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "Distribution", "Data", "Avallone", name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("Distribution/Data/Avallone/" + name);
    }

    private Actor Resident(Residents.Resident r, Point3D at)
    {
        _undo.Add(Residents.AddForTests(r));
        var sp = new Spawner(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, "Actor") { Name = $"Avallone: {r.Key}" };
        sp.MoveToWorld(at, Map.Felucca);
        _made.Add(sp);
        var a = new Actor();
        a.MoveToWorld(at, Map.Felucca);
        a.Spawner = sp;
        _made.Add(a);
        return a;
    }

    private PlayerMobile Player(string name, Point3D at)
    {
        var pm = new PlayerMobile { Name = name };
        pm.DefaultMobileInit();
        pm.MoveToWorld(at, Map.Felucca);
        _made.Add(pm);
        return pm;
    }

    private static int GoldIn(Mobile m)
    {
        var n = 0;
        foreach (var g in m.Backpack.FindItemsByType<Gold>())
        {
            n += g.Amount;
        }

        return n;
    }

    [Fact]
    public void TheShippedFileHoldsSixteenUsableResidentsEachWithAnActorSpawner()
    {
        Residents.Load(Shipped("residents.json"));
        Assert.Equal(16, Residents.Count);
        var spawners = JsonDocument.Parse(File.ReadAllText(Shipped("spawners.json"))).RootElement.EnumerateArray().ToList();
        var lines = 0;
        foreach (var r in JsonDocument.Parse(File.ReadAllText(Shipped("residents.json"))).RootElement.EnumerateArray())
        {
            var key = r.GetProperty("key").GetString();
            Assert.True(Residents.IsResidentKey(key), key);
            var e = Assert.Single(spawners, s => s.GetProperty("key").GetString() == key);
            Assert.Equal("Actor", e.GetProperty("type").GetString());
            Assert.Equal("Trammel", e.GetProperty("map").GetString());
            Assert.False(string.IsNullOrEmpty(e.GetProperty("name").GetString()));
            lines += r.GetProperty("lines").GetArrayLength();
        }

        Assert.Equal(98, lines); // the lines the owner approved, 2026-12-26
    }

    [Fact]
    public void AnythingNotPlainIsRefusedWhole()
    {
        Assert.Null(Residents.Problem(Sample()));
        var bad = new List<Action<Residents.Resident>>
        {
            r => r.Key = "Has Caps", r => r.Title = "fisher", r => r.Title = "the <b>", r => r.Note = "",
            r => r.Note = "Line\nbreak", r => r.Outfit = [], r => r.Outfit = ["Longsword"], r => r.Outfit = ["NoSuchThing"],
            r => r.Lines = [], r => r.Lines[0].When = "noon", r => r.Lines[1].Text = new string('a', 81),
            r => r.Lines[2].Text = "{player} hello"
        };
        foreach (var change in bad)
        {
            var r = Sample();
            change(r);
            Assert.NotNull(Residents.Problem(r));
        }
    }

    [Fact]
    public void AResidentTheChecksLeftOutIsNeverPlacedEvenWithTheSwitchOn()
    {
        var path = Path.Combine(_dir, "residents.json");
        var good = Sample("test-resident-good");
        var bad = Sample("test-resident-bad");
        bad.Title = "no article";
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { good, bad }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        Residents.Load(path);

        using (Residents.SettingsForTests(true, false, false))
        {
            Assert.False(Residents.HoldBack("test-resident-good"));
            Assert.True(Residents.HoldBack("test-resident-bad"));
            Assert.False(Residents.HoldBack("some-other-spawner"));
        }

        using (Residents.SettingsForTests(false, false, false))
        {
            Assert.True(Residents.HoldBack("test-resident-good"));
            Assert.False(Residents.HoldBack("some-other-spawner"));
        }
    }

    // Codex Residents 2 F01: a missing, unreadable, empty file, or one without this resident, never turns into placing.
    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("empty")]
    [InlineData("omitted")]
    public void WithoutASoundEntryAResidentIsNeverPlacedWhateverTheFile(string how)
    {
        var path = Path.Combine(_dir, "residents.json");
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        switch (how)
        {
            case "malformed": File.WriteAllText(path, "[{\"key\": "); break;
            case "empty": File.WriteAllText(path, "[]"); break;
            case "omitted": File.WriteAllText(path, JsonSerializer.Serialize(new[] { Sample("test-resident-other") }, opts)); break;
        }

        Residents.Load(path);
        foreach (var placed in new[] { true, false })
        {
            using (Residents.SettingsForTests(placed, false, false))
            {
                Assert.True(Residents.HoldBack("test-resident-ann"));
                Assert.False(Residents.HoldBack("some-other-spawner"));
            }
        }
    }

    // Codex Residents 2 F02: every spawn from a resident's spawner is made safe, whether or not its entry is sound, and
    // before anything that can fail.
    [Fact]
    public void ASpawnWithNoSoundEntryIsRemovedAndAFailedDressingStaysProtected()
    {
        var sp = new Spawner(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, "Actor") { Name = "Avallone: test-resident-gone" };
        sp.MoveToWorld(Spot, Map.Felucca);
        _made.Add(sp);
        var a = new Actor();
        a.MoveToWorld(Spot, Map.Felucca);
        _made.Add(a);
        Assert.True(GoldIn(a) > 0);
        Residents.OnSpawned(sp, a);
        Assert.True(a.Deleted);                       // no entry: not left in the world

        var broken = Sample("test-resident-gone");
        broken.Outfit = null;                         // dressing throws
        _undo.Add(Residents.AddForTests(broken));
        var b = new Actor();
        b.MoveToWorld(Spot, Map.Felucca);
        _made.Add(b);
        Residents.OnSpawned(sp, b);
        Assert.False(b.Deleted);
        Assert.True(b.Blessed);
        Assert.Equal(0, GoldIn(b));

        var other = new Spawner(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, "Actor") { Name = "Avallone: britain-actor" };
        other.MoveToWorld(Spot, Map.Felucca);
        _made.Add(other);
        var c = new Actor();
        c.MoveToWorld(Spot, Map.Felucca);
        _made.Add(c);
        Residents.OnSpawned(other, c);                // not a resident's spawner: left exactly as made
        Assert.False(c.Deleted);
        Assert.False(c.Blessed);
        Assert.True(GoldIn(c) > 0);
    }

    [Fact]
    public void DressingTakesTheStockGoldAndClothesAndMakesTheResidentUnharmable()
    {
        var a = new Actor();
        a.MoveToWorld(Spot, Map.Felucca);
        _made.Add(a);
        Assert.True(GoldIn(a) > 0);

        Residents.Dress(a, Sample());

        Assert.Equal(0, GoldIn(a));
        Assert.Equal("the fisher", a.Title);
        Assert.True(a.Blessed);
        var worn = a.Items.Select(i => i.GetType().Name).ToHashSet();
        Assert.Contains("Shirt", worn);
        Assert.Contains("LongPants", worn);
        Assert.Contains("Boots", worn);
        Assert.DoesNotContain("FancyDress", worn);
        Assert.DoesNotContain("FancyShirt", worn);
    }

    [Fact]
    public void OneApproachIsOneChanceAndAFailedRollWaitsBeforeTheNext()
    {
        var a = Resident(Sample(), Spot);
        var p = Player("Visitor", new Point3D(Spot.X + 2, Spot.Y, Spot.Z));

        _rolls.Enqueue(1);                                   // the roll fails
        Assert.Null(Residents.Approach(a, p, _now));
        Assert.Null(Residents.Approach(a, p, _now));         // still near: no second roll
        Residents.LeftForTests(a, p);
        Assert.Null(Residents.Approach(a, p, _now.AddMinutes(1))); // back within the wait: no roll
        Assert.Empty(_rolls);

        Residents.LeftForTests(a, p);
        _now = _now.AddMinutes(6);
        Assert.NotNull(Residents.Approach(a, p, _now));      // a new approach after the wait, and the roll comes up
    }

    [Fact]
    public void AfterALineThatPlayerHearsNothingFromThemForHalfAnHourAndTheTownWaits()
    {
        var a = Resident(Sample(), Spot);
        var b = Resident(Sample("test-resident-bo"), new Point3D(Spot.X + 4, Spot.Y, Spot.Z));
        var p = Player("Visitor", new Point3D(Spot.X + 1, Spot.Y, Spot.Z));
        var q = Player("Other", new Point3D(Spot.X + 3, Spot.Y, Spot.Z));

        Assert.NotNull(Residents.Approach(a, p, _now));
        Residents.LeftForTests(a, p);
        Assert.Null(Residents.Approach(a, p, _now.AddMinutes(29)));
        Assert.Null(Residents.Approach(b, q, _now.AddMinutes(2)));   // same town, inside the three-minute gap

        Residents.LeftForTests(a, p);
        Assert.NotNull(Residents.Approach(a, p, _now.AddMinutes(31)));
    }

    [Fact]
    public void LinesAreNotRepeatedBeforeTheRestAndOnlyWhatFitsIsSaid()
    {
        var r = Sample();
        var a = Resident(r, Spot);
        var said = new HashSet<string>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(said.Add(Residents.Pick(a, r)));
        }

        Assert.DoesNotContain("Wet today.", said);
        Assert.Null(Residents.Pick(a, r));                  // the "any" lines are used up and it is not raining: silence

        _fits = ["any", "rain"];
        Assert.Equal("Wet today.", Residents.Pick(a, r));
        var next = Residents.Pick(a, r);                    // all four said: a new round, never the one just said
        Assert.NotNull(next);
        Assert.NotEqual("Wet today.", next);
    }
}
