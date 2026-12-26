using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Server.Avallone.AI;
using Server.Avallone.Townsfolk;
using Server.Mobiles;

namespace Server.Avallone.Errands;

// Supply runs (design: Projects/Avallone-Bandage-Run-Design.md in the wiki; decided by the owner in chat, 2026-12-17). A
// townsperson asks the traveller to carry a crate of named goods to a healer at a post in a dungeon their town looks
// after, or to a tradesperson in another town.
//
// It is a locked box errand with the route "supply": the same item class, the same row, the same hand-over (record,
// mark, take, confirm, pay). Different here: the brain picks the far end from its own route table, so the coin is fixed
// once the far end is known; the far end may be a person at a post, which is not a town; and the brain must say it knows
// these runs - for their sentences AND for their completion record - before one is offered, agreed or taken (Codex
// "Dungeon Healers 3" F01: an older brain sets such a record aside for good, and that stops every errand).
public partial class Errands
{
    public const string SupplyRoute = "supply";

    public static bool SupplyOffer { get; private set; }     // new supply runs; has effect only while Offer is on too
    private static bool _brainSupply;                        // the newest probe's answer said the brain knows supply runs
    public static int SupplyOneIn { get; private set; } = 2; // how often an ask is one, from a townsperson on a route
    public static int SupplyTownMin { get; private set; } = 300;
    public static int SupplyTownMax { get; private set; } = 600;
    private const string DefaultLevels = "600-900,800-1100,1000-1400,1300-1800";
    private static (int Min, int Max)[] _supplyLevels = ParseLevels(DefaultLevels);

    // The ledger's ingest has said it accepts a supply run's completion. Tests put their own here.
    public static Func<bool> SupplyLedger { get; set; } = () => AiLedger.ErrandsSupplyIngest;

    private static bool BrainKnowsSupply => _brainBox && _brainSupply && SupplyLedger();
    public static bool SupplyUsable => SupplyOffer && BrainKnowsSupply;

    public static int SupplyPostPerDay { get; private set; } = 1; // runs to a post a day, finished and still open together

    // How many runs to a post a character finished on which day. Not saved - after a restart another one is possible,
    // still inside the day's paid errands.
    private static readonly Dictionary<Guid, (string Day, int Count)> _postRuns = new();

    private static readonly Regex _plainCargo = new(@"^[a-z][a-z ]{1,39}\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static void ConfigureSupply()
    {
        SupplyOffer = ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyOffer", false);
        SupplyOneIn = Math.Max(1, ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyOneIn", 2));
        SupplyTownMin = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyTownMin", 300), 1, 20000);
        SupplyTownMax = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyTownMax", 600), SupplyTownMin, 20000);
        SupplyPostPerDay = Math.Max(0, ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyPostPerDay", 1));
        var levels = ServerConfiguration.GetOrUpdateSetting("avallone.errands.supplyPostLevels", DefaultLevels);
        if (ParseLevels(levels) is { } parsed)
        {
            _supplyLevels = parsed;
        }
        else
        {
            logger.Warning("Avallone errands: supplyPostLevels {Levels} is not a list like {Example}; the built-in pay is used", levels, DefaultLevels);
        }
    }

    // "600-900,800-1100": the pay for the first level, the second, and so on. Null when any part is not plain.
    internal static (int Min, int Max)[] ParseLevels(string text)
    {
        var parts = (text ?? "").Split(',', StringSplitOptions.TrimEntries);
        var levels = new (int, int)[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var ends = parts[i].Split('-');
            if (ends.Length != 2 || !int.TryParse(ends[0], out var min) || !int.TryParse(ends[1], out var max) ||
                min < 1 || max < min || max > 20000)
            {
                return null;
            }

            levels[i] = (min, max);
        }

        return levels;
    }

    internal static void SwitchSupply(bool on)
    {
        SupplyOffer = on;
        ServerConfiguration.SetSetting("avallone.errands.supplyOffer", on ? "true" : "false");
        Bump($"supply offer switched {(on ? "on" : "off")}");
    }

    internal static string DescribeSupply() =>
        $"supply runs: offer {(SupplyOffer ? "on" : "off")}; brain {(_brainSupply ? "knows them" : "does not say it knows them")}; " +
        $"records {(SupplyLedger() ? "accepted" : "not confirmed")}; one ask in {SupplyOneIn}; towns {SupplyTownMin} to {SupplyTownMax} gold; " +
        $"{SupplyPostPerDay} a day to a post; posts by level {string.Join(", ", Array.ConvertAll(_supplyLevels, l => $"{l.Min} to {l.Max}"))}; " +
        // Codex Dungeon Healers 6 (H6-N01): the rollback fence reads these - every character, not only rows in trouble.
        $"open runs (all characters) {SupplyRowsWhere(r => r.Open)}, unsettled {SupplyRowsWhere(r => r.Unsettled)}, " +
        $"completions waiting for the brain {AiLedger.SupplyQueued}";

    internal static int SupplyRowsWhere(Predicate<ErrandRow> which) => _rows.FindAll(r => IsSupply(r) && which(r)).Count;

    // No further run to a post today. Open ones count too, or three agreed before the first hand-over would all be paid.
    private static bool PostRunToday(Guid character)
    {
        var n = _postRuns.TryGetValue(character, out var ran) && ran.Day == Today() ? ran.Count : 0;
        foreach (var r in _rows)
        {
            if (r.Character == character && r.Open && IsSupply(r) && PostPersonAt(r.Receiver, r.ReceiverMap, r.ReceiverTown) != null)
            {
                n++;
            }
        }

        return n >= SupplyPostPerDay;
    }

    private static void NotePostRun(ErrandRow row, string day)
    {
        if (IsSupply(row) && PostPersonAt(row.Receiver, row.ReceiverMap, row.ReceiverTown) != null)
        {
            _postRuns[row.Character] = (day, (_postRuns.TryGetValue(row.Character, out var ran) && ran.Day == day ? ran.Count : 0) + 1);
        }
    }

    // Called where a new ask may be made. A run always pays what its offer said, so none once the paid errands are used up.
    private static bool SupplyRoll(Guid character) =>
        SupplyUsable && Used(character, Today()) < DailyAllowance && Dice(SupplyOneIn) == 0;

    // ---- people at a post -----------------------------------------------------------------------------------------

    // Exactly one holder of this id, seated, at a post of this name on this map - by the list of posts' own rule
    // (TownRoster.AddPost): in no town, and behind it a data-file entry that carries EVERY post fact.
    internal static BaseCreature PostPersonAt(Guid id, string map, string place)
    {
        BaseCreature found = null;
        var n = 0;
        foreach (var m in AiIdentity.Holders(id))
        {
            n++;
            found = m as BaseCreature;
        }

        if (n != 1 || found == null || found.Deleted || found.Map == null || found.Map == Map.Internal ||
            !Seats.TryGetSeat(found, out _) || !TownsfolkTalk.IsTownsperson(found))
        {
            return null;
        }

        var hasHome = found.Home != Point3D.Zero;
        var on = hasHome && found.HomeMap != null && found.HomeMap != Map.Internal ? found.HomeMap : found.Map;
        return on.Name == map && TownsfolkCensus.TownAt(on, hasHome ? found.Home : found.Location) == null &&
               AvalloneSpawns.PostListingOf(AvalloneSpawns.PostOf(found)) is { } post && post.Place == place
            ? found
            : null;
    }

    // Who an errand ends at. Only a supply run may end at a post; every other route keeps the town rule alone.
    internal static BaseCreature ReceiverAt(string route, Guid id, string map, string town) =>
        ResidentAt(id, map, town) ?? (route == SupplyRoute ? PostPersonAt(id, map, town) : null);

    // "in Britain", or "on the first level of Deceit" for a person at a post (the data file's own words).
    private static string Whereabouts(string route, Guid id, string map, string town) =>
        route == SupplyRoute && PostPersonAt(id, map, town) is { } at ? $"on {AvalloneSpawns.PostOf(at).Where}" : $"in {town}";

    // ---- the ask --------------------------------------------------------------------------------------------------

    private static bool SupplyProofOk(ErrandProof p, Guid character)
    {
        if (!SupplyUsable || p.Kind != "box" || p.Route != SupplyRoute || p.Digest is not { Length: 64 } ||
            p.Band is not ("near" or "far") || p.LineKey != null || p.ReceiverMap == null || p.ReceiverTown == null ||
            p.SenderMap == null || p.SenderTown == null || (p.SenderMap, p.SenderTown) == (p.ReceiverMap, p.ReceiverTown) ||
            p.Cargo == null || !_plainCargo.IsMatch(p.Cargo) || p.Sign != null && !_plainCargo.IsMatch(p.Sign) ||
            !Sayable(p.WaitLine) || !Sayable(p.ThanksLine) || Used(character, Today()) >= DailyAllowance)
        {
            return false;
        }

        var id = Parse(p.Receiver);
        return ResidentAt(id, p.ReceiverMap, p.ReceiverTown) != null ||
               PostPersonAt(id, p.ReceiverMap, p.ReceiverTown) != null && !PostRunToday(character);
    }

    // The shard asked for this kind, and the proof is whole: a run for a supply roll, a box for a box roll, never crossed.
    private static bool BoxFits(Turn turn, ErrandProof p, Guid character) =>
        p.Route == SupplyRoute ? turn.Supply && SupplyProofOk(p, character) : turn.Box != null && BoxProofOk(p, character);

    // The coin, fixed as the offer is made: by level for a post (the last level given stands for any deeper), else the town pay.
    private static BoxOrder SupplyOrder(ErrandProof p)
    {
        var (min, max) = (SupplyTownMin, SupplyTownMax);
        if (PostPersonAt(Parse(p.Receiver), p.ReceiverMap, p.ReceiverTown) is { } at)
        {
            var level = AvalloneSpawns.PostListingOf(AvalloneSpawns.PostOf(at)).Level;
            (min, max) = _supplyLevels[Math.Min(level, _supplyLevels.Length) - 1];
        }

        return new BoxOrder { Coin = min + Dice(max - min + 1) };
    }

    private static string SupplyOfferMessage(string sender, ErrandProof p, BoxOrder box)
    {
        var id = Parse(p.Receiver);
        var to = ReceiverAt(p.Route, id, p.ReceiverMap, p.ReceiverTown);
        return $"{sender} asks you to carry a crate of {p.Cargo} to {(to != null ? NameWithTrade(to) : "someone")} " +
               $"{Whereabouts(p.Route, id, p.ReceiverMap, p.ReceiverTown)}. It pays {box.Coin} gold on delivery. " +
               $"You have {Hours(BoxDeadlineSeconds)} of your own time in the world. Say yes or no.";
    }

    // ---- words for a row -----------------------------------------------------------------------------------------

    private static bool IsSupply(ErrandRow row) => row.Route == SupplyRoute;

    private static string BoxWord(ErrandRow row) => IsSupply(row) ? "crate" : "box";

    // "locked box", or "crate of clean bandages" - read from the crate's own name; nothing more is saved for it.
    private static string BoxLabel(ErrandRow row)
    {
        if (!IsSupply(row))
        {
            return "locked box";
        }

        var name = BoxOf(row)?.Name;
        var end = name?.IndexOf(" for ", StringComparison.Ordinal) ?? -1;
        return end > 2 && name.StartsWith("a crate of ", StringComparison.Ordinal) ? name[2..end] : "crate of supplies";
    }

    private static string RowWhereabouts(ErrandRow row) => Whereabouts(row.Route, row.Receiver, row.ReceiverMap, row.ReceiverTown);

    // ---- seams for tests ------------------------------------------------------------------------------------------
    internal static void SetSupplyForTests(bool offer, bool brain) => (SupplyOffer, _brainSupply) = (offer, brain);

    internal static void ResetSupplyForTests()
    {
        (SupplyOffer, _brainSupply, SupplyOneIn, SupplyTownMin, SupplyTownMax) = (false, false, 2, 300, 600);
        _supplyLevels = ParseLevels(DefaultLevels);
        _postRuns.Clear();
        SupplyPostPerDay = 1;
        SupplyLedger = () => AiLedger.ErrandsSupplyIngest;
    }
}
