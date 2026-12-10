using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Server.Items;
using Server.Logging;

namespace Server.Avallone.Errands;

// Errands build 2 - the goods-wanted errand (design: Projects/Avallone-Goods-Errand-Design.md in the wiki; Codex
// "Goods 2" 2026-11-25). What may be asked for, by whom, in what amounts and at what pay, and what an order can give.
// Nothing here decides an order; Errands (ErrandGoods.cs) does.
//
// Two halves, kept apart on purpose (Codex N1):
//  - WHAT A REWARD IS lives in this code: a short named recipe that makes one item. A settings file can never name a
//    class; it can only choose among the recipes below.
//  - WHICH rewards, goods, amounts and chances are in use lives in Data/Avallone/goods.json. Every number is a setting.
//    The file is checked whole when the shard starts: one bad name or one number out of range and goods offers stay
//    off, with the reason shown to staff ([Errands status). Orders, gifts and debts already earned do not depend on
//    the file and are never cancelled by it (Codex N8).

public sealed record Good(string Key, Type Type, CraftResource? Plain, string Say, string Name, int Price, int[] Amounts);

public sealed record GoodsTrade(string Role, string Good, string Rewards);

public sealed record GoodsRewards(string Name, string[] Bonus, string[] Gift, string Prize);

// One reward: how it is described and how it is made. `Make` is given the claim, whose Amount, Arg1 and Arg2 were
// settled once when the claim was written.
public sealed record RewardRecipe(string Key, Func<ErrandClaim, string> Label, Func<ErrandClaim, Item> Make, bool Sized = false);

public static class GoodsCatalog
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(GoodsCatalog));
    public const string FilePath = "Data/Avallone/goods.json";
    public const int Brackets = 4;

    // ---- the goods the code knows how to recognise. Exact class; where a class can carry a material, the plain one. --
    private static readonly Dictionary<string, (Type Type, CraftResource? Plain)> _known = new()
    {
        ["IronIngot"] = (typeof(IronIngot), CraftResource.Iron),
        ["Board"] = (typeof(Board), CraftResource.RegularWood),
        ["BoltOfCloth"] = (typeof(BoltOfCloth), null),
        ["Leather"] = (typeof(Leather), CraftResource.RegularLeather),
        ["Bottle"] = (typeof(Bottle), null),
        ["BlankScroll"] = (typeof(BlankScroll), null),
        ["BlackPearl"] = (typeof(BlackPearl), null),
        ["Bloodmoss"] = (typeof(Bloodmoss), null),
        ["Garlic"] = (typeof(Garlic), null),
        ["Ginseng"] = (typeof(Ginseng), null),
        ["MandrakeRoot"] = (typeof(MandrakeRoot), null),
        ["Nightshade"] = (typeof(Nightshade), null),
        ["SpidersSilk"] = (typeof(SpidersSilk), null),
        ["SulfurousAsh"] = (typeof(SulfurousAsh), null)
    };

    // ---- the recipes ------------------------------------------------------------------------------------------------
    private static readonly Dictionary<string, RewardRecipe> _recipes = Build();

    private static Dictionary<string, RewardRecipe> Build()
    {
        var d = new Dictionary<string, RewardRecipe>();

        void One(string key, string label, Func<Item> make) => d[key] = new RewardRecipe(key, _ => label, _ => make());

        void Stack(string key, string plural, Func<int, Item> make) =>
            d[key] = new RewardRecipe(key, c => $"{c.Amount} {plural}", c => make(c.Amount), true);

        void Potions(string key, string plural, Func<Item> one) =>
            d[key] = new RewardRecipe(key, c => $"a bag of {c.Amount} {plural}", c =>
            {
                // Potions do not stack on this rule set (BasePotion: Stackable = Core.ML), so they come as one bag.
                var bag = new Bag();
                for (var i = 0; i < c.Amount; i++)
                {
                    bag.DropItem(one());
                }

                return bag;
            }, true);

        // smith trades and tinkers
        One("sturdy_pickaxe", "a sturdy pickaxe", () => new SturdyPickaxe());
        One("sturdy_shovel", "a sturdy shovel", () => new SturdyShovel());
        One("prospectors_tool", "a prospector's tool", () => new ProspectorsTool());
        One("mining_gloves", "leather gloves of mining", () => new LeatherGlovesOfMining(1));
        One("powder_of_temperament", "powder of temperament", () => new PowderOfTemperament());
        One("ancient_smithy_hammer", "an ancient smithy hammer", () => new AncientSmithyHammer(10));
        One("colored_anvil", "a coloured anvil", () => new ColoredAnvil());
        One("gargoyles_pickaxe", "a gargoyle's pickaxe", () => new GargoylesPickaxe());
        // carpenters and bowyers
        One("potted_plant", "a potted plant", () => new PottedPlant());
        One("potted_tree", "a potted tree", () => new PottedTree());
        One("lantern", "a lantern", () => new Lantern());
        One("candelabra", "a candelabra", () => new Candelabra());
        One("water_barrel", "a water barrel", () => new WaterBarrel());
        One("training_dummy", "a deed for a training dummy", () => new TrainingDummyEastDeed());
        One("archery_butte", "a deed for an archery butte", () => new ArcheryButteDeed());
        One("furniture_dye_tub", "a furniture dye tub", () => new FurnitureDyeTub());
        // tailors and weavers
        One("sewing_kit", "a sewing kit", () => new SewingKit());
        One("dye_tub", "a dye tub", () => new DyeTub());
        One("sandals", "a pair of sandals", () => new Sandals());
        One("wizards_hat", "a wizard's hat", () => new WizardsHat());
        One("wall_banner", "a deed for a wall banner", () => new BannerDeed());
        One("clothing_bless_deed", "a clothing bless deed", () => new ClothingBlessDeed());
        One("flower_tapestry", "a deed for a flower tapestry", () => new LightFlowerTapestryEastDeed());
        One("special_dye_tub", "a special dye tub", () => new SpecialDyeTub());
        // tanners and cobblers
        One("stretched_hide", "a deed for a stretched hide", () => new SmallStretchedHideEastDeed());
        One("brown_bear_rug", "a deed for a brown bear rug", () => new BrownBearRugEastDeed());
        One("polar_bear_rug", "a deed for a polar bear rug", () => new PolarBearRugEastDeed());
        One("leather_dye_tub", "a leather dye tub", () => new LeatherDyeTub());
        // alchemists
        Potions("greater_heal_potions", "greater heal potions", () => new GreaterHealPotion());
        Potions("greater_cure_potions", "greater cure potions", () => new GreaterCurePotion());
        Potions("greater_strength_potions", "greater strength potions", () => new GreaterStrengthPotion());
        Potions("greater_agility_potions", "greater agility potions", () => new GreaterAgilityPotion());
        Potions("total_refresh_potions", "total refresh potions", () => new TotalRefreshPotion());
        One("heating_stand", "a heating stand", () => new HeatingStand());
        One("potion_keg", "a potion keg", () => new PotionKeg());
        One("full_vials_rack", "a rack of full vials", () => new FullVialsWRack());
        One("bag_of_reagents", "a bag of reagents", () => new BagOfReagents());
        // scribes, mages and herbalists
        One("recall_rune", "a recall rune", () => new RecallRune());
        One("scribes_pen", "a scribe's pen", () => new ScribesPen());
        One("pen_and_ink", "a pen and ink", () => new PenAndInk());
        One("hourglass", "an hourglass", () => new Hourglass());
        One("scales", "a set of scales", () => new Scales());
        Stack("recall_scrolls", "recall scrolls", n => new RecallScroll(n));
        Stack("mark_scrolls", "mark scrolls", n => new MarkScroll(n));
        Stack("gate_scrolls", "gate travel scrolls", n => new GateTravelScroll(n));
        One("runebook", "a runebook", () => new Runebook());
        One("globe", "a globe", () => new Globe());
        One("runebook_dye_tub", "a runebook dye tub", () => new RunebookDyeTub());
        One("arcane_gem", "an arcane gem", () => new ArcaneGem());
        One("brazier", "a brazier", () => new Brazier());
        One("magic_wizards_hat", "a magic wizard's hat", () => new MagicWizardsHat());
        One("spellbook", "a spellbook", () => new Spellbook());

        // Supplier's gifts worth five orders: rewards meant to be worth the effort (the owner, 2026-11-30).
        // Nothing here is sold by a vendor. The older, plainer gifts above stay as recipes: the lists in
        // goods.json now use them as the small bonus, and a gift already waiting in a save still names them.
        One("mages_hat", "a mage's hat with four magic properties", MagesHat);
        One("full_spellbook", "a full spellbook (all 64 spells)", () => new Spellbook(ulong.MaxValue));
        One("reagent_deeds", "a bag of deeds for 300 of each reagent", () => ReagentDeeds(300));
        void Keg(string key, string what, PotionEffect effect) =>
            One(key, $"a keg of 100 {what} potions", () => new PotionKeg { Type = effect, Held = 100 });
        Keg("keg_greater_heal", "greater heal", PotionEffect.HealGreater);
        Keg("keg_greater_cure", "greater cure", PotionEffect.CureGreater);
        Keg("keg_total_refresh", "total refresh", PotionEffect.RefreshTotal);
        void Apron(string key, SkillName skill) =>
            One(key, $"{TradeApron.NameFor(skill)}, blessed ({Words(skill == SkillName.Inscribe ? "Inscription" : skill.ToString())} +{ApronBonus})",
                () => new TradeApron(skill, ApronBonus));
        Apron("apron_carpentry", SkillName.Carpentry);
        Apron("apron_fletching", SkillName.Fletching);
        Apron("apron_tailoring", SkillName.Tailoring);
        Apron("apron_inscription", SkillName.Inscribe);
        One("scarecrow", "a deed for a scarecrow", () => new ScarecrowDeed());

        // the top prizes: Arg1 and Arg2 are settled when the claim is written and never worked out again
        string Runic(ErrandClaim c, string what) =>
            $"a {Words(((CraftResource)c.Arg1).ToString())} runic {what} with {c.Arg2} uses";
        d["runic_hammer"] = new RewardRecipe("runic_hammer", c => Runic(c, "hammer"),
            c => new RunicHammer((CraftResource)c.Arg1, c.Arg2));
        d["runic_sewing_kit"] = new RewardRecipe("runic_sewing_kit", c => Runic(c, "sewing kit"),
            c => new RunicSewingKit((CraftResource)c.Arg1, c.Arg2));
        d["power_scroll"] = new RewardRecipe("power_scroll",
            c => $"a power scroll of {Words(((SkillName)c.Arg1).ToString())} ({c.Arg2})",
            c => new PowerScroll((SkillName)c.Arg1, c.Arg2));
        return d;
    }

    public const int ApronBonus = 5;

    // A wizard's hat with lower reagent cost and three more properties, each rolled in the top third of what the
    // game's own loot can put on a hat (the ranges are BaseRunicTool.ApplyAttributesTo(BaseHat)'s). Not that roller
    // itself: it can spend its picks on durability, night sight or lower requirements, and a hat worth nothing was
    // the complaint. The roll happens when the hat is made, so nobody sees one they do not then own.
    internal static Item MagesHat()
    {
        var hat = new WizardsHat();
        static int Roll(int most) => Math.Max(1, (int)Math.Round(most * (70 + Utility.Random(31)) / 100.0));
        hat.Attributes.LowerRegCost = Roll(20);
        var more = new List<Action>
        {
            () => hat.Attributes.LowerManaCost = Roll(8),
            () => hat.Attributes.RegenMana = Roll(2),
            () => hat.Attributes.BonusMana = Roll(8),
            () => hat.Attributes.RegenHits = Roll(2),
            () => hat.Attributes.BonusHits = Roll(5),
            () => hat.Attributes.RegenStam = Roll(3),
            () => hat.Attributes.BonusStam = Roll(8),
            () => hat.Attributes.Luck = Roll(100),
            () => hat.Attributes.ReflectPhysical = Roll(15),
            () => hat.Resistances.Physical = Roll(15),
            () => hat.Resistances.Fire = Roll(15),
            () => hat.Resistances.Cold = Roll(15),
            () => hat.Resistances.Poison = Roll(15),
            () => hat.Resistances.Energy = Roll(15)
        };
        for (var i = 0; i < 3; i++)
        {
            var pick = Utility.Random(more.Count);
            more[pick]();
            more.RemoveAt(pick);
        }

        return hat;
    }

    // Eight commodity deeds in a bag, one for each reagent. Loose, 300 of each would weigh 240 stones - more than most
    // mages can lift - and the order that earned this was itself handed over as a deed.
    internal static Item ReagentDeeds(int each)
    {
        // Each stack is made inside the loop and is either owned by its deed or deleted before the next is made, so a
        // failure half way leaves nothing behind (Codex "Goods 4" G4-N2). The deeds go with the bag.
        var bag = new Bag();
        try
        {
            foreach (var make in new Func<Item>[]
                     {
                         () => new BlackPearl(each), () => new Bloodmoss(each), () => new Garlic(each), () => new Ginseng(each),
                         () => new MandrakeRoot(each), () => new Nightshade(each), () => new SpidersSilk(each),
                         () => new SulfurousAsh(each)
                     })
            {
                var deed = new CommodityDeed();
                bag.DropItem(deed);
                Item reagent = null;
                var owned = false;
                try
                {
                    reagent = make();
                    owned = deed.SetCommodity(reagent);
                }
                finally
                {
                    if (!owned)
                    {
                        reagent?.Delete();
                    }
                }

                if (!owned)
                {
                    throw new InvalidOperationException("a reagent could not be put in a commodity deed");
                }
            }

            return bag;
        }
        catch
        {
            bag.Delete();
            throw;
        }
    }

    internal static string Words(string pascal) =>
        Regex.Replace(pascal ?? "", "(?<=[a-z])(?=[A-Z])", " ").ToLowerInvariant();

    // ---- what the file holds ----------------------------------------------------------------------------------------
    private static Dictionary<string, Good> _goods = new();
    private static Dictionary<string, GoodsTrade> _trades = new();
    private static Dictionary<string, GoodsRewards> _rewards = new();
    private static string[] _reagents = [];

    public static string Fault { get; private set; } = "the goods file has not been loaded";
    public static bool Ready => Fault == null;

    public static int SharePercent { get; private set; } = 50;       // goods rather than a message, when both could be asked
    public static long DeadlineSeconds { get; private set; } = 21600; // six hours of the character's errand time
    public static int RollPercent { get; private set; } = 10;        // the coin roll, either side
    public static int[] BracketEdges { get; private set; } = [200, 400, 600]; // total skill, whole points
    public static int[] RatePercent { get; private set; } = [125, 150, 175, 200];
    public static int[] BonusOneIn { get; private set; } = [10, 5, 3, 2];
    public static int PrizePerMillion { get; private set; } = 10000; // 1 %
    public static int PrizeFromBracket { get; private set; } = 2;    // the two largest
    public static int GiftEvery { get; private set; } = 5;
    public static int GiftChoices { get; private set; } = 3;
    public static int StackSize { get; private set; } = 10;
    public static int Karma { get; private set; } = 50;
    public static CraftResource HammerMetal { get; private set; } = CraftResource.Gold;
    public static int HammerUses { get; private set; } = 30;
    public static CraftResource KitLeather { get; private set; } = CraftResource.HornedLeather;
    public static int KitUses { get; private set; } = 30;
    public static int Scroll120Percent { get; private set; } = 5;    // the champion's odds (BaseChampion.cs)
    public static int Scroll115Percent { get; private set; } = 35;
    public const int MaxCoin = 20000;                                // a typing slip in the file must not mint a fortune

    public static void Configure()
    {
        var path = Path.Combine(Core.BaseDirectory, FilePath);
        try
        {
            Fault = File.Exists(path) ? Load(File.ReadAllText(path)) : $"{FilePath} is missing";
        }
        catch (Exception e)
        {
            Fault = $"{FilePath} could not be read ({e.GetType().Name})";
        }

        if (Fault != null)
        {
            logger.Error("Avallone goods orders: {Why}. Goods offers stay OFF for this start.", Fault);
        }
    }

    // After the world is loaded: every recipe a list names is made once and removed again, so a recipe that cannot make
    // its item is found now and not when a player has earned it.
    public static void Initialize()
    {
        if (Fault == null && TrialMake() is { } bad)
        {
            Fault = bad;
            logger.Error("Avallone goods orders: {Why}. Goods offers stay OFF for this start.", Fault);
        }
    }

    internal static string TrialMake()
    {
        foreach (var list in _rewards.Values)
        {
            var keys = new List<string>(list.Bonus);
            keys.AddRange(list.Gift);
            keys.Add(list.Prize);
            foreach (var key in keys)
            {
                Item made = null;
                try
                {
                    var claim = NewClaim("trial", key, () => 0);
                    made = Make(claim);
                    if (made == null || claim.Label is not { Length: >= 1 and <= 80 })
                    {
                        return $"reward {key} makes nothing";
                    }
                }
                catch (Exception e)
                {
                    return $"reward {key} cannot be made ({e.GetType().Name})";
                }
                finally
                {
                    made?.Delete();
                }
            }
        }

        return null;
    }

    // Returns null when the whole file is usable, else the first thing wrong with it. Nothing is half-applied.
    public static string Load(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            var s = root.GetProperty("settings");
            int N(string name, int least, int most)
            {
                var v = s.GetProperty(name).GetInt32();
                return v >= least && v <= most ? v : throw new FormatException($"settings.{name} must be {least} to {most}");
            }

            int[] Four(JsonElement e, string what, int least, int most, int count = Brackets)
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != count)
                {
                    throw new FormatException($"{what} must list {count} numbers");
                }

                var got = new int[count];
                var i = 0;
                foreach (var x in e.EnumerateArray())
                {
                    got[i] = x.GetInt32();
                    if (got[i] < least || got[i] > most)
                    {
                        throw new FormatException($"{what} must be {least} to {most}");
                    }

                    i++;
                }

                return got;
            }

            CraftResource Res(string name, CraftResourceType type)
            {
                var text = s.GetProperty(name).GetString();
                return Enum.TryParse<CraftResource>(text, false, out var r) && Enum.IsDefined(r) &&
                       CraftResources.GetType(r) == type && r != CraftResource.Iron && r != CraftResource.RegularLeather
                    ? r : throw new FormatException($"settings.{name} is not a runic grade");
            }

            var share = N("sharePercent", 0, 100);
            var deadline = N("deadlineSeconds", 600, 604800);
            var roll = N("rollPercent", 0, 50);
            var edges = Four(s.GetProperty("bracketEdges"), "settings.bracketEdges", 1, 700, Brackets - 1);
            if (edges[0] >= edges[1] || edges[1] >= edges[2])
            {
                throw new FormatException("settings.bracketEdges must rise");
            }

            var rates = Four(s.GetProperty("ratePercent"), "settings.ratePercent", 50, 400);
            var bonus = Four(s.GetProperty("bonusOneIn"), "settings.bonusOneIn", 1, 1000000);
            var prize = N("prizePerMillion", 0, 10000);
            var prizeFrom = N("prizeFromBracket", 0, Brackets);
            var giftEvery = N("giftEvery", 1, 100);
            var giftChoices = N("giftChoices", 1, 3);
            var stack = N("stackSize", 1, 100);
            var karma = N("karma", 0, 500);
            var hammer = Res("hammerMetal", CraftResourceType.Metal);
            var hammerUses = N("hammerUses", 1, 200);
            var kit = Res("kitLeather", CraftResourceType.Leather);
            var kitUses = N("kitUses", 1, 200);
            var s120 = N("scroll120Percent", 0, 100);
            var s115 = N("scroll115Percent", 0, 100 - s120);

            var goods = new Dictionary<string, Good>();
            foreach (var g in root.GetProperty("goods").EnumerateObject())
            {
                if (!_known.TryGetValue(g.Name, out var known))
                {
                    throw new FormatException($"goods: {Short(g.Name)} is not a good this code knows");
                }

                var say = g.Value.GetProperty("say").GetString();
                var name = g.Value.GetProperty("name").GetString();
                if (!Phrase(say) || !Phrase(name))
                {
                    throw new FormatException($"goods.{g.Name}: say and name must be plain lower-case words");
                }

                var price = g.Value.GetProperty("price").GetInt32();
                var amounts = Four(g.Value.GetProperty("amounts"), $"goods.{g.Name}.amounts", 1, 60000);
                if (price < 1 || price > 1000)
                {
                    throw new FormatException($"goods.{g.Name}.price must be 1 to 1000");
                }

                for (var b = 0; b < Brackets; b++)
                {
                    if ((long)amounts[b] * price * rates[b] * (100 + roll) / 10000 > MaxCoin)
                    {
                        throw new FormatException($"goods.{g.Name}: an order would pay more than {MaxCoin} gold");
                    }
                }

                goods[g.Name] = new Good(g.Name, known.Type, known.Plain, say, name, price, amounts);
            }

            var reagents = new List<string>();
            foreach (var r in root.GetProperty("reagents").EnumerateArray())
            {
                var key = r.GetString();
                if (key == null || !goods.ContainsKey(key))
                {
                    throw new FormatException($"reagents: {Short(key)} is not in goods");
                }

                reagents.Add(key);
            }

            var rewards = new Dictionary<string, GoodsRewards>();
            foreach (var r in root.GetProperty("rewards").EnumerateObject())
            {
                string[] Keys(string field, int least)
                {
                    var got = new List<string>();
                    foreach (var k in r.Value.GetProperty(field).EnumerateArray())
                    {
                        var key = k.GetString();
                        if (key == null || !_recipes.ContainsKey(key) || key.StartsWith("runic_") || key == "power_scroll")
                        {
                            throw new FormatException($"rewards.{r.Name}.{field}: {Short(key)} is not a reward this code can make");
                        }

                        got.Add(key);
                    }

                    return got.Count >= least && got.Count <= 40 ? got.ToArray()
                        : throw new FormatException($"rewards.{r.Name}.{field} needs at least {least}");
                }

                var top = r.Value.GetProperty("prize").GetString();
                if (top is not ("runic_hammer" or "runic_sewing_kit" or "power_scroll"))
                {
                    throw new FormatException($"rewards.{r.Name}.prize: {Short(top)} is not a top prize this code can make");
                }

                rewards[r.Name] = new GoodsRewards(r.Name, Keys("bonus", 1), Keys("gift", 1), top);
            }

            var trades = new Dictionary<string, GoodsTrade>();
            foreach (var t in root.GetProperty("trades").EnumerateObject())
            {
                var good = t.Value.GetProperty("good").GetString();
                var list = t.Value.GetProperty("rewards").GetString();
                if (!Phrase(t.Name) || good == null || list == null || !rewards.ContainsKey(list) ||
                    (good == "reagent" ? reagents.Count == 0 : !goods.ContainsKey(good)))
                {
                    throw new FormatException($"trades.{Short(t.Name)}: an unknown good or reward list");
                }

                trades[t.Name] = new GoodsTrade(t.Name, good, list);
            }

            if (trades.Count == 0)
            {
                throw new FormatException("trades: none");
            }

            (_goods, _trades, _rewards, _reagents) = (goods, trades, rewards, reagents.ToArray());
            (SharePercent, DeadlineSeconds, RollPercent, BracketEdges, RatePercent, BonusOneIn) = (share, deadline, roll, edges, rates, bonus);
            (PrizePerMillion, PrizeFromBracket, GiftEvery, GiftChoices, StackSize, Karma) = (prize, prizeFrom, giftEvery, giftChoices, stack, karma);
            (HammerMetal, HammerUses, KitLeather, KitUses, Scroll120Percent, Scroll115Percent) = (hammer, hammerUses, kit, kitUses, s120, s115);
            return Fault = null;
        }
        catch (Exception e) when (e is FormatException or KeyNotFoundException or InvalidOperationException or JsonException)
        {
            return Fault = e is FormatException ? e.Message : $"{FilePath} is not in the expected shape ({e.GetType().Name})";
        }
    }

    private static string Short(string s) => s == null ? "(nothing)" : s.Length <= 30 ? s : s[..30];

    // A good's spoken and written names go into sentences: lower-case letters, spaces and apostrophes only.
    private static readonly Regex _phrase = new("^[a-z][a-z' ]{1,29}$", RegexOptions.Compiled);

    internal static bool Phrase(string s) => s != null && _phrase.IsMatch(s) && s == s.Trim();

    // ---- reading it -------------------------------------------------------------------------------------------------

    // The trade word of a role as the town list gives it: "blacksmith guildmistress" asks as "blacksmith" does.
    public static string TradeKey(string role)
    {
        var r = (role ?? "").Trim().ToLowerInvariant();
        foreach (var tail in new[] { " guildmaster", " guildmistress" })
        {
            if (r.EndsWith(tail, StringComparison.Ordinal))
            {
                r = r[..^tail.Length];
            }
        }

        return r;
    }

    public static GoodsTrade TradeFor(string role) => Ready && _trades.TryGetValue(TradeKey(role), out var t) ? t : null;

    public static Good GoodByKey(string key) => key != null && _goods.TryGetValue(key, out var g) ? g : null;

    public static GoodsRewards RewardsByName(string name) => name != null && _rewards.TryGetValue(name, out var r) ? r : null;

    // The good a trade asks for now; a "reagent" trade asks for one of the listed reagents, by the dice.
    public static Good GoodFor(GoodsTrade trade, Func<int, int> dice) =>
        trade.Good == "reagent" ? GoodByKey(_reagents[dice(_reagents.Length)]) : GoodByKey(trade.Good);

    public static int BracketOf(int skillsTotalTenths)
    {
        var b = 0;
        while (b < BracketEdges.Length && skillsTotalTenths >= BracketEdges[b] * 10)
        {
            b++;
        }

        return b;
    }

    public static int CoinFor(Good good, int bracket, Func<int, int> dice)
    {
        var percent = 100 - RollPercent + dice(2 * RollPercent + 1);
        return (int)Math.Round((long)good.Amounts[bracket] * good.Price * RatePercent[bracket] * percent / 10000.0);
    }

    // The class and material a deed's contents must be, by the key kept on the order's row. Known to the code alone, so
    // an order taken under an older file can still be handed in.
    public static bool IsExactly(Item item, string goodKey) =>
        item != null && goodKey != null && _known.TryGetValue(goodKey, out var k) && item.GetType() == k.Type &&
        (k.Plain == null || ResourceOf(item) == k.Plain);

    private static CraftResource? ResourceOf(Item item) =>
        item switch
        {
            BaseIngot i   => i.Resource,
            Board b       => b.Resource,
            BaseLeather l => l.Resource,
            _             => null
        };

    // What a deed holds, in words, for the "this deed holds" message.
    public static string Describe(Item item)
    {
        if (item == null)
        {
            return "nothing";
        }

        foreach (var g in _goods.Values)
        {
            if (IsExactly(item, g.Key))
            {
                return $"{item.Amount} {g.Name}";
            }
        }

        // "oak wood board" for a plain-class board carrying a coloured wood; a class that names its own material
        // ("dull copper ingot") is left as it is
        var name = Words(item.GetType().Name);
        var material = ResourceOf(item) is { } r && r != CraftResource.Iron && r != CraftResource.RegularWood &&
                       r != CraftResource.RegularLeather ? Words(r.ToString()) : "";
        return $"{item.Amount} {(material.Length > 0 && !name.Contains(material.Split(' ')[0]) ? material + " " : "")}{name}";
    }

    // ---- claims -----------------------------------------------------------------------------------------------------

    // A claim with everything about the item settled: which reward, how many, and for a top prize its grade and uses or
    // its skill and level. The label is kept with it. Null for a recipe this code does not have.
    public static ErrandClaim NewClaim(string part, string recipe, Func<int> dice100)
    {
        if (recipe == null || !_recipes.TryGetValue(recipe, out var r))
        {
            return null;
        }

        var c = new ErrandClaim { Part = part, Recipe = recipe, Amount = r.Sized ? StackSize : 1 };
        switch (recipe)
        {
            case "runic_hammer":
                (c.Arg1, c.Arg2) = ((int)HammerMetal, HammerUses);
                break;
            case "runic_sewing_kit":
                (c.Arg1, c.Arg2) = ((int)KitLeather, KitUses);
                break;
            case "power_scroll":
                {
                    // the game's own maker draws the skill; the level is drawn here from the two settings
                    var roll = dice100();
                    var steps = roll < Scroll120Percent ? 20 : roll < Scroll120Percent + Scroll115Percent ? 15 : 10;
                    var drawn = PowerScroll.CreateRandom(steps, steps);
                    (c.Arg1, c.Arg2) = ((int)drawn.Skill, 100 + steps);
                    drawn.Delete();
                    break;
                }
        }

        c.Label = r.Label(c);
        return c;
    }

    public static bool Knows(string recipe) => recipe != null && _recipes.ContainsKey(recipe);

    // Whether a good can be put in a commodity deed on this shard as it is set up now. Bottles and blank scrolls can
    // only where the rule set or avallone.deedBottlesAndScrolls allows it (the same rule Bottle.cs and BlankScroll.cs
    // apply); an order nobody could fill is never offered (Codex "Goods 3" N6). Orders already accepted are not touched.
    public static bool Deedable(Good good) =>
        good != null && (good.Key is not ("Bottle" or "BlankScroll") || Core.ML || AvalloneRules.DeedBottlesAndScrolls);

    public static Item Make(ErrandClaim claim) =>
        claim?.Recipe != null && _recipes.TryGetValue(claim.Recipe, out var r) ? r.Make(claim) : null;

    internal static IEnumerable<string> RecipeKeysForTests => _recipes.Keys;
    internal static void SetFaultForTests(string fault) => Fault = fault;
}
