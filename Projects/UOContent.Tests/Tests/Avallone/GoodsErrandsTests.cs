using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Server;
using Server.Avallone;
using Server.Avallone.AI;
using Server.Avallone.Errands;
using Server.Avallone.Townsfolk;
using Server.Engines.Spawners;
using Server.Items;
using Server.Mobiles;
using Server.Regions;
using Xunit;

namespace UOContent.Tests;

// Errands build 2, the goods-wanted errand (design: Projects/Avallone-Goods-Errand-Design.md 3.5 and 7; Codex "Goods 2").
// What must never happen: a deed taken and not paid for, anything paid twice, a wrong or short deed accepted.
[Collection("Sequential UOContent Tests")]
public class GoodsErrandsTests : IDisposable
{
    private static readonly Point3D HomeSpot = new(5910, 110, 0);
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private const string Line = "A plain sentence with nothing in it.";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "goods-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<IEntity> _made = [];
    private readonly TownRegion _home;
    private readonly FakeBrain _brain = new();
    private readonly List<string> _recorded = [];
    private readonly Func<Mobile, bool> _online = TownsfolkTalk.Online;
    private readonly bool _deedSwitch = AvalloneRules.DeedBottlesAndScrolls;
    private readonly Tailor _npc;
    private readonly PlayerMobile _p;
    private readonly Guid _npcId, _char;
    private readonly DateTime _now = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private readonly Queue<int> _dice = new();
    private readonly List<string> _told = [];
    private string _role = "blacksmith";
    private int _revision = 10;
    private bool _recordFails;
    private Func<Container, Mobile, Item, bool> _drop = (pack, m, item) => pack.TryDropItem(m, item, false);

    public GoodsErrandsTests()
    {
        Directory.CreateDirectory(_dir);
        _home = new TownRegion("Hometown", Map.Felucca, 50, new Rectangle3D(5900, 100, -128, 40, 40, 256));
        _home.Register();
        Seats.ResetForTests(true, Path.Combine(_dir, "seat-register.json"));
        var reg = new SeatRegister { MigrationComplete = true };
        reg.Commit(Seats.RegisterPath);
        Seats.LoadForTests([], new SeatReconciler.SaveStamp(true, reg.RegisterId, reg.Counter));

        var sp = new Spawner(3, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), 0, default, "Tailor");
        sp.MoveToWorld(HomeSpot, Map.Felucca);
        _made.Add(sp);
        _npc = new Tailor { Name = "Tomas" };
        _npc.MoveToWorld(HomeSpot, Map.Felucca);
        _npc.Home = HomeSpot;
        _npc.HomeMap = Map.Felucca;
        _npc.Spawner = sp;
        _made.Add(_npc);
        Seats.OnSpawned(sp, _npc);

        _p = new PlayerMobile { Name = "Gabby" };
        _p.DefaultMobileInit();
        if (_p.Backpack == null)
        {
            _p.AddItem(new Backpack());
        }

        _p.MoveToWorld(new Point3D(5911, 110, 0), Map.Felucca);
        _made.Add(_p);
        _npcId = AiIdentity.GetOrCreate(_npc);
        _char = AiIdentity.GetOrCreate(_p);

        Assert.Null(GoodsCatalog.Load(File.ReadAllText(ShippedFile())));
        TownsfolkTalk.Online = _ => true;
        Errands.ResetForTests();
        Errands.Brain = _brain;
        Errands.Recorder = (_, _, kind, facts) =>
        {
            if (_recordFails)
            {
                return false;
            }

            _recorded.Add(kind + " " + JsonSerializer.Serialize(facts, Snake));
            return true;
        };
        Errands.LedgerReady = () => true;
        Errands.Stamp = () => "stamp-1";
        Errands.Now = () => _now;
        Errands.Dice = n => _dice.Count > 0 ? Math.Min(_dice.Dequeue(), n - 1) : n - 1; // out of script: every roll loses
        Errands.OwnTime = _ => 100_000;
        Errands.Revision = _ => _revision;
        Errands.SeatsRevision = () => Seats.Revision;
        Errands.AwardKarma = (_, _, _) => { };
        Errands.DropInPack = (pack, m, item) => _drop(pack, m, item);
        Errands.Tell = (_, text) => _told.Add(text);
        Errands.Session = _ => this;
        Errands.Role = _ => _role;
        Errands.SkillTotal = _ => 0;
        Errands.SetGoodsForTests(true, true);
        Errands.ProbeForTests().GetAwaiter().GetResult(); // the brain lease, with "goods" vouched for
        Assert.True(Errands.CanComplete && Errands.GoodsUsable);
    }

    public void Dispose()
    {
        foreach (var e in _made)
        {
            if (!e.Deleted)
            {
                e.Delete();
            }
        }

        Errands.ResetForTests(false, false);
        Errands.Recorder = AiLedger.TryRecord;
        Errands.LedgerReady = () => AiLedger.HasRoom && AiLedger.ErrandsIngest;
        Errands.Stamp = TownRoster.StampForRequest;
        Errands.Now = () => Core.Now;
        Errands.Dice = Utility.Random;
        Errands.OwnTime = pm => (long)pm.GameTime.TotalSeconds;
        Errands.Revision = Exchange.RevisionOf;
        Errands.SeatsRevision = () => Seats.Revision;
        Errands.AwardKarma = Server.Misc.Titles.AwardKarma;
        Errands.DropInPack = (pack, m, item) => pack.TryDropItem(m, item, false);
        Errands.Tell = (pm, text) => pm.SendMessage(text);
        Errands.Session = pm => pm.NetState;
        AvalloneRules.DeedBottlesAndScrolls = _deedSwitch;
        GoodsCatalog.SetFaultForTests("the goods file has not been loaded");
        TownsfolkTalk.Online = _online;
        Seats.ResetForTests(false, null);
        _home.Unregister();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch
        {
            // a leftover temp folder is harmless
        }
    }

    private static string ShippedFile()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var path = Path.Combine(d.FullName, "Distribution", "Data", "Avallone", "goods.json");
            if (File.Exists(path))
            {
                return path;
            }
        }

        throw new FileNotFoundException("Distribution/Data/Avallone/goods.json");
    }

    private sealed class FakeBrain : IErrandBrain
    {
        public bool Down;
        public int Proofs;

        public Task<ErrandReady> ReadyAsync(long probe, int gen, string stamp) =>
            Task.FromResult(Down ? null : new ErrandReady(probe, gen, true, "boot-1", "data-1", true) { Goods = true });

        public Task<(ErrandProof Proof, string DataGen, bool Failed)> ProofAsync(object body)
        {
            Proofs++;
            return Task.FromResult(Down ? ((ErrandProof)null, (string)null, true) : (Build(body), "data-1", false));
        }

        // What the brain's fixed code returns for a goods ask or yes: the request echoed, and the order's sentences.
        public static ErrandProof Build(object body, Guid? asker = null)
        {
            var b = JsonDocument.Parse(JsonSerializer.Serialize(body, Snake)).RootElement;
            string S(string name) => b.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var proof = new
            {
                step = S("step"), kind = "goods", route = "order", sender = asker?.ToString("D") ?? S("sender"), good = S("goods"),
                digest = new string('d', 64), data_gen = "data-1", sender_map = "Felucca", sender_town = "Hometown",
                ask_line = Line, no_line = Line, yes_line = Line, wait_line = Line, wrong_line = Line, thanks_line = Line,
                bonus_line = Line, prize_line = Line, fifth_line = Line, lists_version = 2
            };
            return ErrandProof.Parse(JsonDocument.Parse(JsonSerializer.Serialize(proof)).RootElement, b);
        }
    }

    private ErrandRow Order(int amount = 50, int bracket = 0, int coin = 300, string good = "IronIngot", string rewards = "smith")
    {
        var row = new ErrandRow
        {
            Id = 100 + Errands.RowsForTests.Count, Version = 1, Kind = "goods", Route = "order", Character = _char,
            Sender = _npcId, SenderMap = "Felucca", SenderTown = "Hometown", State = ErrandState.Accepted, DueAt = 21600,
            Band = "none", SenderName = "Tomas the blacksmith", Good = good, GoodSay = "iron ingots", GoodName = "iron ingots",
            Amount = amount, Bracket = bracket, Trade = _role, Rewards = rewards, CoinDue = coin, WaitLine = Line,
            WrongLine = Line, ThanksLine = Line, BonusLine = Line, PrizeLine = Line, FifthLine = Line
        };
        Errands.AddRowForTests(row);
        return row;
    }

    private CommodityDeed Deed(Item goods)
    {
        var deed = new CommodityDeed();
        Assert.True(deed.SetCommodity(goods));
        _p.Backpack.DropItem(deed);
        _made.Add(deed);
        _made.Add(goods);
        return deed;
    }

    private int Gold => _p.Backpack.GetAmount(typeof(Gold));

    private int Has<T>() where T : Item => _p.Backpack.Items.Count(i => i is T);

    private string Today => Server.Avallone.Named.NamedNpcs.Today(Core.Now);

    // ---- the tables ---------------------------------------------------------------------------------------------------

    [Fact]
    public void TheShippedFileLoadsAndEveryRewardInItCanBeMade()
    {
        Assert.True(GoodsCatalog.Ready);
        Assert.Null(GoodsCatalog.TrialMake());
        Assert.Equal("IronIngot", GoodsCatalog.TradeFor("blacksmith guildmistress").Good);
        Assert.Null(GoodsCatalog.TradeFor("baker"));
        Assert.Equal(new[] { 0, 0, 1, 2, 3, 3 }, new[] { 0, 1999, 2000, 4000, 6000, 7000 }.Select(GoodsCatalog.BracketOf));
        // the top order of every good pays "5000-ish" before the roll, and never more than the cap
        foreach (var key in new[] { "IronIngot", "Board", "BoltOfCloth", "Leather", "Bottle", "BlankScroll", "Garlic", "BlackPearl" })
        {
            Assert.InRange(GoodsCatalog.CoinFor(GoodsCatalog.GoodByKey(key), 3, _ => GoodsCatalog.RollPercent), 4800, 5000);
        }
    }

    [Theory]
    [InlineData("\"sturdy_pickaxe\"", "\"Sturdy Pickaxe\"")]        // a reward the code has no recipe for
    [InlineData("\"amounts\": [50, 100, 250, 500] },\n    \"Board\"", "\"amounts\": [50, 100, 250, 50000] },\n    \"Board\"")] // a typing slip
    [InlineData("\"say\": \"iron ingots\"", "\"say\": \"500 gold\"")] // a good's name is spoken: no digit
    [InlineData("\"prizePerMillion\": 10000", "\"prizePerMillion\": 500000")]
    public void ABadFileIsRefusedWholeAndSaysWhy(string find, string put)
    {
        var json = File.ReadAllText(ShippedFile());
        Assert.Contains(find, json);
        var why = GoodsCatalog.Load(json.Replace(find, put));
        Assert.NotNull(why);
        Assert.False(GoodsCatalog.Ready);
        Assert.False(Errands.GoodsUsable);
        // ... and it changed nothing: the tables are still the last good ones
        Assert.NotNull(GoodsCatalog.GoodByKey("IronIngot"));
    }

    [Fact]
    public void BottlesAndBlankScrollsCanBeDeededOnlyWithTheSwitchOn()
    {
        AvalloneRules.DeedBottlesAndScrolls = false;
        var bottles = new Bottle(50);
        _made.Add(bottles);
        var deed = new CommodityDeed();
        _made.Add(deed);
        if (!Core.ML) // the stock rule: only under Mondain's Legacy (the test world may be running a later rule set)
        {
            Assert.False(deed.SetCommodity(bottles));
        }

        AvalloneRules.DeedBottlesAndScrolls = true;
        Assert.True(deed.SetCommodity(bottles));
        Assert.True(GoodsCatalog.IsExactly(deed.Commodity, "Bottle"));
    }

    // ---- the hand-in --------------------------------------------------------------------------------------------------

    [Fact]
    public void TheRightDeedIsTakenAndPaidOnce()
    {
        var row = Order();
        var ingots = new IronIngot(50);
        var deed = Deed(ingots);
        Assert.True(_npc.OnDragDrop(_p, deed)); // through the real drop path: the goods hook comes before the gift hook
        Assert.True(deed.Deleted && ingots.Deleted);
        Assert.Equal(300, Gold);
        Assert.Equal((ErrandState.Done, TakeState.Confirmed, PayState.Paid), (row.State, row.Take, row.Coin));
        var rec = Assert.Single(_recorded);
        Assert.Contains("\"v\":2", rec);
        Assert.Contains("\"kind\":\"goods\"", rec);
        Assert.Contains("\"good\":\"IronIngot\"", rec);
        Assert.DoesNotContain("receiver", rec);
        Assert.Equal(1, Errands.AllowanceForTests(_char, Today));
        Assert.Equal(1, Errands.SupplierCountForTests(_char));
        Assert.Contains(_told, t => t == "The order for Tomas the blacksmith is done. You receive 300 gold.");
        Assert.Contains(_told, t => t == "That is one of five orders toward a supplier's gift.");
        // nothing more can be had from it
        Errands.CollectForTests(_p);
        Assert.Equal(300, Gold);
        Assert.Null(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
    }

    [Fact]
    public void AWrongShortOrEmptyDeedGoesBackUntouched()
    {
        var row = Order();
        var wrong = new Item[]
        {
            new IronIngot(49), new IronIngot(51), new DullCopperIngot(50), new Board(50), new Leather(50)
        };
        foreach (var goods in wrong)
        {
            var deed = Deed(goods);
            Assert.False(_npc.OnDragDrop(_p, deed));
            Assert.False(deed.Deleted || goods.Deleted);
            Assert.Same(goods, deed.Commodity);
        }

        var empty = new CommodityDeed();
        _made.Add(empty);
        Assert.False(Errands.GoodsDrop(_npc, _p, empty));
        Assert.Equal((ErrandState.Accepted, 0, 0), (row.State, Gold, _recorded.Count));
        Assert.Contains(_told, t => t == "Tomas the blacksmith asked for exactly 50 iron ingots. This deed holds 50 dull copper ingot. Nothing was taken.");
        Assert.Equal(0, Errands.AllowanceForTests(_char, Today));
    }

    [Fact]
    public void ACoulouredBoardIsNotAPlainBoard()
    {
        Order(80, 0, 300, "Board", "wood");
        var oak = new OakBoard(80);
        Assert.False(GoodsCatalog.IsExactly(oak, "Board"));
        var plain = new Board(80);
        _made.Add(plain);
        Assert.True(GoodsCatalog.IsExactly(plain, "Board"));
        plain.Resource = CraftResource.OakWood; // the plain class carrying a coloured wood (Codex N3)
        Assert.False(GoodsCatalog.IsExactly(plain, "Board"));
        oak.Delete();
    }

    [Fact]
    public void WhenTheOrderCannotCompleteTheDeedIsRefusedWhole()
    {
        var row = Order();
        var deed = Deed(new IronIngot(50));

        _recordFails = true; // the completion record cannot be written
        Assert.False(Errands.GoodsDrop(_npc, _p, deed));
        _recordFails = false;

        _role = "baker"; // the townsperson has changed trade since the order
        Assert.False(Errands.GoodsDrop(_npc, _p, deed));
        _role = "blacksmith";

        Errands.RaiseFault("test"); // errands are stopped
        Assert.False(Errands.GoodsDrop(_npc, _p, deed));
        Errands.ClearFault();

        Assert.False(deed.Deleted);
        Assert.Equal((ErrandState.Accepted, TakeState.None, 0, 0), (row.State, row.Take, Gold, _recorded.Count));
        Assert.Equal(3, _told.Count(t => t.EndsWith("Nothing was taken. Try again in a little while.")));
        Assert.True(Errands.GoodsDrop(_npc, _p, deed)); // and afterwards it completes as usual
        Assert.Equal(300, Gold);
    }

    [Fact]
    public void AnOrderOutOfTimeHasLapsedAndTheDeedIsNotTaken()
    {
        var row = Order();
        var deed = Deed(new IronIngot(50));
        Errands.AddTimeForTests(_char, 21600);
        Assert.NotEqual(true, Errands.GoodsDrop(_npc, _p, deed));
        Assert.False(deed.Deleted);
        Assert.Equal(ErrandState.Lapsed, row.State);
    }

    [Fact]
    public void AGoodsHandInPaysEvenAsTheFourthOfTheDay()
    {
        for (var i = 0; i < 4; i++)
        {
            Order();
            Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        }

        Assert.Equal(1200, Gold);
        Assert.Equal(4, Errands.AllowanceForTests(_char, Today));
    }

    // ---- Codex "Goods 2" G2-01: the deed is not seen taken -------------------------------------------------------------

    // Staff rule on the GOODS, not on the paper deed (Codex "Goods 3" N8): "kept" where the player still has them,
    // "taken" where they are gone from the world.
    [Fact]
    public void ARefusedDeleteLeavesEverythingHeldAndStaffRuleTheGoodsKept()
    {
        var row = Order();
        _dice.Enqueue(0); // the bonus is won ...
        _dice.Enqueue(0); // ... a sturdy pickaxe
        var ingots = new IronIngot(50);
        var deed = Deed(ingots);
        Errands.Deleter = _ => { }; // the delete is refused: nothing happens
        Assert.False(Errands.GoodsDrop(_npc, _p, deed)); // the deed still exists: it goes back to the player
        Assert.False(deed.Deleted || ingots.Deleted);
        Assert.Equal((ErrandState.Done, TakeState.Unconfirmed, PayState.Held), (row.State, row.Take, row.Coin));
        Assert.Equal(PayState.Held, Assert.Single(row.Items).State);
        Assert.True(Errands.Faulted);
        Assert.Equal(0, Gold);
        Assert.Contains("deed", row.Evidence);
        // an order not seen taken gives no supplier's credit of any kind (Codex "Goods 3" G3-01)
        Assert.Equal((0, false), (Errands.SupplierCountForTests(_char), Errands.ServedForTests(_char, _npcId)));
        Assert.Null(Errands.AfterPlainReply(_npc, _p)); // and no "you have brought me goods before"

        // nothing is collectible, the order cannot be handed in against again, and a save keeps all of it
        Errands.ClearFault();
        Errands.CollectForTests(_p);
        Assert.Equal(0, Gold);
        Assert.Null(Errands.GoodsDrop(_npc, _p, deed));
        Errands.RoundTripForTests();
        row = Assert.Single(Errands.RowsForTests);
        Assert.Equal((TakeState.Unconfirmed, PayState.Held, deed.Serial.Value), (row.Take, row.Coin, row.DeedSerial));

        // the player still has the goods: closed, nothing paid, nothing counted
        Assert.Equal($"Errand {row.Id}: deed settled as kept.", Errands.SettleGoodsForTests(row.Id, "deed", "kept"));
        Assert.Equal((TakeState.Closed, PayState.None, PayState.None), (row.Take, row.Coin, row.Items[0].State));
        Errands.CollectForTests(_p);
        Assert.Equal((0, 0), (Gold, Has<SturdyPickaxe>()));
        Assert.False(row.Unsettled);
        Assert.Equal((0, false), (Errands.SupplierCountForTests(_char), Errands.ServedForTests(_char, _npcId)));
        Assert.Equal((0, 0L), Errands.DeliveredForTests(_char, _npcId, "IronIngot"));
    }

    [Fact]
    public void ADeleteThatThrowsHalfWayPaysNothingUntilStaffRuleTheGoodsTaken()
    {
        var row = Order();
        _dice.Enqueue(0); // the bonus is won ...
        _dice.Enqueue(0); // ... a sturdy pickaxe
        var ingots = new IronIngot(50);
        var deed = Deed(ingots);
        Errands.Deleter = _ =>
        {
            ingots.Delete(); // the goods go, then it throws: the deed is still there
            throw new InvalidOperationException("half way");
        };
        Assert.False(Errands.GoodsDrop(_npc, _p, deed));
        Assert.True(ingots.Deleted && !deed.Deleted);
        Assert.Equal((TakeState.Unconfirmed, PayState.Held, 0), (row.Take, row.Coin, Gold));
        Assert.Contains("InvalidOperationException", row.Evidence);
        Assert.Contains("goods", row.Evidence); // the evidence says what became of the goods themselves
        Assert.Single(_recorded); // the completion record is not rewritten
        Assert.Equal(0, Errands.SupplierCountForTests(_char));

        // the goods are gone, so the order pays - once - and counts as any order seen taken does
        Errands.ClearFault();
        Assert.Equal($"Errand {row.Id}: deed settled as taken.", Errands.SettleGoodsForTests(row.Id, "deed", "taken"));
        Assert.Equal("Nothing to settle there. Use: settle <errand> deed taken|kept. (taken = the goods are gone; kept = the player still has them)",
            Errands.SettleGoodsForTests(row.Id, "deed", "taken")); // a second ruling finds nothing to rule on
        Errands.CollectForTests(_p);
        Assert.Equal(300, Gold);
        Assert.Equal(PayState.Paid, row.Items[0].State);
        Errands.CollectForTests(_p); // once only
        Assert.Equal((300, 1), (Gold, Has<SturdyPickaxe>()));
        Assert.Equal((1, true), (Errands.SupplierCountForTests(_char), Errands.ServedForTests(_char, _npcId)));
        Assert.Equal((1, 50L), Errands.DeliveredForTests(_char, _npcId, "IronIngot"));
    }

    // Codex "Goods 3" G3-01, its own steps: four good orders, then a fifth whose deed is not seen taken.
    [Fact]
    public void AFifthOrderNotSeenTakenEarnsNoGiftUnlessStaffRuleItsGoodsTaken()
    {
        for (var i = 0; i < 4; i++)
        {
            Order();
            Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        }

        var fifth = Order();
        var kept = Deed(new IronIngot(50));
        Errands.Deleter = _ => { };
        Assert.False(Errands.GoodsDrop(_npc, _p, kept));
        Assert.Equal((4, 0), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));
        Assert.DoesNotContain(_told, t => t.Contains("earned a supplier's gift"));

        Errands.ClearFault(); // clearing the fault frees nothing
        Errands.Gift(_p, 1);
        Assert.Equal("No supplier's gift is waiting for you.", _told[^1]);
        Errands.RoundTripForTests();
        Assert.Equal((4, 0), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));

        fifth = Errands.RowsForTests.Single(r => r.Take == TakeState.Unconfirmed);
        Assert.Equal($"Errand {fifth.Id}: deed settled as kept.", Errands.SettleGoodsForTests(fifth.Id, "deed", "kept"));
        Errands.Gift(_p, 1);
        Assert.Equal("No supplier's gift is waiting for you.", _told[^1]);
        Assert.Equal((4, 0), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));
        Assert.Empty(Errands.GiftClaimsForTests(_char));

        // the same failure again, and this time the goods really went: the ruling gives the credit, and with it the gift
        var again = Order();
        var ingots = new IronIngot(50);
        var deed = Deed(ingots);
        Errands.Deleter = _ =>
        {
            ingots.Delete();
            throw new InvalidOperationException("half way");
        };
        Assert.False(Errands.GoodsDrop(_npc, _p, deed));
        Assert.Equal((4, 0), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));
        Errands.ClearFault();
        Assert.Equal($"Errand {again.Id}: deed settled as taken. A supplier's gift was earned; the player chooses it with [Errands gift.",
            Errands.SettleGoodsForTests(again.Id, "deed", "taken"));
        Assert.Equal((0, 1), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));
        Assert.Equal((5, 250L), Errands.DeliveredForTests(_char, _npcId, "IronIngot")); // five orders seen taken, not six

        Errands.Deleter = item => item.Delete();
        Errands.Gift(_p, 1);
        Assert.Equal(PayState.Paid, Assert.Single(Errands.GiftClaimsForTests(_char)).State);
        Errands.Gift(_p, 1);
        Assert.Equal("No supplier's gift is waiting for you.", _told[^1]);
    }

    // Codex "Goods 3" G3-02, its own steps: a gift list with a stacked reward, then the stack size changes.
    [Theory]
    [InlineData(0)] // the save as it is written now
    [InlineData(3)] // a save from before the amount was kept: read back out of the label
    public void AWaitingGiftGivesWhatItPromisedWhateverTheStackSizeIsLater(int savedAs)
    {
        var file = File.ReadAllText(ShippedFile());
        const string smithGifts = "\"gift\": [\"ancient_smithy_hammer\", \"colored_anvil\", \"gargoyles_pickaxe\"]";
        Assert.Contains(smithGifts, file);
        file = file.Replace(smithGifts, "\"gift\": [\"recall_scrolls\"]");
        Assert.Null(GoodsCatalog.Load(file));
        for (var i = 0; i < 5; i++)
        {
            Order();
            Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        }

        var option = Assert.Single(Errands.GiftOptionsForTests(_char));
        Assert.Equal(("recall_scrolls", 10, "10 recall scrolls"), (option.Recipe, option.Amount, option.Label));

        if (savedAs == 0)
        {
            Errands.RoundTripForTests();
        }
        else
        {
            Errands.RoundTripAsVersionForTests(savedAs);
        }

        Assert.Contains("\"stackSize\": 10,", file);
        Assert.Null(GoodsCatalog.Load(file.Replace("\"stackSize\": 10,", "\"stackSize\": 1,")));
        Assert.Equal(1, GoodsCatalog.StackSize);
        option = Assert.Single(Errands.GiftOptionsForTests(_char));
        Assert.Equal(("recall_scrolls", 10, "10 recall scrolls"), (option.Recipe, option.Amount, option.Label));

        Errands.Gift(_p, 1);
        var claim = Assert.Single(Errands.GiftClaimsForTests(_char));
        Assert.Equal(("gift", "recall_scrolls", 10, "10 recall scrolls", PayState.Paid), (claim.Part, claim.Recipe, claim.Amount, claim.Label, claim.State));
        Assert.Equal(10, _p.Backpack.FindItemByType<RecallScroll>().Amount);
        Assert.Contains(_told, t => t == "You choose 10 recall scrolls, a gift from Tomas the blacksmith.");
    }

    [Theory]
    [InlineData("10 recall scrolls", 10)]
    [InlineData("a bag of 25 greater heal potions", 25)]
    [InlineData("a coloured anvil", 1)]
    [InlineData("0 of nothing", 1)]
    [InlineData(null, 1)]
    public void AnOlderSavedGiftChoiceTakesItsAmountFromItsLabel(string label, int amount) =>
        Assert.Equal(amount, Errands.AmountInLabel(label));

    // Codex "Goods 3" N9: a log line that cannot be written is not a doubt about the payment. (The claim is paid and
    // the item is in the pack before the line is written; see PayItem.)

    // ---- items --------------------------------------------------------------------------------------------------------

    [Fact]
    public void ABonusItemWithNoRoomStaysOwedAndIsCollectedOnce()
    {
        var row = Order();
        _dice.Enqueue(0);
        _dice.Enqueue(1); // a sturdy shovel
        _drop = (pack, m, item) => item is Gold && pack.TryDropItem(m, item, false); // room for coin, none for the item
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        var claim = Assert.Single(row.Items);
        Assert.Equal((PayState.Owed, "sturdy_shovel", "a sturdy shovel"), (claim.State, claim.Recipe, claim.Label));
        Assert.Contains(_told, t => t == "You have no room in your pack for a sturdy shovel. Make room, then say [Errands collect.");
        Assert.DoesNotContain(_told, t => t.Contains("gives you"));
        Assert.Equal(0, Has<SturdyShovel>());

        Errands.RoundTripForTests(); // a row with an item owed is kept and saved
        row = Assert.Single(Errands.RowsForTests);
        Assert.Equal("a sturdy shovel", Assert.Single(row.Items).Label);

        _drop = (pack, m, item) => pack.TryDropItem(m, item, false);
        Errands.CollectForTests(_p);
        Errands.CollectForTests(_p);
        Assert.Equal(1, Has<SturdyShovel>());
        Assert.Equal(PayState.Paid, row.Items[0].State);
        Assert.False(row.Unsettled);
    }

    [Fact]
    public void AnItemThatThrowsGoesToReviewAndIsNeverRetriedByItself()
    {
        var row = Order();
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        _drop = (pack, m, item) => item is Gold ? pack.TryDropItem(m, item, false) : throw new InvalidOperationException("boom");
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        var claim = Assert.Single(row.Items);
        Assert.Equal(PayState.Review, claim.State);
        Assert.True(Errands.Faulted);
        Assert.Equal(300, Gold); // the coin was a separate part and was paid

        _drop = (pack, m, item) => pack.TryDropItem(m, item, false);
        Errands.ClearFault();
        Errands.CollectForTests(_p);
        Assert.Equal(0, Has<SturdyPickaxe>()); // under review: not collectible
        Assert.Equal($"Claim {claim.Id}: item settled as owed.", Errands.SettleGoodsForTests(claim.Id, "item", "owed"));
        Errands.CollectForTests(_p);
        Assert.Equal(1, Has<SturdyPickaxe>());
    }

    [Fact]
    public void TheTopPrizeIsSettledInFullWhenItIsWon()
    {
        var smith = Order(500, 3, 5000);
        _dice.Enqueue(1);  // no bonus
        _dice.Enqueue(0);  // the prize
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(500))));
        var hammer = Assert.Single(smith.Items);
        Assert.Equal(("prize", "runic_hammer", (int)CraftResource.Gold, 30, PayState.Paid), (hammer.Part, hammer.Recipe, hammer.Arg1, hammer.Arg2, hammer.State));
        Assert.Equal("a gold runic hammer with 30 uses", hammer.Label);
        var made = _p.Backpack.FindItemByType<RunicHammer>();
        Assert.Equal((CraftResource.Gold, 30), (made.Resource, made.UsesRemaining));

        var wood = Order(800, 3, 4800, "Board", "wood");
        _role = "carpenter";
        wood.Trade = "carpenter";
        _dice.Enqueue(1);
        _dice.Enqueue(0);  // the prize: a power scroll
        _dice.Enqueue(2);  // under 5: a 120
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new Board(800))));
        var scroll = Assert.Single(wood.Items);
        Assert.Equal(("power_scroll", 120, PayState.Paid), (scroll.Recipe, scroll.Arg2, scroll.State));
        var given = _p.Backpack.FindItemByType<PowerScroll>();
        Assert.Equal(((SkillName)scroll.Arg1, 120.0), (given.Skill, given.Value));

        // the two smaller brackets never roll it
        _role = "blacksmith";
        var small = Order(100, 1, 750);
        _dice.Enqueue(1);
        _dice.Enqueue(0);
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(100))));
        Assert.Null(small.Items);
    }

    [Fact]
    public void PotionsComeAsOneBagAndScrollsAsAStack()
    {
        var potions = GoodsCatalog.NewClaim("bonus", "greater_heal_potions", () => 0);
        Assert.Equal("a bag of 10 greater heal potions", potions.Label);
        var bag = Assert.IsType<Bag>(GoodsCatalog.Make(potions));
        Assert.Equal(10, bag.Items.Count(i => i is GreaterHealPotion));
        bag.Delete();
        var scrolls = GoodsCatalog.NewClaim("bonus", "gate_scrolls", () => 0);
        var stack = Assert.IsType<GateTravelScroll>(GoodsCatalog.Make(scrolls));
        Assert.Equal(("10 gate travel scrolls", 10), (scrolls.Label, stack.Amount));
        stack.Delete();
    }

    // ---- gifts worth five orders (the owner, chat, 2026-11-30) -----------

    private Item MakeReward(string recipe, string label)
    {
        var claim = GoodsCatalog.NewClaim("gift", recipe, () => 0);
        Assert.Equal(label, claim.Label);
        var item = GoodsCatalog.Make(claim);
        _made.Add(item);
        return item;
    }

    [Fact]
    public void EveryNewGiftIsWhatItsLabelSays()
    {
        var book = Assert.IsType<Spellbook>(MakeReward("full_spellbook", "a full spellbook (all 64 spells)"));
        Assert.Equal((ulong.MaxValue, 64), (book.Content, book.SpellCount));

        foreach (var (recipe, label, effect) in new[]
                 {
                     ("keg_greater_heal", "a keg of 100 greater heal potions", PotionEffect.HealGreater),
                     ("keg_greater_cure", "a keg of 100 greater cure potions", PotionEffect.CureGreater),
                     ("keg_total_refresh", "a keg of 100 total refresh potions", PotionEffect.RefreshTotal)
                 })
        {
            var keg = Assert.IsType<PotionKeg>(MakeReward(recipe, label));
            Assert.Equal((100, effect), (keg.Held, keg.Type));
        }

        // 300 of each reagent, as eight deeds: loose they would weigh 240 stones
        var bag = Assert.IsType<Bag>(MakeReward("reagent_deeds", "a bag of deeds for 300 of each reagent"));
        var deeds = bag.Items.Select(i => Assert.IsType<CommodityDeed>(i)).ToList();
        Assert.Equal(8, deeds.Count);
        Assert.All(deeds, d => Assert.Equal(300, d.Commodity.Amount));
        Assert.Equal(8, deeds.Select(d => d.Commodity.GetType()).Distinct().Count());
        Assert.InRange(bag.TotalWeight + (int)bag.Weight, 1, 20);
        var held = deeds.Select(d => d.Commodity).ToList();
        bag.Delete(); // an unplaced gift is removed whole: the reagents inside the deeds go with it
        Assert.All(held, i => Assert.True(i.Deleted));

        Assert.IsType<ScarecrowDeed>(MakeReward("scarecrow", "a deed for a scarecrow"));
    }

    [Fact]
    public void TheMagesHatAlwaysCarriesLowerReagentCostAndThreeMoreWorthHaving()
    {
        for (var i = 0; i < 200; i++)
        {
            var hat = Assert.IsType<WizardsHat>(MakeReward("mages_hat", "a mage's hat with four magic properties"));
            Assert.InRange(hat.Attributes.LowerRegCost, 14, 20);
            var a = hat.Attributes;
            var r = hat.Resistances;
            var more = new[]
            {
                a.LowerManaCost, a.RegenMana, a.BonusMana, a.RegenHits, a.BonusHits, a.RegenStam, a.BonusStam, a.Luck,
                a.ReflectPhysical, r.Physical, r.Fire, r.Cold, r.Poison, r.Energy
            };
            Assert.Equal(3, more.Count(v => v > 0));
            // never above what the game's own loot can put on a hat
            Assert.True(a.LowerManaCost <= 8 && a.RegenMana <= 2 && a.BonusMana <= 8 && a.RegenHits <= 2 && a.BonusHits <= 5 &&
                        a.RegenStam <= 3 && a.BonusStam <= 8 && a.Luck <= 100 && a.ReflectPhysical <= 15);
            Assert.All(new[] { r.Physical, r.Fire, r.Cold, r.Poison, r.Energy }, v => Assert.InRange(v, 0, 15));
            // and none of the picks the stock roller can waste
            Assert.Equal((0, 0, 0, 0), (a.NightSight, hat.ClothingAttributes.LowerStatReq, hat.ClothingAttributes.DurabilityBonus,
                hat.ClothingAttributes.SelfRepair));
            hat.Delete();
        }
    }

    [Fact]
    public void ATradeApronLiftsItsCraftPastTheCapOnlyWhileWorn()
    {
        var skill = _p.Skills[SkillName.Carpentry];
        skill.Base = 100.0;
        Assert.Equal((100.0, 100.0), (skill.Cap, skill.Value)); // a grandmaster at the cap

        var apron = Assert.IsType<TradeApron>(MakeReward("apron_carpentry", "a carpenter's apron, blessed (carpentry +5)"));
        Assert.Equal((SkillName.Carpentry, 5, LootType.Blessed, "a carpenter's apron"), (apron.Skill, apron.Bonus, apron.LootType, apron.Name));
        _p.Backpack.DropItem(apron);
        Assert.Equal(100.0, skill.Value); // carried is not worn

        _p.AddItem(apron);
        Assert.Equal(105.0, skill.Value);  // the stock skill-bonus property would stop at the cap: 100
        Assert.Equal(100.0, skill.Base);   // the real skill is untouched
        Assert.Equal(SkillName.Carpentry, Assert.Single(_p.SkillMods).Skill); // one skill only

        // saved while worn: a skill mod is not saved with its wearer, so the apron puts its own back on load
        var writer = new BufferWriter(true);
        apron.Serialize(writer);
        var bytes = new byte[writer.Position];
        writer.Buffer.AsSpan(0, (int)writer.Position).CopyTo(bytes);

        _p.Backpack.DropItem(apron);
        Assert.Equal(100.0, skill.Value);  // taken off: gone

        var loaded = new TradeApron(World.NewItem);
        _made.Add(loaded);
        var reader = new BufferReader(bytes);
        loaded.Deserialize(reader);
        Assert.Equal(bytes.Length, reader.Position);
        Assert.Equal((SkillName.Carpentry, 5, LootType.Blessed, "a carpenter's apron"), (loaded.Skill, loaded.Bonus, loaded.LootType, loaded.Name));
        Assert.Same(_p, loaded.Parent);
        Assert.Equal(105.0, skill.Value);
        loaded.OnRemoved(_p);
        Assert.Equal(100.0, skill.Value);

        Assert.Equal("a bowyer's apron, blessed (fletching +5)", GoodsCatalog.NewClaim("gift", "apron_fletching", () => 0).Label);
        Assert.Equal("a tailor's apron, blessed (tailoring +5)", GoodsCatalog.NewClaim("gift", "apron_tailoring", () => 0).Label);
        Assert.Equal("a scribe's apron, blessed (inscription +5)", GoodsCatalog.NewClaim("gift", "apron_inscription", () => 0).Label);
    }

    [Fact]
    public void NoListHoldsVendorJunkAndEveryGiftListOffersThreeThingsNoVendorSells()
    {
        var junk = new[] { "wizards_hat", "magic_wizards_hat", "sandals", "lantern", "sewing_kit", "dye_tub", "recall_rune", "scribes_pen", "pen_and_ink" };
        var plain = new[] { "spellbook", "potion_keg", "runebook", "bag_of_reagents", "training_dummy", "archery_butte", "globe", "full_vials_rack" };
        foreach (var name in new[] { "smith", "wood", "bow", "cloth", "leather", "alchemy", "scribe", "mage" })
        {
            var list = GoodsCatalog.RewardsByName(name);
            Assert.NotNull(list);
            Assert.True(list.Gift.Length >= 3, name);
            Assert.Empty(list.Gift.Intersect(junk));
            Assert.Empty(list.Bonus.Intersect(junk));
            Assert.Empty(list.Gift.Intersect(plain)); // the plainer things are small extras now, never the gift
            Assert.Empty(list.Gift.Intersect(list.Bonus));
        }

        Assert.Equal(new[] { "mages_hat", "full_spellbook", "reagent_deeds" }, GoodsCatalog.RewardsByName("mage").Gift);
        Assert.Equal(("bow", "wood"), (GoodsCatalog.TradeFor("bowyer").Rewards, GoodsCatalog.TradeFor("carpenter").Rewards));
        Assert.Contains("apron_fletching", GoodsCatalog.RewardsByName("bow").Gift);
        Assert.Contains("apron_carpentry", GoodsCatalog.RewardsByName("wood").Gift);
        // a gift chosen under the older lists and still waiting in a save can still be made
        Assert.All(junk.Concat(plain), k => Assert.True(GoodsCatalog.Knows(k), k));
    }

    // ---- the supplier's gift ------------------------------------------------------------------------------------------

    // the owner's dev play, 2026-11-30: a gift earned while another still waited was announced with the OLDER gift's list.
    [Fact]
    public void AGiftEarnedWhileAnotherWaitsIsNamedAsItsOwnAndTheOldestIsStillChosenFirst()
    {
        var file = File.ReadAllText(ShippedFile());
        Assert.Contains("\"giftEvery\": 5,", file);
        Assert.Null(GoodsCatalog.Load(file.Replace("\"giftEvery\": 5,", "\"giftEvery\": 1,")));

        Order();
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        Assert.Contains(_told, t => t.StartsWith("You have earned a supplier's gift from Tomas the blacksmith. Say [Errands gift 1, 2 or 3: ") &&
                                    !t.Contains("after it"));

        _told.Clear();
        Order();
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        Assert.Equal(2, Errands.GiftsWaitingForTests(_char));
        var named = _told.FindIndex(t => t.StartsWith("You have earned a supplier's gift from Tomas the blacksmith: ") &&
                                         t.EndsWith(". It waits behind an earlier gift you have not chosen yet."));
        Assert.True(named >= 0);
        Assert.DoesNotContain("[Errands gift", _told[named]); // no numbers on the one that cannot be chosen yet
        Assert.StartsWith("A supplier's gift from Tomas the blacksmith is waiting. Say [Errands gift 1, 2 or 3: ", _told[named + 1]);
        Assert.EndsWith(" (1 more waits after it.)", _told[named + 1]);

        _told.Clear();
        Errands.Gift(_p, 1);
        Assert.StartsWith("You choose ", _told[0]);
        Assert.StartsWith("A supplier's gift from Tomas the blacksmith is waiting. Say [Errands gift 1, 2 or 3: ", _told[1]);
        Assert.DoesNotContain("after it", _told[1]);
        Assert.Equal(1, Errands.GiftsWaitingForTests(_char));
    }

    // Codex "Goods 4": a gift that cannot fit, then collected - here with the real pack and its real weight limit,
    // not a stand-in. A full keg weighs 100 stones.
    [Fact]
    public void AFullKegThatDoesNotFitTheRealPackStaysOwedAndIsCollectedOnceThereIsRoom()
    {
        var file = File.ReadAllText(ShippedFile());
        const string smithGifts = "\"gift\": [\"ancient_smithy_hammer\", \"colored_anvil\", \"gargoyles_pickaxe\"]";
        Assert.Contains(smithGifts, file);
        Assert.Contains("\"giftEvery\": 5,", file);
        Assert.Null(GoodsCatalog.Load(file.Replace(smithGifts, "\"gift\": [\"keg_greater_heal\"]").Replace("\"giftEvery\": 5,", "\"giftEvery\": 1,")));
        Order();
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        Assert.Equal(1, Errands.GiftsWaitingForTests(_char));

        var pack = _p.Backpack;
        var load = new Item(0xFAF) { Weight = pack.MaxWeight - pack.TotalWeight - 50 }; // 50 stones of room left: not enough
        _made.Add(load);
        pack.DropItem(load);
        Assert.InRange(pack.MaxWeight, 100, 100000);

        _told.Clear();
        Errands.Gift(_p, 1);
        var claim = Assert.Single(Errands.GiftClaimsForTests(_char));
        Assert.Equal(("keg_greater_heal", PayState.Owed), (claim.Recipe, claim.State));
        Assert.Equal(0, Has<PotionKeg>());
        Assert.Equal(0, Errands.GiftsWaitingForTests(_char)); // the choice is made for good
        Assert.Contains(_told, t => t == "You choose a keg of 100 greater heal potions, but you have no room in your pack for it. Make room, then say [Errands collect.");
        var kegsInTheWorld = World.Items.Values.Count(i => i is PotionKeg { Deleted: false });

        Errands.CollectForTests(_p); // still no room: nothing given, nothing lost, no keg left lying about
        Assert.Equal((PayState.Owed, 0), (claim.State, Has<PotionKeg>()));
        Assert.Equal(kegsInTheWorld, World.Items.Values.Count(i => i is PotionKeg { Deleted: false }));

        load.Delete();
        Errands.CollectForTests(_p);
        Assert.Equal(PayState.Paid, claim.State);
        var keg = Assert.IsType<PotionKeg>(Assert.Single(pack.Items, i => i is PotionKeg));
        Assert.Equal((100, PotionEffect.HealGreater), (keg.Held, keg.Type));
        Errands.CollectForTests(_p); // and only once
        Assert.Equal(1, Has<PotionKeg>());
    }

    [Fact]
    public void TheFifthOrderEarnsAGiftChosenOnce()
    {
        for (var i = 0; i < 5; i++)
        {
            Order();
            Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        }

        Assert.Equal((0, 1), (Errands.SupplierCountForTests(_char), Errands.GiftsWaitingForTests(_char)));
        Assert.Equal((5, 250L), Errands.DeliveredForTests(_char, _npcId, "IronIngot")); // the lifetime tally (save 4)
        Assert.Contains(_told, t => t.StartsWith("You have earned a supplier's gift from Tomas the blacksmith. Say [Errands gift 1, 2 or 3: "));
        Assert.Contains(_told, t => t == "That is four of five orders toward a supplier's gift.");
        Assert.Single(_told, t => t == "Your next delivery earns a supplier's gift.");

        Errands.RoundTripForTests(); // the gift waits in the save, apart from the rows
        Assert.Equal(1, Errands.GiftsWaitingForTests(_char));
        Assert.Equal((5, 250L), Errands.DeliveredForTests(_char, _npcId, "IronIngot"));
        Assert.All(Errands.GiftOptionsForTests(_char), o => Assert.Equal((1, "gift"), (o.Amount, o.Part)));

        _told.Clear();
        Errands.Gift(_p, 0);
        Assert.StartsWith("A supplier's gift from Tomas the blacksmith is waiting. Say [Errands gift 1, 2 or 3: ", Assert.Single(_told));

        _drop = (_, _, _) => false; // a full pack: the choice is still made for good
        Errands.Gift(_p, 2);
        Assert.Equal(0, Errands.GiftsWaitingForTests(_char));
        var claim = Assert.Single(Errands.GiftClaimsForTests(_char));
        Assert.Equal(PayState.Owed, claim.State);
        Errands.Gift(_p, 1);
        Assert.Equal("No supplier's gift is waiting for you.", _told[^1]);

        _drop = (pack, m, item) => pack.TryDropItem(m, item, false);
        Errands.RoundTripForTests();
        Errands.CollectForTests(_p);
        Errands.CollectForTests(_p);
        Assert.Contains(_told, t => t == $"You collect {claim.Label}.");
        Assert.Single(_told, t => t.StartsWith("You collect "));
    }

    // ---- the save record ----------------------------------------------------------------------------------------------

    [Fact]
    public void AnOpenOrderSurvivesASaveAndABuildOneSaveStillLoads()
    {
        var row = Order(250, 2, 2188);
        Errands.RoundTripForTests();
        var back = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("goods", "IronIngot", 250, 2, 2188, "blacksmith", "smith", Line),
            (back.Kind, back.Good, back.Amount, back.Bracket, back.CoinDue, back.Trade, back.Rewards, back.ThanksLine));
        Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(250))));
        Assert.Equal(2188, Gold);

        // a record written by build 1 (save version 1) has none of the goods fields and loads as it always did
        Errands.ResetForTests();
        Errands.AddRowForTests(new ErrandRow
        {
            Id = 7, Version = 1, Kind = "word", Route = "kin", Character = _char, Sender = _npcId, Receiver = Guid.NewGuid(),
            State = ErrandState.Accepted, DueAt = 14400, AskSeed = "seed", AskHash = "hash"
        });
        Errands.RoundTripAsVersionForTests(1);
        var old = Assert.Single(Errands.RowsForTests);
        Assert.Equal((7, "word", "seed", null, TakeState.None), (old.Id, old.Kind, old.AskSeed, old.Good, old.Take));
        Assert.Null(old.Items);
    }

    // ---- asking and saying yes ----------------------------------------------------------------------------------------

    [Fact]
    public async Task ATradespersonAsksTheOfferIsAMessageAndYesMakesTheOrder()
    {
        _dice.Enqueue(0);  // the one-in-four ask
        _dice.Enqueue(0);  // goods rather than a message
        _dice.Enqueue(10); // the coin roll: dead centre
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.NotNull(turn.Ask);
        Assert.Equal(Line, Errands.AfterReply(_npc, _p, turn, FakeBrain.Build(turn.Ask, _npcId), true, _revision));
        Assert.Equal("Tomas the tailor wants a commodity deed holding exactly 50 iron ingots. It pays 312 gold. " +
                     "You have six hours of your own time in the world. Say yes or no.", Assert.Single(_told));
        Assert.Empty(Errands.RowsForTests);

        _revision++;
        var yes = await Errands.BeforeTurnAsync(_npc, _p, "yes", _revision, false);
        Assert.True(yes.Handled && yes.Spoke);
        var row = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("goods", "IronIngot", 50, 312, 0, "blacksmith", "smith", 21600L),
            (row.Kind, row.Good, row.Amount, row.CoinDue, row.Bracket, row.Trade, row.Rewards, row.DueAt));
        Assert.Equal("You have agreed to bring Tomas the tailor a deed of exactly 50 iron ingots for 312 gold. " +
                     "Tomas the tailor hands you an empty commodity deed. Fill it at your bank box, then hand it back. " +
                     "Say [Errands to see your orders.", _told[^1]);
        // the owner, 2026-11-26: the tradesperson hands over the empty deed - one, unfilled, in the pack
        var given = Assert.IsType<CommodityDeed>(Assert.Single(_p.Backpack.Items, i => i is CommodityDeed));
        Assert.Null(given.Commodity);

        // asked about it later: the stored line and the order again, with no brain call
        var calls = _brain.Proofs;
        _revision++;
        var again = await Errands.BeforeTurnAsync(_npc, _p, "what was it you wanted", _revision, false);
        Assert.True(again.Spoke);
        Assert.Equal("Order for Tomas the tailor: exactly 50 iron ingots, 312 gold, about 6 hours left.", _told[^1]);
        Assert.Equal(calls, _brain.Proofs);

        // and the hand-in needs no brain either
        _brain.Down = false;
        Assert.True(_npc.OnDragDrop(_p, Deed(new IronIngot(50))));
        Assert.Equal(312, Gold);
        Assert.Equal(calls, _brain.Proofs);
    }

    [Fact]
    public async Task WithNoRoomForTheEmptyDeedTheOrderStillStandsAndTheMessageSaysWhereToBuyOne()
    {
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        _dice.Enqueue(10);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Errands.AfterReply(_npc, _p, turn, FakeBrain.Build(turn.Ask, _npcId), true, _revision);
        Errands.DropInPack = (_, _, _) => false; // the stock code refuses: nothing more fits
        var before = World.Items.Count;

        _revision++;
        var yes = await Errands.BeforeTurnAsync(_npc, _p, "Yes, I can do that", _revision, false);
        Assert.True(yes.Handled && yes.Spoke);
        Assert.Single(Errands.RowsForTests);
        Assert.DoesNotContain(_p.Backpack.Items, i => i is CommodityDeed);
        Assert.Equal(before, World.Items.Count); // the deed that did not fit is gone, not left lying in the world
        Assert.Equal("You have agreed to bring Tomas the tailor a deed of exactly 50 iron ingots for 312 gold. " +
                     "You have no room for the empty commodity deed you were offered. A banker sells them. " +
                     "Fill one at your bank box, then hand it to Tomas the tailor. Say [Errands to see your orders.", _told[^1]);
    }

    // ---- the two unasked remarks (design 3.8, 8) ------------------------------------------------------------------------

    [Fact]
    public void ATownspersonGreetsAKnownSupplierOnceADayAndTheSaveRemembersWhoWasSupplied()
    {
        Assert.Null(Errands.AfterPlainReply(_npc, _p));                       // never supplied; and the hint's roll loses
        Order();
        Assert.True(_npc.OnDragDrop(_p, Deed(new IronIngot(50))));
        Assert.Equal("You have brought me goods before, and I have not forgotten it.", Errands.AfterPlainReply(_npc, _p));
        Assert.Null(Errands.AfterPlainReply(_npc, _p));                       // once a day for each townsperson
        _dice.Enqueue(0);
        Assert.Null(Errands.AfterPlainReply(_npc, _p));                       // and never the hint to one who has supplied them
        _dice.Clear();

        Errands.RoundTripForTests();                                          // a restart forgets "today", not who was supplied
        Assert.Equal(Errands.GoodsGreeting, Errands.AfterPlainReply(_npc, _p));

        Errands.SetGoodsForTests(false, true);                                // goods offers off: an old supplier is still greeted
        Errands.RoundTripForTests();
        Assert.Equal(Errands.GoodsGreeting, Errands.AfterPlainReply(_npc, _p));
        Errands.SetGoodsForTests(true, true);

        Errands.RoundTripAsVersionForTests(2);                                        // an older save has no such list: read, and empty
        Assert.Equal(1, Errands.SupplierCountForTests(_char));
        Assert.Null(Errands.AfterPlainReply(_npc, _p));
    }

    [Fact]
    public void TheHintIsOneOfFiveApprovedLines_DrawnEachTime()
    {
        Assert.Equal(5, Errands.GoodsHints.Length);
        Assert.Equal(5, new HashSet<string>(Errands.GoodsHints).Count);

        for (var i = 0; i < Errands.GoodsHints.Length; i++)
        {
            Errands.RoundTripForTests();                                      // "today" forgotten
            _dice.Clear();
            _dice.Enqueue(0);                                                 // the roll won
            _dice.Enqueue(i);                                                 // which line
            Assert.Equal(Errands.GoodsHints[i], Errands.AfterPlainReply(_npc, _p));
        }
    }

    [Fact]
    public async Task TheHintIsSaidNowAndThenOnceADayByAGoodsTradeWhileOrdersAreOnOffer()
    {
        _dice.Enqueue(5);
        Assert.Null(Errands.AfterPlainReply(_npc, _p));                       // the roll lost
        _dice.Enqueue(0);
        _dice.Enqueue(0);                                                     // which of the five approved hints: the first
        Assert.Equal("They say a tradesman remembers who kept his shelves full.", Errands.AfterPlainReply(_npc, _p));
        _dice.Enqueue(0);
        Assert.Null(Errands.AfterPlainReply(_npc, _p));                       // once a day for each character
        Assert.Single(_dice);                                                 // ... without a roll
        _dice.Clear();

        Errands.RoundTripForTests();                                          // "today" forgotten, so each case below starts clean
        Errands.SetGoodsHintForTests(0);                                      // switched off
        _dice.Enqueue(0);
        Assert.Null(Errands.AfterPlainReply(_npc, _p));
        Errands.SetGoodsHintForTests(12);
        Errands.SetGoodsForTests(false, true);                                // goods orders not on offer: nothing to hint at
        Assert.Null(Errands.AfterPlainReply(_npc, _p));
        Errands.SetGoodsForTests(true, true);
        var role = _role;
        _role = "baker";                                                      // not a goods trade
        Assert.Null(Errands.AfterPlainReply(_npc, _p));
        _role = role;
        Assert.Single(_dice);                                                 // none of the three rolled

        // an ask waiting for its answer: nothing else is said
        _dice.Clear();
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        _dice.Enqueue(10);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.NotNull(Errands.AfterReply(_npc, _p, turn, FakeBrain.Build(turn.Ask, _npcId), true, _revision));
        _dice.Enqueue(0);
        Assert.Null(Errands.AfterPlainReply(_npc, _p));
    }

    [Fact]
    public async Task NoGoodsOrderIsOfferedOrAcceptedOnceTheDaysThreeAreSpent()
    {
        for (var i = 0; i < 3; i++)
        {
            Order();
            Assert.True(Errands.GoodsDrop(_npc, _p, Deed(new IronIngot(50))));
        }

        _dice.Enqueue(0);
        _dice.Enqueue(0);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.Null(turn.Goods); // the ask, if any, is a message errand
    }

    // Codex "Goods 3" N6: with bottle and scroll deeds switched off, an alchemist's order could never be filled.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGoodThatCannotBeDeededHereIsNeverAskedFor(bool deedable)
    {
        AvalloneRules.DeedBottlesAndScrolls = deedable;
        _role = "alchemist";
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        _dice.Enqueue(10);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.Equal(deedable || Core.ML, turn.Goods != null);
        Assert.Equal(deedable || Core.ML, GoodsCatalog.Deedable(GoodsCatalog.GoodByKey("Bottle")));
        Assert.True(GoodsCatalog.Deedable(GoodsCatalog.GoodByKey("IronIngot")));
    }

    [Fact]
    public async Task ATradeNotOnTheTableNeverAsksForGoods()
    {
        _role = "baker";
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.Null(turn.Goods);
    }

    // ---- check this deed ----------------------------------------------------------------------------------------------

    [Fact]
    public void CheckThisDeedSaysWhetherItFillsAnOrderAndTakesNothing()
    {
        Order();
        var right = Deed(new IronIngot(50));
        var wrong = Deed(new IronIngot(40));
        Assert.Equal("This deed holds 50 iron ingots. It is right for the order for Tomas the blacksmith.", Errands.CheckDeedText(_p, right));
        Assert.Equal("This deed holds 40 iron ingots. Tomas the blacksmith asked for exactly 50: this is 10 short. The deed must hold the exact amount.",
            Errands.CheckDeedText(_p, wrong));
        var over = Deed(new IronIngot(75));
        Assert.Equal("This deed holds 75 iron ingots. Tomas the blacksmith asked for exactly 50: this is 25 too many. The deed must hold the exact amount.",
            Errands.CheckDeedText(_p, over));
        var other = Deed(new Board(50));
        Assert.Equal("This deed holds 50 boards. It does not fill any of your orders. Tomas the blacksmith asked for exactly 50 iron ingots.",
            Errands.CheckDeedText(_p, other));
        Assert.False(over.Deleted || other.Deleted);
        Assert.Equal("That is not a commodity deed in your pack or your bank box.", Errands.CheckDeedText(_p, new Backpack()));
        Assert.False(right.Deleted || wrong.Deleted);
        Assert.Equal(ErrandState.Accepted, Assert.Single(Errands.RowsForTests).State);
    }

    // The opening line (the owner, 2026-11-25): the short line first; the ask and the offer message only on.
    [Fact]
    public async Task WithTheOpeningLineTheOrderIsDescribedOnlyWhenTheTravellerSaysGoOn()
    {
        Errands.SetOpeningLineForTests(true);
        _dice.Enqueue(0);  // the one-in-four ask
        _dice.Enqueue(0);  // goods rather than a message
        _dice.Enqueue(10); // the coin roll: dead centre
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.NotNull(turn.Ask);
        Assert.Equal(Errands.OpeningGoods, Errands.AfterReply(_npc, _p, turn, FakeBrain.Build(turn.Ask, _npcId), true, _revision));
        Assert.Empty(_told);                                                     // no offer message yet
        Assert.Empty(Errands.RowsForTests);

        _revision++;
        var told = await Errands.BeforeTurnAsync(_npc, _p, "what job?", _revision, false);
        Assert.True(told.Handled && told.Spoke);
        Assert.Equal(Line, told.Said);
        Assert.Equal("Tomas the tailor wants a commodity deed holding exactly 50 iron ingots. It pays 312 gold. " +
                     "You have six hours of your own time in the world. Say yes or no.", Assert.Single(_told));
        Assert.Empty(Errands.RowsForTests);                                      // nothing agreed by "what job?"

        _revision++;
        var yes = await Errands.BeforeTurnAsync(_npc, _p, "yes", _revision, false);
        Assert.True(yes.Handled && yes.Spoke);
        var row = Assert.Single(Errands.RowsForTests);
        Assert.Equal(("goods", "IronIngot", 50, 312), (row.Kind, row.Good, row.Amount, row.CoinDue));
    }

    [Fact]
    public async Task NoToTheOpeningLineOfAGoodsOrderMakesNothingAndShowsNoOffer()
    {
        Errands.SetOpeningLineForTests(true);
        _dice.Enqueue(0);
        _dice.Enqueue(0);
        _dice.Enqueue(10);
        var turn = await Errands.BeforeTurnAsync(_npc, _p, "good day", _revision, false);
        Assert.Equal(Errands.OpeningGoods, Errands.AfterReply(_npc, _p, turn, FakeBrain.Build(turn.Ask, _npcId), true, _revision));
        _revision++;
        var no = await Errands.BeforeTurnAsync(_npc, _p, "no", _revision, false);
        Assert.True(no.Handled && no.Spoke);
        Assert.Empty(_told);
        Assert.Empty(Errands.RowsForTests);
    }
}
