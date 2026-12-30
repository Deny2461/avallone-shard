using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Server.Avallone.AI;

// Lower value = served first. Companions > face-to-face talk > enemy chatter > background work.
public enum AiPriority
{
    Companion = 0,
    Conversation = 1,
    Enemy = 2,
    Background = 3
}

public enum AiOutcome
{
    Ok,
    Disabled,    // kill switch is off
    BreakerOpen, // too many recent failures, not sending for a while
    QueueFull,   // no room, and nothing lower-priority to push out
    Busy,        // this NPC is already working on a reply for this subject
    Expired,     // waited in the queue past its deadline, never sent
    Evicted,     // pushed out of the queue by higher-priority work
    Timeout,     // sent, but no answer within the timeout
    Failed,      // sent, and the sidecar/model returned an error
    Quiet        // inside the daily quiet window (another scheduled job's run) - not a failure
}

// Phase 5b. Town = the NPC's region name (brain accepts real towns only); Pt = played seconds; Mode = news | follow | greet;
// Roster = current player-character names for the brain's reply check only (never put in a prompt).
// About: mode "about" only - the AI id of the player the line named ("" when that player has no AI identity yet).
public sealed record RumourAsk(
    string Town, long Pt, string Mode, string Follow, string[] Exclude, RumourRosterEntry[] Roster, string About = "",
    string[] Recent = null,  // heard in the last avallone.rumours.recentBlockMinutes: never retold on "what news"
    bool Ambiguous = false,  // "about" only: the line named two people, or a first name several share - ask which one
    // 5c-2 2c (design M7.6): "greet" sent WITHOUT the shard's 1-in-4 roll - the brain makes the one draw (it knows the
    // NPC's mood). False = the shard rolled (avallone.rumours.greetInBrain false, e.g. paired with a pre-2c brain).
    bool GreetUnrolled = false
);

public sealed record RumourRosterEntry(string Id, string Name);

// Stage 2 repair, decision 9 (the owner, chat, 2026-11-17): on an ordinary townsfolk turn, the speaking player's own name and
// every player name the gossip roster knows, so the brain can keep an off-stage relative from sharing a player's name.
// For the brain's name checks only - never put in a prompt. Null on every other request (left off the wire).
public sealed record NameCheckAsk(string Player, string[] Roster);

// Phase 5c: a named NPC's request - its key, the household's day, the speaker's name (summaries scrub it) and, for a
// summary, the roster of real player names to scrub.
// 5c-2 2a: Pt / Mpt = the played clock and the memory clock at this request (or, for a summary, at the end of the
// visit); Mpt < 0 = no memory clock (an old shard): the brain then uses the 5c-1 recall.
public sealed record NamedAsk(string Key, string Today, string Speaker, RumourRosterEntry[] Roster, long Pt = 0, double Mpt = -1);

// 5c-2 2b (relationship dials): what the NPC can see of this player right now - karma (trust), fame (respect) - and the
// ambience around the NPC: game hour and moon phase ("now", never a clock events age by - Codex 2b review), its rumour town.
public sealed record StandingAsk(int Karma, int Fame, int Hour, string Moon, string Town, long Pt, double Mpt, string Likes)
{
    // Codex 2b code review F1: the shard epoch this standing belongs to; the brain reads the ledger only if it reconciled.
    public long Epoch { get; init; }
}

// Profession build 1 (Profession.For): the character's own learned skills of 30.0 and up, in tenths, under the game's
// skill names, and whether the character is a woman. The brain's trades.json decides what is a trade and what is said.
// Dungeon healers, piece 1 (AvalloneSpawns.PostAskFor): a townsperson at a post - where it is in words that code owns
// ("the third level of Deceit"), the town the person comes from, and a fixed past; the last two may be null.
// Home and Story are left off the wire when null (Codex Dungeon Healers 2, note 3).
public sealed record PostAsk(
    string Where,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string Home,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string Story,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string Company = null // who shares the place with them, in a few plain words (the owner, chat, 2026-12-14)
);

// Phase 6 step 1 (Townsfolk/Residents.cs): an ordinary resident's own note - who they are, in words we wrote and the owner
// approved. Set only while avallone.residents.notes is on; null = not sent.
public sealed record ResidentAsk(string Note);

public sealed record ProfessionAsk(System.Collections.Generic.Dictionary<string, int> Skills, bool Female);

// Rumour step, Part A (a player corrects a story about themselves; Rumours/Corrections.cs).
// CorrectionAsk rides on the ONE request that uses up a correction ticket: the story the NPC just told this player, its
// deed kind, the details that kind shows (empty = a murder or a death: the tale stands), the played clock, and the
// roster of real player names for the brain's own check of its lines (never put in a prompt).
public sealed record CorrectionAsk(string Story, string Type, string[] Fields, long Pt, RumourRosterEntry[] Roster);

// On a reply that really told exactly one story about the player it was said to: that story's id and deed kind.
public sealed record CorrectableStory(string Id, string Type);

// The brain's CANDIDATE correction and the line that accepts it. The ordinary reply text stays the neutral line; this
// is spoken instead only after the shard has checked everything again and the record is in its saved outbox.
public sealed record CorrectionOffer(string Story, int? Count, string Thing, string Place, string Accept);

// What the brain offered: the one sentinel (or empty), whose character id, the descriptor if they are gone, rumour ids.
// Step 2e (design §8.1): Delivered = the stories whose full telling is IN the reply's words (never a teaser or a
// follow-up thread mark), each with its suppression key and town. Recorded as rumour_heard only after the line is said.
// Step 2e D1 (Codex code R1-2): Handoff = the brain's own verdict, made while it still saw the WHOLE offer, that this
// reply's one made-up story may be handed to a companion exchange. The shard never infers it from what was told.
public sealed record RumourInfo(
    string Sentinel, string CharId, string Descriptor, string[] Ids, string Mode, RumourDelivered[] Delivered = null,
    RumourHandoff Handoff = null
);

public sealed record RumourHandoff(string Story, string Source);

public sealed record RumourDelivered(string Story, string Hk, string Town);

// Stage A2: one step of a spoken exchange between two AI characters (Exchange.cs). Public facts only - who speaks, to
// whom, and what was said aloud so far (oldest first; the newest line is always the addressee's). TrustBand: a companion
// speaker's coarse band toward the player beside her (wary / warming / trusting / devoted), used in HER prompt only.
// Roster: real player names, for the brain's reply check only (never put in a prompt).
public sealed record ExchangeVoice(string Kind, string Name, string Title);

// Stage A3: a READ request for the brain's acquaintance reader - "have these two traded lines before?". The shard epoch
// (the brain answers only once this start has reconciled), the memory clock now, and the other speaker's id. Never text.
// In a PartyAsk the other id rides on each companion instead (OtherId stays null).
public sealed record KnownAsk(
    long Epoch, double Mpt, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string OtherId = null
);

public sealed record ExchangeLine(string Who, string Text);

public sealed record ExchangeAsk(
    string Id, int Step, ExchangeVoice Speaker, ExchangeVoice Addressee, string TrustBand, ExchangeLine[] Transcript, string[] Roster,
    bool Last = false,  // this step is the exchange's closing line (its length is drawn per exchange)
    // Stage A3: null = the NPC-memory switch is off (no read is made); then it is left out of the request entirely
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] KnownAsk Known = null,
    // Rumour step C1: set only on a companion's one-line REACTION (0..5 = which fixed sort of remark the NPC was asked to
    // make to her). Such a step carries an EMPTY transcript: nothing the NPC said is sent. Null = an ordinary step; the
    // field is then left out, so an older brain sees exactly the request it always saw.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? React = null,
    // Step 2e D1: set only when the exchange's subject is a made-up story the townsperson just told - a typed id the brain
    // resolves to the story's STORED text (the first transcript line is then a placeholder the brain replaces). Null =
    // left out, so an older brain sees exactly the request it always saw.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExchangeStory Story = null,
    // Routines (2026-12-27): set only on an exchange between two townsfolk started by a resident's day - where they are
    // and what each is doing, in the plain words of Data/Avallone/routines.json. Null = left out, so an older brain sees
    // exactly the request it always saw.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExchangeScene Scene = null,
    // Town chatter, step 2 (2026-12-30): set only on a townsperson's ONE line to a player who has stopped to watch it at
    // its work. Such a step carries an EMPTY transcript and no addressee. Null = left out, so an older brain sees exactly
    // the request it always saw.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ExchangeAside Aside = null
);

// Where the speaker is, what it is doing, and what it was just seen to do (Did, an act) or heard to call out (Called) -
// all plain words from Data/Avallone/town-acts.json. One of Did and Called is set.
public sealed record ExchangeAside(
    string Place, string Doing,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Did,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Called
);

// Town chatter, step 2: rides on a player's conversation turn with a townsperson that this player has just watched at
// its work (Townsfolk/TownChatter.AskFor). Doing, Did and Called as above; Said = the one line it then said to the
// player, if it did. Null = not sent.
public sealed record ChatterAsk(
    string Doing,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Did,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Called,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string Said
);

// Me = what the step's speaker is doing, Other = what the one it answers is doing.
public sealed record ExchangeScene(string Place, string Me, string Other);

public sealed record ExchangeStory(string Id, string Source, long Pt, string Town);

// One line of a conversation, oldest first. Speaker is "player" or "npc".
public readonly record struct AiLine(string Speaker, string Text);

public sealed record AiRequest(
    Guid NpcId,
    Guid SubjectId,
    string Persona,
    string Utterance,
    AiPriority Priority
)
{
    public Guid RequestId { get; } = Guid.NewGuid();

    // "plan" = a wanderer choosing its next goal alone (brain /v1/npc/plan); "summarize" = a named NPC's visit notes;
    // "exchange" = one step of an exchange between two AI characters (/v1/npc/exchange); null = conversation (/v1/npc/respond).
    public string Mode { get; init; }

    // Names a persona file in the sidecar (brain/personas/<key>.txt). When set, Persona may be null.
    public string PersonaKey { get; init; }

    // Fills a template persona (brain/personas/townsfolk.md): name, role, town, trade. Plain short words only.
    public System.Collections.Generic.Dictionary<string, string> PersonaVars { get; init; }

    // Recent lines between this NPC and this subject, oldest first.
    public AiLine[] History { get; init; } = [];

    // Facts the server owns and the model should know right now (who is speaking, trust, recent events).
    public string Situation { get; init; }

    // Actions the model may pick from this turn; null or empty means talk only. The NPC re-validates the
    // pick before doing anything - the model choosing an action is a request, never permission.
    public string[] Actions { get; init; }

    // Phase 4b: each of this companion's secrets for this character - id, tier, state (closed/open/pending/revealed).
    // Never text; the brain holds that. Null for everyone else.
    public sealed record SecretOffer(string Id, int Tier, string State);

    public SecretOffer[] Secrets { get; init; }

    // Phase 4b stage 2: the shard has approved this one secret; the brain may now put its text in the prompt.
    public string RevealSecretId { get; init; }

    // Longer than the gateway default for a reveal (a few sentences, not one line).
    public TimeSpan? Timeout { get; init; }

    // Phase 5b: may this line carry live town gossip, and what the brain needs to pick and check it. Null = no.
    public RumourAsk Rumours { get; init; }

    // Phase 5c: set only for a named NPC (memory + familiarity); null keeps today's behaviour.
    public NamedAsk Named { get; init; }

    // 5c-2 2b: set on conversation requests to dial-eligible NPCs (Relations.Standing); null = no dials.
    public StandingAsk Standing { get; init; }
    // Stage A1 (2026-11-09): who travels with the player, as the NPC can see them (TravelParty.For); null = nobody.
    public TravelParty.PartyAsk Party { get; init; }

    // Stage A2: set only on an exchange step (Mode "exchange"); everything private above stays unset on such a request.
    public ExchangeAsk Exchange { get; init; }

    // Rumour step C3: what the game shows falling where this NPC stands - "dry", "rain" or "snow" (RealWeather.Word);
    // null = unknown. The brain uses it only with its real_weather setting on; an older brain ignores the field.
    public string Falling { get; init; }

    // Rumour step, Part A: set only on the one line that uses up a correction ticket; null = the request is unchanged.
    public CorrectionAsk Correction { get; init; }

    // Stage 2 repair, decision 9: set only on an ordinary townsfolk turn (TownsfolkTalk.NameCheckFor); null = not sent.
    public NameCheckAsk NameCheck { get; init; }

    // Errands build 1 (design v5 3.3; v6 12.3): set only on a townsfolk turn that may carry an ask, or one fixed
    // instruction that holds no detail of any errand - "closed" or "pointer" (Errands.BeforeTurnAsync). null = not sent.
    public object Errand { get; init; }

    // Profession build 1: set only on an ordinary townsfolk turn while avallone.ai.profession is on; null = not sent.
    public ProfessionAsk Profession { get; init; }

    // Dungeon healers, piece 1: set only for a townsperson whose spawner entry carries a post; null = not sent.
    public PostAsk Post { get; init; }

    // Phase 6 step 1: set only for one of the residents while avallone.residents.notes is on; null = not sent.
    public ResidentAsk Resident { get; init; }

    // Town chatter, step 2: set only for a townsperson this player has just watched at its work; null = not sent.
    public ChatterAsk Chatter { get; init; }

    // One conversation lease per NPC + subject: a second request while one is pending is refused.
    public string LeaseKey => $"{NpcId:N}:{SubjectId:N}";
}

public readonly record struct AiReply(AiOutcome Outcome, string Text, string Model, long ElapsedMs, string Error)
{
    public bool Ok => Outcome == AiOutcome.Ok;

    // The action the model picked from AiRequest.Actions ("none" if it picked nothing or none were offered).
    public string Action { get; init; }

    // Phase 5b: set when gossip was offered for this reply (the sentinel to fill, whose it is, which rumours).
    public RumourInfo Rumour { get; init; }

    // 5c-2 2a: the named NPC's memory card ids offered in this reply (ids only); recorded once it is really said.
    public string[] MemoryCards { get; init; }

    // 5c-2 2b (B4): "hateful_language" when the player's line tripped the narrow slur list (category only, no text).
    public string Conduct { get; init; }
    // Stage A1 (Codex A1-3): "decency" when the brain answered with a fixed decency line; null for an ordinary reply.
    // Stage A2: "shop" when the brain added a how-to-trade line; "exchange" on an exchange step.
    public string Kind { get; init; }

    // Stage A3 step 2: on an exchange step, the brain's CANDIDATE subjects for the lines said so far plus this one.
    // null = no classification offered; empty = classified, nothing matched. Kept only if the line is really spoken.
    public string[] Topics { get; init; }

    // Rumour step C1: on a reply that had gossip in its prompt, 0..5 = the fixed sort of remark the brain had asked this
    // NPC to make to the companion (chosen before the reply was written). Null = none. Never any text.
    public int? ReactSort { get; init; }

    // Rumour step, Part A: see CorrectableStory / CorrectionOffer. Both null on every ordinary reply and from an older brain.
    public CorrectableStory Correctable { get; init; }
    public CorrectionOffer Correction { get; init; }

    // Errands build 1: the ask proof from the brain's fixed code, riding beside an ordinary reply. The model was told
    // nothing of it. Null on every other reply and from an older brain. The shard checks it all again (Errands.AfterReply).
    public Server.Avallone.Errands.ErrandProof Errand { get; init; }

    public static AiReply Success(string text, string model) => new(AiOutcome.Ok, text, model, 0, null);

    public static AiReply Fail(AiOutcome outcome, string error = null) => new(outcome, null, null, 0, error);
}

// The only thing NPC code talks to. Phase 0-1 use the sidecar; a direct-Ollama client (or a test fake)
// can be swapped in without touching NPC code.
// Implementations must not touch game state: they may run off the game thread.
public interface IAiNpcClient
{
    string Name { get; }

    Task<AiReply> SendAsync(AiRequest request, TimeSpan budget, CancellationToken token);

    // Ask the backend to load the model now, so the next real request is fast.
    Task WarmAsync(CancellationToken token);
}
