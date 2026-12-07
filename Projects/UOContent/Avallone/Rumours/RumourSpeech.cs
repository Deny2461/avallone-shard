using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Server.Avallone.AI;
using Server.Logging;
using Server.Mobiles;

namespace Server.Avallone.Rumours;

// Phase 5b (design v2 after Codex, 2026-10-29): townsfolk and Mirabel speak the live rumours.
// The shard decides WHEN gossip may come up and fills in WHO; the brain picks WHAT from the town's live rumours.
// - A rumour block is asked for only on a news question, a follow-up to gossip just told, or (unprompted, the owner decision 2)
//   a greeting / first line - at most once per NPC per real hour, and never a rumour this player heard in the last 2 hours.
//   CHANGED 2026-11-02 (the owner, chat: ->): unprompted
//   gossip only on a real greeting or idle small talk (never any first line, never with a question or request), only
//   about 1 in 4 of those (avallone.rumours.greetPercent), and never from an NPC that does not know them yet (brain:
//   dials familiarity, holds_gossip). Asked-for news is unchanged.
// - The town comes from the NPC's own named region (Mirabel is pinned to Britain); the brain only accepts real town names.
// - The reply carries ONE random sentinel for ONE person; it is replaced here with that character's CURRENT name, or the
//   deed's descriptor if the character is gone. Anything else in sentinel brackets -> the line is not spoken.
// - History never keeps gossip text: the NPC's line is stored as Marker, and the rumour id is kept for a follow-up.
public static class RumourSpeech
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(RumourSpeech));

    public const string Marker = "[shared a piece of town gossip]";
    private const char Open = '⟦';
    private const char Close = '⟧';

    // Levers (settings; a shard restart applies them): how often one NPC may volunteer gossip, and how long a story
    // counts as "heard" by a player (never volunteered again, and damped for "what news", in that window).
    private static TimeSpan NpcUnpromptedGap = TimeSpan.FromHours(1);
    private static TimeSpan PlayerHeardGap = TimeSpan.FromHours(2);
    private static TimeSpan RecentBlock = TimeSpan.FromMinutes(10);   // just heard: never retold on "what news"
    private static readonly TimeSpan RosterAge = TimeSpan.FromSeconds(60);
    private const int RosterMax = 500;

    private static readonly Regex News = new(
        @"\b(news|tidings|gossip|rumou?rs?|what'?s new|anything new|(hear|heard)\s+(any|aught|tell|anything))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // A line that carries on the gossip just told: "tell me more", "really?", "who was it?", "what happened?"... Anything
    // else is an ordinary turn, the thread ends, and the NPC's real reply stays in its history (dev play test 3).
    private static readonly Regex FollowUp = new(
        // 2026-11-02 (greeting teases): "no", "no, what happened?", "tell me", "what about them?" take the bait.
        @"^\W*((no|nope|nah|not yet|i have not|i haven'?t|i did not|i didn'?t)\b\W*)?" +
        @"(no|nope|nah|not yet|i have not|i haven'?t|tell me|what about (them|it|that one)|what of (them|it)|what'?s that|" +
        @"what talk|what tale|what are they saying|tell me more|more|go on|do tell|and( then)?|then what|what (happened|else|then|next|did (they|that one) do)|" +
        @"who( was it| did it| was that| is that| told you)?|how( so| did (they|that one)| come)?|why|when|where|" +
        @"really|truly|seriously|is (that|it) true|true|no way|wow|oh|huh|indeed|surely|you don'?t say|is that so)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex Greeting = new(
        @"^\s*(hail|hello|hi|hey|greetings|well met|good\s+(morning|day|evening|afternoon|morrow)|ho)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // Idle small talk that may open gossip like a greeting (2026-11-02).
    private static readonly Regex Idle = new(
        @"^\W*(how are you|how fare you|how goes it|how do you do|how('?s| is) (it going|business|trade|life|the day)|" +
        @"(nice|fine|lovely|good) (day|weather|morning|evening)|good to see you)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // A question or request anywhere in the line: gossip is never tacked onto it (2026-11-02).
    private static readonly Regex Request = new(
        @"\b(buy|sell|train|teach|bank|balance|withdraw|deposit|vendor|stable|claim|repair|heal|cure|resurrect|price|cost|" +
        @"like|want|need|have you|do you|can you|could you|would you|will you|where|show me|give me|help|" +
        // Codex 2b code review (optional): "Hello, why is the sky blue?" is a question, not small talk
        @"why|what|who|when|which|how (much|many|far|long|old|do|does|did|can|could|would|should))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    public static int GreetPercent { get; private set; } = 25;
    // 5c-2 2c (design M7.6): true = the brain makes the one greeting draw (by mood); false = the shard rolls as before
    // (keep false only when running with a pre-2c brain - it does not draw, so every greeting would tease).
    public static bool GreetInBrain { get; private set; } = true;
    internal static Func<int> GreetRoll = () => Utility.Random(100);
    // The line after a greeting tease takes the hint whatever its wording (TakesTheBait). false = the list-only rule
    // from before 2026-11-26.
    public static bool TeaseFollow { get; private set; } = true;

    private static readonly Dictionary<Serial, DateTime> _npcUnprompted = new();
    private static readonly Dictionary<(Serial Player, string Id), DateTime> _heard = new();
    private static RumourRosterEntry[] _roster = [];
    private static DateTime _rosterAt;

    public static bool Enabled { get; private set; }

    // Step 2e (design §8.1/§8.9): record a rumour_heard row for each story really spoken to a player. Off = the shard's
    // short-term memory only, as before. Rows are written only to a brain that has confirmed it accepts the kind.
    public static bool HeardLog { get; private set; }

    private static readonly Regex HeardKey = new(
        @"^(?:s:[1-9][0-9]{0,11}-[1-9][0-9]{0,11}@[0-9a-f]{16}|mk:[0-9a-f]{8})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex HeardTown = new(@"^[A-Za-z][A-Za-z' ]{0,29}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static void Configure()
    {
        Enabled = ServerConfiguration.GetOrUpdateSetting("avallone.rumours.speak", true);
        HeardLog = ServerConfiguration.GetOrUpdateSetting("avallone.rumours.heardLog", true);
        NpcUnpromptedGap = TimeSpan.FromMinutes(
            Math.Max(1, ServerConfiguration.GetOrUpdateSetting("avallone.rumours.unpromptedGapMinutes", 60))
        );
        PlayerHeardGap = TimeSpan.FromMinutes(
            Math.Max(1, ServerConfiguration.GetOrUpdateSetting("avallone.rumours.heardGapMinutes", 120))
        );
        RecentBlock = TimeSpan.FromMinutes(
            Math.Max(0, ServerConfiguration.GetOrUpdateSetting("avallone.rumours.recentBlockMinutes", 10))
        );
        GreetPercent = Math.Clamp(ServerConfiguration.GetOrUpdateSetting("avallone.rumours.greetPercent", 25), 0, 100);
        GreetInBrain = ServerConfiguration.GetOrUpdateSetting("avallone.rumours.greetInBrain", true);
        TeaseFollow = ServerConfiguration.GetOrUpdateSetting("avallone.rumours.teaseFollow", true);
    }

    internal static void SetGreetInBrainForTests(bool on) => GreetInBrain = on;
    internal static void SetTeaseFollowForTests(bool on) => TeaseFollow = on;

    public static void SetEnabled(bool on)
    {
        Enabled = on;
        ServerConfiguration.SetSetting("avallone.rumours.speak", on ? "true" : "false");
    }

    // Tests only: switch without touching the saved settings, and forget all caps.
    public static void ResetForTests(bool enabled)
    {
        Enabled = enabled;
        HeardLog = enabled;    // Step 2e: the recording switch follows the test's speaking switch
        GreetRoll = () => 0;   // tests: the 1-in-4 roll always passes unless a test says otherwise
        GreetInBrain = false;  // tests: the shard-side roll, unless a test says otherwise
        TeaseFollow = true;
        _npcUnprompted.Clear();
        _heard.Clear();
        _rosterAt = default;
    }

    public static bool IsNews(string text) => !string.IsNullOrEmpty(text) && News.IsMatch(text);

    public static bool IsAboutMe(string text) => TalksAboutMe(text) && Inquiry.IsMatch(text) && !IsStopTalk(text);

    // A line that speaks of what is said about the speaker - a request, an order or a remark; Ask decides which.
    internal static bool TalksAboutMe(string text) => !string.IsNullOrWhiteSpace(text) && AboutMe.IsMatch(text);

    // Codex code R9 (third round on this routing - the approach changed from word lists and gaps to sentence SHAPE):
    // an order comes at the START of a sentence or clause; a request to hear OPENS like a question or an ask. Both are
    // judged at a clause start (line start, or after . ! ? ; : , or a dash), after optional fillers ("please", "just",
    // "now", "oh", "look", "hey", "I beg you" ...). A vocative is its own clause: "Mady, what have you heard about me".
    private const string ClauseStart = @"(?:^|[.!?;:,]|\s[-–—]+)\s*" +
        @"(?:(?:please|just|now|so|and|but|oh|ah|well|look|listen|hey|friend|i said|i beg you)\W+)*";

    private const string Apos = @"['’]";

    // A request to hear: a question mark anywhere, or an ask-shaped opening - question words, "can/could/would/will you",
    // "please tell me", negative questions ("don't you ...", "have you never ...", "haven't you ..."). Codex R9-1: the
    // polite asks without a question mark.
    private static readonly Regex Inquiry = new(
        @"\?|" + ClauseStart + @"(?:what|what" + Apos + @"?s|whats|have|has|had|any|anything|did|do|does|is|are|am|was|" +
        @"were|who|how|tell me|heard|hear|know|got|pray|is there|i wonder|i" + Apos + @"?d like to know|i want to know|" +
        @"can you|could you|would you|will you|won" + Apos + @"?t you|may i|might i|don" + Apos + @"?t you|do you not|" +
        @"haven" + Apos + @"?t you|hasn" + Apos + @"?t|didn" + Apos + @"?t you|isn" + Apos + @"?t|aren" + Apos + @"?t)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // Codex code R7 finding 1: "Don't talk about me" / "Stop talking about me" / "Please say nothing about me" asked for
    // SILENCE, and plain telling then said their deed. A request to stop or not to gossip always wins: the line is an
    // ordinary turn, never a gossip request - for the speaker and for a named player alike.
    public static bool IsStopTalk(string text) =>
        !string.IsNullOrWhiteSpace(text) && (StopTalk.IsMatch(text) || Halt.IsMatch(text));

    // Codex code R10: a POLITE request to stop ("Could you stop talking about me?", "Would you mind not talking about me?")
    // has its order mid-sentence. The deliberate bias from here on: when in doubt, SILENCE - a missed ask costs an ordinary
    // reply, a missed stop tells the very gossip they asked to stop. So, ANYWHERE in the line:
    // - stop / quit / cease + the closed modifiers + a speech word or gossip noun ("... could you stop talking ...");
    // - "you (please) not/never" + speech ("Could you please not talk about me?");
    // - mind / try / remember / promise / swear + (to) not/never + speech ("Would you mind not talking about me?").
    // "don't" / "never" alone stay clause-start only (R9: "Have you never heard any gossip about me?" is a question).
    private static readonly Regex Halt = new(
        @"\b(?:stop|quit|cease)" + Modifiers + @"\s+" + Speech + @"\b" +
        @"|\byou\s+(?:please\s+|kindly\s+|just\s+)?(?:not|never)" + Modifiers + @"\s+" + Speech + @"\b" +
        @"|\b(?:mind|try|remember|promise|swear)\s+(?:to\s+)?(?:not|never)(?:\s+to)?" + Modifiers + @"\s+" + Speech + @"\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private const string Modifiers = @"(?:\s+you(?:\s+dare)?)?(?:\s+(?:ever|again|even|keep|go|all|this|that|these|those|" +
        @"the|any|more|of|your|such|so|much|bother|be|a|it|with))*";

    private const string Speech = @"(?:talk|speak|say|tell|gossip|spread|mention|repeat|blab|whisper|chatter|natter|prattl|" +
        @"rumou?r|stor(?:y|ies)|tales?)\w*";

    // An ORDER at a clause start: don't / do not / never / stop / quit / cease / no more, then only a CLOSED list of
    // modifiers ("you", "you dare", ever, again, keep, go, all, this, the, any, more, of, your, so, much, bother, be ...),
    // then a speech word or gossip noun. Codex R8: "Don't EVER talk", "Stop ALL THIS gossip", "Don't KEEP talking". Codex
    // R9-2: a negative QUESTION is not an order - "Have you never heard any gossip" ("never" is mid-clause), "Don't you
    // HAVE gossip" ("have" is not a modifier). Plus the fixed orders: say/tell/speak nothing, not a word, enough about
    // me/that, keep (it) quiet/mum/silent/to yourself/between us, leave me out, hush, shut up.
    private static readonly Regex StopTalk = new(
        ClauseStart + @"(?:(?:don" + Apos + @"?t|dont|do not|never|stop|quit|cease|no more)" + Modifiers + @"\s+" + Speech +
        @"|(?:say|tell|speak)\s+nothing|not\s+(?:a\s+)?(?:single\s+)?word|enough\s+(?:about|of)\s+(?:me|that)" +
        @"|keep\s+(?:it\s+|that\s+|this\s+)?(?:quiet|mum|silent|to yourself|between us)|leave\s+me\s+out|hush|shut\s+up)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // Step 2e (the owner, chat, 2026-11-13): the speaker asking what is said of THEM. A talk word, then within the
    // same sentence; or "my reputation"; or "am I known/famous". "Do you know me?" alone stays an ordinary question (her
    // own memory of them answers it), and "about yourself" is about the NPC.
    private static readonly Regex AboutMe = new(
        @"\b(heard|hear|hearing|say|says|said|saying|talk|talking|told|rumou?rs?|news|tidings|tales?|stor(y|ies)|word|" +
        @"gossip|whisper\w*|know|known)\b[^.?!]{0,40}?\b(about|of|regarding|concerning)\s+(me|myself)\b" +
        @"|\bmy (reputation|renown|fame|deeds)\b|\b(am i|i['’]?m) (well[- ]known|known|famous|infamous|notorious)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    public static bool IsGreeting(string text) => !string.IsNullOrEmpty(text) && Greeting.IsMatch(text);

    // A line that may open unprompted gossip: a greeting or idle small talk, with no question or request in it.
    public static bool IsSmallTalkOpening(string text) =>
        !string.IsNullOrWhiteSpace(text) && (Greeting.IsMatch(text) || Idle.IsMatch(text)) && !Request.IsMatch(text);

    // A hint taken (the owner, chat, 2026-11-26). On live, 5 of 11
    // answered teases were lines the follow-up list did not know ("What do they say?", "what is the tale?") - the model
    // then answered an ordinary turn and made gossip up. So the line straight after a greeting tease takes the hint
    // WHATEVER its wording, unless it declines, asks for silence, says they have heard it, or is plainly other business
    // (trade, directions, work, a bare greeting, small talk). The deliberate bias: when in doubt the hinted tale is
    // told - a tale nobody asked for costs one line of gossip, a tale withheld is the fault that was reported.
    internal const int BaitMaxWords = 14;
    public static readonly TimeSpan TeaseWindow = TimeSpan.FromMinutes(3);   // a later line is no longer an answer to it

    private static readonly Regex OtherBusiness = new(
        @"\b(buy|sell|purchase|train|teach|bank|balance|withdraw|deposit|vendor|stable|claim|repair|heal|cure|resurrect|" +
        @"price|cost|how much|wares|work|job|errand|task|where (is|are|can|do|does|might|could|would|should)|which way|" +
        @"how do i|looking for|directions?|" +
        // goods business (Codex "Goods 3" N4): "I have the deed", "Here are the ingots", "I brought the goods"
        @"deeds?|goods|ingots?|boards?|(the|your|my|an) order|i('?ve| have)? brought|here (is|are))\b" +
        @"|^\W*(bye|good ?bye|farewell|fare well|good night|i must (go|be off|leave)|i have to (go|leave)|safe travels|" +
        @"see (you|ya)|until next time)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // The WHOLE line says they know the tale already ("Yes, I have.", "I heard it"). Longer lines are not judged.
    private static readonly Regex HeardIt = new(
        @"^\W*((yes|aye|yea|yeah|yep)\b\W*)?(i (have|did)|i( already)? know( it| that| of it)?( already)?|" +
        @"i('?ve| have)?( already)? heard( it| that| of it)?( already| before)?|heard (it|that)( already| before)?|" +
        @"already heard( it| that)?|old news)\W*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // Codex "Goods 3" N4: refusals the older lists miss. A "no" that goes on to thanks ("No, thanks.", "Nope, thank
    // you") declines; a bare "No" and "No, what happened?" still take the hint (the tease may have asked "have you
    // heard?"). A whole line that is only "Enough." / "Stop" / "Please be quiet" declines, as do "leave me alone",
    // "I will pass" and "I do not want to hear it" anywhere.
    private static readonly Regex NoToTheHint = new(
        @"^\W*(no|nope|nah|nay)\W+(thanks?|thank you|ta)\b" +
        @"|\b(leave me (alone|be)|be (quiet|silent)|i (will|shall|'ll) pass|i (don'?t|do not|dont) (want|wish|care) to (hear|know))\b" +
        @"|^\W*(please\W+)?(enough|stop|quiet|silence|hush)(\W+(it|that|now|please))?\W*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    public static bool TakesTheBait(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        text = Plain(text);
        var words = text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words > BaitMaxWords || Decline.IsMatch(text) || NoToTheHint.IsMatch(text) || IsStopTalk(text) ||
            OtherBusiness.IsMatch(text) || HeardIt.IsMatch(text) || Idle.IsMatch(text))
        {
            return false;
        }

        // a bare greeting ("Hail Itzak") is not an answer; "Ho, what?" and "hey, what do they say" are
        return !(Greeting.IsMatch(text) && words <= 3 && text.IndexOf('?') < 0);
    }

    // What the reply just said was a greeting tease about: null = it was no tease; "" = a tease that named nobody;
    // else the character id of the person hinted at (the listener's own id when the talk is about them).
    public static string TeaseOf(AiReply reply) =>
        reply.Rumour is { Mode: "greet", Ids.Length: > 0 } r ? r.CharId ?? "" : null;

    // A typed curly apostrophe is an apostrophe.
    private static string Plain(string text) => text?.Replace('\u2019', '\'').Replace('\u2018', '\'');

    // The speaker has turned the gossip down or says they know it already: "No, thanks.", "Nope, thank you", "I'll
    // pass", "Old news", "I've heard it". Such a line never carries a tale on and is never a request for news (Codex
    // "Goods 4" G4-N1: these were kept from taking a hint but the later branches of Ask still told the tale). A bare
    // "No" and "No, what happened?" are not refusals.
    public static bool Refuses(string text) =>
        !string.IsNullOrWhiteSpace(text) && Plain(text) is var t &&
        (Decline.IsMatch(t) || NoToTheHint.IsMatch(t) || HeardIt.IsMatch(t));

    // Short and follow-up shaped (at most 8 words), and not a refusal.
    public static bool IsFollowUp(string text) =>
        !string.IsNullOrWhiteSpace(text) && text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length <= 8 &&
        FollowUp.IsMatch(Plain(text)) && !Refuses(text);

    // Codex 2b code review (optional): "No thanks, keep it to yourself" declines a tease - it must not reveal the tale.
    private static readonly Regex Decline = new(
        @"\b(no thanks?|thanks,? but|keep it|not interested|never ?mind|don'?t (care|want|tell)|do not (care|want|tell)|" +
        @"rather not|spare me|i'?ll pass|no need|not now|another time)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // The NPC's own named region ("Britain", "Ocllo" ...), as its persona already uses. The brain accepts only real towns.
    public static string TownOf(Mobile npc)
    {
        var region = npc?.Region;
        while (region != null && string.IsNullOrEmpty(region.Name))
        {
            region = region.Parent;
        }

        return region?.Name;
    }

    // Null = no rumour block for this line: the prompt is exactly today's. `teaseAbout` (TeaseOf): not null when this
    // NPC's last reply to this player was a greeting tease, said within TeaseWindow.
    public static RumourAsk Ask(Mobile npc, Mobile from, string text, bool firstLine, string followId, string town,
        string teaseAbout = null)
    {
        if (!Enabled || npc == null || from is not PlayerMobile || string.IsNullOrEmpty(town))
        {
            return null;
        }

        string mode = null;
        var named = NamedIn(text, out var ambiguous);
        var about = named?.Id ?? "";
        if (IsStopTalk(text))
        {   // Codex code R7 finding 1: asked for silence - an ordinary turn (no rumour block at all)
            return null;
        }

        // The hint taken: the hinted tale is told (a follow-up), ahead of every other reading of the line.
        var bait = TeaseFollow && teaseAbout != null && !string.IsNullOrEmpty(followId) && TakesTheBait(text);
        var hintedMe = bait && teaseAbout.Length > 0 && AiIdentity.TryGet(from, out var self) &&
                       string.Equals(self.ToString(), teaseAbout, StringComparison.OrdinalIgnoreCase);
        if (named != null || ambiguous)
        {
            // "Do you know Brynn?" (the owner, chat, 2026-10-30): gossip about that one person. But the hinted person named
            // back ("Tell me about Gabby Johnson" after a tease about her) is the hint taken, not a fresh ask - as a
            // fresh ask the hinted story counted as just heard and she said she had told everything (live, 2 of 11).
            if (bait && named != null && teaseAbout.Length > 0 &&
                string.Equals(named.Id, teaseAbout, StringComparison.OrdinalIgnoreCase))
            {
                mode = "follow";
                about = "";
            }
            else
            {
                mode = "about";
            }
        }
        else if (TalksAboutMe(text) && !hintedMe)
        {   // Step 2e (the owner's play test 2; the owner, chat, 2026-11-13): is about the ASKER - their own
            // stories, or "heard nothing of you" - never general gossip. A named player above still wins. Codex R9-1: a
            // line about what is said of the speaker that is NOT an ask ("Folk talk about me too much.") is an ordinary
            // turn - never "news" about everyone else.
            if (!Inquiry.IsMatch(text))
            {
                return null;
            }

            mode = "about";
            about = AiIdentity.TryGet(from, out var me) ? me.ToString() : "";
        }
        else if (bait)
        {
            mode = "follow";   // "What do they say?", "No, what news?", "What are they saying about me?" after the hint
        }
        else if (IsNews(text) && !HeardIt.IsMatch(Plain(text)))
        {   // "Old news" and "I have heard the news" (whole line) say it is known; "Old news. Any other news?" still asks
            mode = "news";
        }
        else if (!string.IsNullOrEmpty(followId) && IsFollowUp(text))
        {
            mode = "follow";
        }
        else if (IsSmallTalkOpening(text) && UnpromptedAllowed(npc) && (GreetInBrain || GreetRoll() < GreetPercent))
        {   // firstLine no longer opens gossip by itself (2026-11-02); the parameter stays for the callers
            mode = "greet";   // 2c: with GreetInBrain the brain makes the one draw (by mood) - see RumourAsk.GreetUnrolled
        }

        if (mode == null)
        {
            return null;
        }

        return new RumourAsk(
            town, PlayedClock.Seconds, mode, followId ?? "", HeardRecently(from), Roster(), about,
            HeardWithin(from, RecentBlock), ambiguous, mode == "greet" && GreetInBrain
        );
    }

    public static RumourRosterEntry NamedIn(string text) => NamedIn(text, out _);

    // The ONE real player a line names, or null (Codex 5c-1 code review findings 2, round 2 finding 2: never decided by
    // roster order, and judged by WHERE each name occurs). Every whole-word occurrence of a full name, and of the first
    // name (4+ letters) of a two-part name, is a span; a span inside a longer full-name span is the same mention and is
    // dropped. One character left -> that one; two or more (two people named, or a first name several share) -> null and
    // `ambiguous`: she asks which one.
    public static RumourRosterEntry NamedIn(string text, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var exact = new List<(RumourRosterEntry P, int Start, int End)>();
        var alias = new List<(RumourRosterEntry P, int Start, int End)>();
        foreach (var p in Roster())
        {
            var name = p.Name?.Trim();
            if (name == null || name.Length < 3)
            {
                continue;
            }

            foreach (var at in WordSpans(text, name))
            {
                exact.Add((p, at, at + name.Length));
            }

            var space = name.IndexOf(' ');
            if (space >= 4)
            {
                foreach (var at in WordSpans(text, name[..space]))
                {
                    alias.Add((p, at, at + space));
                }
            }
        }

        bool InsideLongerExact(int start, int end) =>
            exact.Exists(e => e.End - e.Start > end - start && e.Start <= start && end <= e.End);

        var people = new HashSet<RumourRosterEntry>();
        foreach (var e in exact)
        {
            if (!InsideLongerExact(e.Start, e.End))
            {
                people.Add(e.P);
            }
        }

        foreach (var a in alias)
        {
            // the first name inside a full-name mention is that mention, never a second person
            if (!InsideLongerExact(a.Start, a.End) && !exact.Exists(e => e.Start <= a.Start && a.End <= e.End))
            {
                people.Add(a.P);
            }
        }

        if (people.Count == 1)
        {
            foreach (var only in people)
            {
                return only;
            }
        }

        ambiguous = people.Count > 1;
        return null;
    }

    private static List<int> WordSpans(string text, string word)
    {
        var found = new List<int>();
        for (var i = text.IndexOf(word, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = text.IndexOf(word, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = i + word.Length;
            if ((i == 0 || !char.IsLetterOrDigit(text[i - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
            {
                found.Add(i);
            }
        }

        return found;
    }

    // The line to speak, or null if it must not be spoken. `info` null = no rumour was offered. `asked` = what this
    // request asked the brain for: a reply carrying gossip for another mode, or gossip nobody asked for, is not spoken
    // (Codex code review 2026-10-30, optional 5: bind the reply to request-side state).
    public static string Fill(Mobile npc, Mobile from, AiReply reply, string town, RumourAsk asked = null, bool bind = false)
    {
        var text = reply.Text ?? "";
        var info = reply.Rumour;
        if (info == null)
        {
            return text.IndexOf(Open) >= 0 || text.IndexOf(Close) >= 0 ? null : text;
        }

        if (bind && (asked == null || info.Mode != asked.Mode))
        {
            logger.Warning("Rumour: reply from {Npc} carried gossip ({Mode}) that was not asked for - not spoken", npc.Name, info.Mode);
            return null;
        }

        if (!string.IsNullOrEmpty(info.Sentinel))
        {
            var rest = text.Replace(info.Sentinel, "");
            if (rest.IndexOf(Open) >= 0 || rest.IndexOf(Close) >= 0)
            {
                logger.Warning("Rumour: reply from {Npc} carried a sentinel it was not given - not spoken", npc.Name);
                return null;
            }

            text = text.Replace(info.Sentinel, CurrentName(info));
        }
        else if (text.IndexOf(Open) >= 0 || text.IndexOf(Close) >= 0)
        {
            return null;
        }

        // Codex finding 2: the brain now flags EVERY reply that had live gossip in its prompt (history keeps only the
        // marker), with Ids = only the rumours the reply really told. Caps and the heard timer follow Ids.
        var now = Core.Now;
        var told = info.Ids is { Length: > 0 };
        if (!told)
        {
            logger.Debug("Rumour: {Npc} ({Town}) had gossip in mind for {Player} ({Mode}) but did not tell it", npc.Name, town, from.Name, info.Mode);
            return text;
        }

        if (info.Mode == "greet")
        {
            _npcUnprompted[npc.Serial] = now;
        }

        // Step 2e (design §8.2, Codex R1-3): a story really told is remembered by its KEY after it is spoken (OnSpoken),
        // so a corrected or changed version is news again; only teasers and thread marks keep the bare id here.
        var delivered = new HashSet<string>();
        foreach (var d in info.Delivered ?? [])
        {
            if (d?.Story != null)
            {
                delivered.Add(d.Story);
            }
        }

        foreach (var id in info.Ids)
        {
            if (!delivered.Contains(id))
            {
                _heard[(from.Serial, id)] = now;
            }
        }

        Prune(now);
        logger.Information(
            "Rumour: {Npc} ({Town}) answered {Player} with gossip {Ids} ({Mode})",
            npc.Name,
            town,
            from.Name,
            string.Join(",", info.Ids ?? []),
            info.Mode
        );
        return text;
    }

    // Step 2e (design §8.1, Codex R1-2/R2 Q1): AFTER the checked line has been said - by any teller, townsfolk or named -
    // remember each delivered story by its key, and record it in the ledger for this listener. A teaser, a thread mark,
    // a refused, retried or unsaid reply never gets here. Written only to a brain that accepts the kind (no queue is held
    // behind it); the key must have the brain's own shape, and at most four per reply.
    public static void OnSpoken(Mobile npc, Mobile from, AiReply reply)
    {
        if (reply.Rumour?.Delivered is not { Length: > 0 } list || npc == null || from is not PlayerMobile)
        {
            return;
        }

        var now = Core.Now;
        var n = 0;
        foreach (var d in list)
        {
            if (n >= 4 || d == null || string.IsNullOrEmpty(d.Story) || d.Story.Length > 40 || d.Hk == null ||
                !HeardKey.IsMatch(d.Hk) || d.Town == null || !HeardTown.IsMatch(d.Town))
            {
                continue;
            }

            n++;
            _heard[(from.Serial, d.Hk)] = now;
            if (HeardLog && AiLedger.HeardIngest)
            {
                AiLedger.Record(
                    npc, from, "rumour_heard",
                    new { story = d.Story, hk = d.Hk, town = d.Town, pt = PlayedClock.Seconds, mpt = PlayedClock.MemorySeconds }
                );
            }
        }
    }

    // What a reply that used gossip leaves in the NPC's history, and the id kept for a follow-up.
    public static string HistoryText(AiReply reply, string spoken) => reply.Rumour != null ? Marker : spoken;

    public static string FollowId(AiReply reply) => reply.Rumour?.Ids is { Length: > 0 } ids ? ids[0] : null;

    // With speaking off, gossip markers leave the history too: the prompt is then today's prompt.
    public static AiLine[] History(IReadOnlyList<AiLine> history)
    {
        if (Enabled)
        {
            return [..history];
        }

        var list = new List<AiLine>(history.Count);
        foreach (var line in history)
        {
            if (line.Text != Marker)
            {
                list.Add(line);
            }
        }

        return list.ToArray();
    }

    private static string CurrentName(RumourInfo info) =>
        Guid.TryParse(info.CharId, out var id) && AiIdentity.TryGetPlayer(id, out var pm)
            ? pm.Name
            : string.IsNullOrWhiteSpace(info.Descriptor) ? "someone" : info.Descriptor;

    private static bool UnpromptedAllowed(Mobile npc) =>
        !_npcUnprompted.TryGetValue(npc.Serial, out var last) || Core.Now - last >= NpcUnpromptedGap;

    private static string[] HeardRecently(Mobile from) => HeardWithin(from, PlayerHeardGap);

    private static string[] HeardWithin(Mobile from, TimeSpan window)
    {
        var now = Core.Now;
        var ids = new List<string>();
        foreach (var ((player, id), at) in _heard)
        {
            if (player == from.Serial && now - at < window)
            {
                ids.Add(id);
            }
        }

        return ids.ToArray();
    }

    // Every current player character's name (bounded), for the brain's reply check only - never put in a prompt.
    // Phase 5c: the same bounded roster, for scrubbing player names out of visit notes.
    public static RumourRosterEntry[] CurrentRoster() => Roster();

    public static void ResetRosterForTests() => _rosterAt = DateTime.MinValue; // Stage A1 tests: skip the 60 s cache

    private static RumourRosterEntry[] Roster()
    {
        var now = Core.Now;
        if (now - _rosterAt < RosterAge)
        {
            return _roster;
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();   // Codex optional 1: measure the game-thread walk
        var list = new List<RumourRosterEntry>();
        foreach (var m in World.Mobiles.Values)
        {
            if (m is PlayerMobile { Deleted: false } pm && !string.IsNullOrWhiteSpace(pm.Name))
            {
                list.Add(new RumourRosterEntry(AiIdentity.TryGet(pm, out var id) ? id.ToString() : null, pm.Name));
                if (list.Count >= RosterMax)
                {
                    break;
                }
            }
        }

        _roster = list.ToArray();
        _rosterAt = now;
        watch.Stop();
        if (watch.ElapsedMilliseconds >= 20)
        {
            logger.Warning("Rumour: roster walk took {Ms} ms ({Count} players)", watch.ElapsedMilliseconds, _roster.Length);
        }
        else
        {
            logger.Debug("Rumour: roster walk {Ms} ms ({Count} players)", watch.Elapsed.TotalMilliseconds, _roster.Length);
        }

        return _roster;
    }

    private static void Prune(DateTime now)
    {
        if (_heard.Count > 2000)
        {
            var old = new List<(Serial, string)>();
            foreach (var (k, at) in _heard)
            {
                if (now - at >= PlayerHeardGap || World.FindMobile(k.Player) is not { Deleted: false })
                {
                    old.Add(k);
                }
            }

            foreach (var k in old)
            {
                _heard.Remove(k);
            }
        }

        if (_npcUnprompted.Count > 2000)
        {
            var old = new List<Serial>();
            foreach (var (k, at) in _npcUnprompted)
            {
                if (now - at >= NpcUnpromptedGap)
                {
                    old.Add(k);
                }
            }

            foreach (var k in old)
            {
                _npcUnprompted.Remove(k);
            }
        }
    }

    public static string Describe() =>
        $"speaking {(Enabled ? "ON" : "OFF")} (unprompted gap {NpcUnpromptedGap.TotalMinutes:0} min, heard window {PlayerHeardGap.TotalMinutes:0} min); {_heard.Count} heard, {_npcUnprompted.Count} NPC cooldowns, roster {_roster.Length}";
}
