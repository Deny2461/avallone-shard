using System;
using System.Collections.Generic;

namespace Server.Avallone.Errands;

// Errands build 1 (design v5 3.6): did the player say yes? The match is the SHARD's, on the WHOLE utterance, exact,
// against a closed list. The model is never asked and its words are never read for consent.
//
// Order (Codex R2, clarification): 1 the RAW text is checked before anything is changed; 2 lower-case, trim, one space,
// up to three closing '.' or '!' removed; 3 the townsperson's first name, as a whole word, removed once from the very
// start or once from the very end - never when the name is itself a word of the lists - then one adjoining comma and
// step 2 again (Codex R3, note 3); 4 exact comparison. Anything else is "other": the ticket is gone and nothing is agreed.
public enum ErrandAnswer
{
    Other,
    Yes,
    No
}

// Design v6 12.1 (Codex "Errands-Redesign" R1 and R2): two more closed lists - asking what the errand gives, and asking
// to hear it again. They have THEIR OWN path (ErrandMatch.Question); the yes/no path above is not touched by them, so
// a line with a '?' in it is still never consent.
public enum ErrandQuestion
{
    None,
    Reward,
    Remind
}

public static class ErrandMatch
{
    // MaxLength is two things: the longest yes/no line a player may say, and the longest ENTRY in any list - the
    // question lists too. That is on purpose (Codex "Errands 15", note 2): a question may be 60 characters as spoken,
    // and holding its entries to 40 keeps 20 for the townsperson's name, a comma and the closing marks.
    public const int MaxLength = 40;
    public const int MaxQuestionLength = 60; // the longest entry, a name and a '?' come to 44

    // The starting lists (design v5 3.6). "sure", "ok" and "okay" were left off at first (Codex R2: common
    // acknowledgements). the owner, chat, 2026-12-02: - with the opening line a job is only
    // described after the traveller has said go on, so a "sure" that follows it answers the job. They are on the list
    // now, with "I can do that". The error this allows is the one LooseAnswer already allows: an errand the player did
    // not mean to take, which lapses and uses one of the day's allowance.
    public static readonly string[] DefaultYes =
    [
        "yes", "aye", "yes i will", "aye i will", "i will", "i will do it", "i'll do it", "gladly", "i accept",
        "of course", "certainly", "very well", "consider it done",
        // the same two phrases as a player naturally types them (build finding, for the code review):
        "yes, i will", "aye, i will",
        // the owner on live, 2026-12-02: came to nothing. Plain agreement to a job that has just been described:
        "will do", "i will do that", "i'll do that", "happy to", "glad to", "with pleasure", "count me in",
        // and, by his decision the same day:
        "sure", "ok", "okay", "i can do that", "i can do it",
        // Codex "Goods 5" note 1 (the owner, chat, 2026-12-05): 41 plain agreements that still came to
        // nothing once the job had been described - several of them already meant "go on" at the opening line.
        "absolutely", "definitely", "indeed", "happily", "willingly", "all right", "alright", "you bet", "my pleasure",
        "i'd be glad to", "i'd be happy to", "i would be glad to", "i would be happy to", "i am happy to",
        "i'm happy to", "i am glad to", "i'm glad to", "i'd love to", "i would love to", "happy to help",
        "glad to help", "i'll help", "i will help", "i agree", "agreed", "deal", "it's a deal", "i accept the job",
        "i accept the errand", "i'll take it", "i will take it", "yeah", "yep", "yup", "yea", "right away",
        "i'll get it done", "i will get it done", "on it", "i'm on it", "leave it to me",
        // and one more of the same kind, added with them:
        "sure thing"
    ];

    public static readonly string[] DefaultNo =
        ["no", "nay", "no thanks", "no thank you", "not now", "not today", "i cannot", "i can't"];

    // Words a name is never stripped as, beyond the words of the two lists: a townsperson called "Never" or "Maybe"
    // must not turn "never" or "maybe" into an empty line next to a yes.
    private static readonly string[] Guard =
        ["not", "never", "maybe", "later", "if", "but", "don't", "dont", "won't", "wont", "and", "or"];
    // ("sure", "ok" and "okay" were guard words until 2026-12-02; they are yes-list entries now, and a word of a list is
    // never stripped as a name either - IsListWord. The load check refuses an entry that is also a guard word.)

    // the owner on dev, 2026-12-18: a yes with a stray quote mark after it ended an offer, and the owner asked for a little
    // wiggle room so that a fat finger does not lose a quest. Two kinds of slip, and only these two:
    // 1. Stray keys typed at the end, next to Enter: ' ; [ ] \ and the backtick (at most three, among any closing '.'
    //    or '!'). NOT '/': unshifted it is the '?' key, and "yes?" is never consent.
    // 2. A closed list of one-key slips of "yes" (letters swapped, doubled, missed, or a neighbouring key on a QWERTY
    //    board), each read as "yes" when it is the whole answer. Real words that mean something else ("yew", "yet",
    //    "hes") are left out. A slip of "no" is not needed: an answer that is not read already ends the offer.
    // The error this allows is the one the lists already allow: an errand the player did not mean to take, which lapses.
    private static readonly char[] SlipKeys = ['\'', ';', '[', ']', '\\', '`'];
    private const int MaxSlipKeys = 3;

    public static readonly string[] YesSlips =
    [
        "yse", "eys", "yess", "yesss", "yees", "yyes", "ys", "tes", "ues", "ges", "yws", "yrs", "yds", "yss", "yed",
        "yee", "yex", "yez"
    ];

    private static readonly string[] YesWithSlips = [..DefaultYes, ..YesSlips];

    internal static string WithoutSlipKeys(string raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return raw;
        }

        var end = raw.Length;
        var slips = 0;
        while (end > 0 && (Array.IndexOf(SlipKeys, raw[end - 1]) >= 0 || raw[end - 1] is '.' or '!'))
        {
            if (Array.IndexOf(SlipKeys, raw[end - 1]) >= 0)
            {
                slips++;
            }

            end--;
        }

        if (slips == 0 || slips > MaxSlipKeys)
        {
            return raw;   // nothing to forgive, or more than a slip: the line is read as typed
        }

        var tail = raw[end..];
        foreach (var k in SlipKeys)
        {
            tail = tail.Replace(k.ToString(), "");
        }

        return raw[..end] + tail;
    }

    // The lists first, exactly as before; then, for the shard's own lists only, the line read by its words (LooseAnswer).
    public static ErrandAnswer Classify(string raw, string npcName)
    {
        raw = WithoutSlipKeys(raw);
        var listed = Classify(raw, npcName, YesWithSlips, DefaultNo);
        return listed != ErrandAnswer.Other ? listed : LooseAnswer(raw, npcName);
    }

    public static ErrandAnswer Classify(string raw, string npcName, IReadOnlyList<string> yes, IReadOnlyList<string> no)
    {
        // 1. on the raw text, before anything is changed
        if (raw == null || raw.Length < 1 || raw.Length > MaxLength)
        {
            return ErrandAnswer.Other;
        }

        foreach (var ch in raw)
        {
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or ' ' or '\'' or ',' or '.' or '!'))
            {
                return ErrandAnswer.Other; // a line break, a control or invisible character, any non-ASCII character
            }
        }

        // 2.
        var text = Tidy(raw.ToLowerInvariant());

        // 3.
        var name = FirstName(npcName);
        if (name.Length > 0 && !IsListWord(name, yes, no))
        {
            text = StripName(text, name);
        }

        // 4.
        if (Contains(yes, text))
        {
            return ErrandAnswer.Yes;
        }

        return Contains(no, text) ? ErrandAnswer.No : ErrandAnswer.Other;
    }

    // Decided by the owner, 2026-11-26, after the exact list had turned away a plain yes for the third time.
    // Beyond the lists, a line of up to 60 characters is a yes when its FIRST word is "yes" or
    // "aye" and EVERY other word is one of LooseYesWords - plain agreeing words, none of which turns down, sets a
    // condition or asks. So "yes, I can do that" and "aye, gladly" agree; "yes, I know her", "yes if you pay more" and
    // "yes but not now" do not. It is a no when its first word is "no" or "nay". A line with a '?' is never read.
    // The error this allows: a yes meant as something else starts an errand the player can leave alone - it lapses and
    // uses one of the day's allowance. Since 2026-12-02 (the owner) the first word may also
    // be "sure", "ok" or "okay": "sure, I can do that" agrees; "sure, but later" still does not ("but", "later").
    // Since 2026-12-05 the first word is any of LooseYesFirst, and a line that asks by its word order is not a yes
    // (AsksByWordOrder): "sure, can you do that" does not agree.
    public static readonly string[] LooseYesWords =
    [
        "yes", "aye", "i", "i'll", "can", "could", "will", "would", "shall", "do", "that", "it", "this", "for", "you",
        "gladly", "of", "course", "certainly", "indeed", "please", "be", "glad", "happy", "to", "help", "am", "able",
        "accept", "agree", "agreed", "consider", "done", "very", "well", "the", "a", "job", "errand", "order", "work",
        "task", "take", "bring", "carry", "fetch", "deliver", "get", "have", "time", "now", "right", "away", "at", "once",
        "with", "pleasure", "my", "friend", "good", "then", "so", "sure", "ok", "okay", "thanks", "deal", "count", "me",
        "in", "them", "those", "message", "word", "and",
        // 2026-12-05, with the 41 agreements above: the words they are made of, so "yes, I'd be glad to" agrees too.
        // ("leave" is left out on purpose: "ok, leave me be" must not agree.)
        "i'd", "i'm", "it's", "love", "all", "bet", "on", "absolutely", "definitely", "happily", "willingly",
        "alright", "yeah", "yep", "yup", "yea"
    ];

    // The words a longer yes may START with (the rest must all be LooseYesWords). "yes" and "aye" from the start;
    // "sure", "ok", "okay" since 2026-12-02; the others since 2026-12-05, so "yeah, I can do that" agrees as
    // "yes, I can do that" does.
    public static readonly string[] LooseYesFirst =
    [
        "yes", "aye", "sure", "ok", "okay", "yeah", "yep", "yup", "yea", "absolutely", "definitely", "certainly",
        "indeed", "gladly", "alright"
    ];

    // Codex "Goods 5" note 1: the agreeing words alone cannot tell "sure, I can do that" from "sure, can you do that" -
    // the same words in another order - so 70 questions typed without their '?' were read as a yes (28 of them since
    // the loosening of 2026-11-26, 42 more once "sure" and "ok" could lead). A line asks by its word order when one of
    // AskVerbs is followed at once by "I" or "you" and is NOT itself preceded by a subject: "can you ...",
    // "will I ...", "do you have time". "I can", "that I will", "yes I will, I can do that" and the old "that will I"
    // have their subject first and still agree. Such a line is "other": the offer ends and nothing is agreed.
    public static readonly string[] AskVerbs = ["can", "could", "will", "would", "shall", "do", "am", "have"];
    private static readonly string[] AskWho = ["i", "you"];
    private static readonly string[] SubjectBefore = ["i", "you", "that", "it", "this"];

    internal static bool AsksByWordOrder(string[] words)
    {
        for (var i = 0; i + 1 < words.Length; i++)
        {
            if (Array.IndexOf(AskVerbs, words[i]) >= 0 && Array.IndexOf(AskWho, words[i + 1]) >= 0 &&
                (i == 0 || Array.IndexOf(SubjectBefore, words[i - 1]) < 0))
            {
                return true;
            }
        }

        return false;
    }

    internal static ErrandAnswer LooseAnswer(string raw, string npcName)
    {
        if (raw == null || raw.Length < 1 || raw.Length > MaxQuestionLength)
        {
            return ErrandAnswer.Other;
        }

        foreach (var ch in raw)
        {
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or ' ' or '\'' or ',' or '.' or '!'))
            {
                return ErrandAnswer.Other;
            }
        }

        var text = Tidy(raw.ToLowerInvariant());
        var name = FirstName(npcName);
        if (name.Length > 0 && !IsListWord(name, DefaultYes, DefaultNo) && Array.IndexOf(LooseYesWords, name) < 0)
        {
            text = StripName(text, name);
        }

        var words = text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = words[i].Trim('.', '!');
        }

        if (words.Length < 1)
        {
            return ErrandAnswer.Other;
        }

        if (words[0] is "no" or "nay")
        {
            return ErrandAnswer.No;
        }

        if (Array.IndexOf(LooseYesFirst, words[0]) < 0)
        {
            return ErrandAnswer.Other;
        }

        foreach (var word in words)
        {
            if (Array.IndexOf(LooseYesWords, word) < 0)
            {
                return ErrandAnswer.Other;
            }
        }

        return AsksByWordOrder(words) ? ErrandAnswer.Other : ErrandAnswer.Yes;
    }

    // The opening line (the owner, 2026-11-25): with avallone.errands.openingLine on, a townsperson first asks only whether
    // the traveller has time ("Say, would you have time for a job?") and describes the errand when the traveller says
    // go on. These lines mean "go on". The list is wider than the yes list ON PURPOSE
    // because nothing is agreed by them: they only bring the ask itself, which still needs a listed yes.
    public static readonly string[] OpeningGoOn =
    [
        "sure", "ok", "okay", "i do", "i have", "i have time", "i might", "perhaps", "maybe", "depends", "that depends",
        "it depends", "what is it", "what is it you need", "what do you need", "what do you want", "what errand",
        "what job", "what message", "what work", "what favour", "what favor", "go on", "tell me", "tell me more",
        "who", "who is it",
        // the owner on live, 2026-12-02 ( ended an offer): an offer of help, said the other way round
        "what can i do", "what can i do for you", "how can i help", "how can i help you", "how may i help",
        "how may i help you", "can i help", "why not"
    ];

    // The traveller's line after the opening line. Yes = say the ask; No = the no line; Other = the offer is over.
    // A listed yes, a listed question about the errand ("what did you want", "how much does it pay") or a go-on line.
    public static ErrandAnswer Opening(string raw, string npcName)
    {
        var answer = Classify(raw, npcName);
        if (answer != ErrandAnswer.Other)
        {
            return answer;
        }

        if (Question(raw, npcName, true) != ErrandQuestion.None)
        {
            return ErrandAnswer.Yes;
        }

        if (raw == null || raw.Length < 1 || raw.Length > MaxQuestionLength)
        {
            return ErrandAnswer.Other;
        }

        foreach (var ch in raw)
        {
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or ' ' or '\'' or ',' or '.' or '!' or '?'))
            {
                return ErrandAnswer.Other;
            }
        }

        var text = Tidy(raw.ToLowerInvariant().Replace('?', '.'));
        var name = FirstName(npcName);
        if (name.Length > 0 && !IsListWord(name, DefaultYes, DefaultNo) && !Contains(OpeningGoOn, name) && !IsOpeningWord(name))
        {
            text = StripName(text, name);
        }

        // "yes?" too: a question mark makes a yes no consent to an ASK, but here nothing is agreed
        if (Contains(OpeningGoOn, text) || Contains(DefaultYes, text))
        {
            return ErrandAnswer.Yes;
        }

        return LooseOpening(text);
    }

    // the owner on dev, 2026-11-26: after the opening line ended the offer, because only whole listed
    // lines meant go on. After the OPENING line only, a line is also read by its words: it means go on when it starts
    // with a go-on word (or pair of words) and holds no turning-down word; it asks about the errand when it starts with
    // "what", "who" or "which" and holds a word about the errand; it is a no when it starts with "no" or "nay".
    // A wrong go-on costs one thing: the townsperson says what the errand is when the player meant something else.
    // Nothing is agreed here - the ask that follows still needs a listed yes (Classify), which this does not touch.
    public static readonly string[] LooseGoOnFirst =
    [
        "yes", "aye", "yea", "yeah", "yep", "sure", "ok", "okay", "certainly", "gladly", "perhaps", "maybe", "depends",
        // the owner on live, 2026-12-02:
        "yup", "absolutely", "indeed", "alright", "always", "anything", "possibly", "probably", "definitely", "surely",
        "happily", "willingly", "listening"
    ];

    public static readonly string[] LooseGoOnPair =
    [
        "i can", "i could", "i would", "i will", "i'll", "i might", "i may", "i do", "i have", "i suppose", "i am", "i'm",
        "of course", "very well", "go on", "tell me", "say on", "that depends", "it depends", "if you",
        // the owner on live, 2026-12-02:
        "will do", "happy to", "glad to", "be glad", "be happy", "all right", "with pleasure", "my pleasure",
        "love to", "you bet", "do tell", "name it", "let's hear", "lets hear", "count me"
    ];

    public static readonly string[] LooseAskFirst = ["what", "what's", "who", "whom", "which"];

    public static readonly string[] LooseAskWords =
    [
        "job", "work", "errand", "favour", "favor", "message", "task", "need", "needed", "want", "wanted", "stock",
        "short", "meet", "someone", "mind", "help"
    ];

    public static readonly string[] LooseTurnDown =
    [
        "no", "nay", "not", "never", "cannot", "can't", "cant", "don't", "dont", "won't", "wont", "but", "busy", "later",
        "sorry", "afraid", "leaving", "farewell", "goodbye", "bye", "nothing", "none"
    ];

    internal static ErrandAnswer LooseOpening(string text)
    {
        var words = text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            words[i] = words[i].Trim('.', '!');
        }

        if (words.Length < 1 || words[0].Length < 1)
        {
            return ErrandAnswer.Other;
        }

        if (words[0] is "no" or "nay")
        {
            return ErrandAnswer.No;
        }

        if (Array.IndexOf(LooseAskFirst, words[0]) >= 0)
        {
            for (var i = 1; i < words.Length; i++)
            {
                if (Array.IndexOf(LooseAskWords, words[i]) >= 0)
                {
                    return ErrandAnswer.Yes;
                }
            }

            return ErrandAnswer.Other;
        }

        var goOn = Array.IndexOf(LooseGoOnFirst, words[0]) >= 0 ||
                   words[0] is "i'll" or "i'm" or "i'd" ||
                   words.Length > 1 && Array.IndexOf(LooseGoOnPair, words[0] + " " + words[1]) >= 0;
        if (!goOn)
        {
            return ErrandAnswer.Other;
        }

        foreach (var word in words)
        {
            if (Array.IndexOf(LooseTurnDown, word) >= 0)
            {
                return ErrandAnswer.Other;
            }
        }

        return ErrandAnswer.Yes;
    }

    // a townsperson whose name is one of the opening step's own words is never stripped from the line
    private static bool IsOpeningWord(string name)
    {
        foreach (var list in new[] { LooseGoOnFirst, LooseGoOnPair, LooseAskFirst, LooseAskWords, LooseTurnDown })
        {
            foreach (var entry in list)
            {
                foreach (var word in entry.Split(' '))
                {
                    if (word == name)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool Contains(IReadOnlyList<string> list, string text)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // trim ASCII spaces; runs of spaces to one; up to three closing '.' or '!' removed
    internal static string Tidy(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (ch == ' ')
            {
                space = sb.Length > 0;
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(ch);
        }

        var end = sb.Length;
        for (var i = 0; i < 3 && end > 0 && sb[end - 1] is '.' or '!'; i++)
        {
            end--;
        }

        return sb.ToString(0, end).TrimEnd(' ');
    }

    internal static string FirstName(string npcName)
    {
        if (string.IsNullOrWhiteSpace(npcName))
        {
            return "";
        }

        var first = npcName.Trim().Split(' ')[0].ToLowerInvariant();
        foreach (var ch in first)
        {
            if (!(ch is >= 'a' and <= 'z' or '\''))
            {
                return ""; // a name we could not have matched in the raw text anyway
            }
        }

        return first;
    }

    private static bool IsListWord(string name, IReadOnlyList<string> yes, IReadOnlyList<string> no)
    {
        if (Array.IndexOf(Guard, name) >= 0)
        {
            return true;
        }

        foreach (var list in new[] { yes, no })
        {
            for (var i = 0; i < list.Count; i++)
            {
                foreach (var word in list[i].Split(' ', ','))
                {
                    if (word == name)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // Once, from the very start OR the very end, as a whole word; then one adjoining comma and the spaces round it.
    internal static string StripName(string text, string name)
    {
        if (text.Length > name.Length && text.StartsWith(name, StringComparison.Ordinal) && text[name.Length] is ' ' or ',')
        {
            var rest = text[name.Length..].TrimStart(' ');
            if (rest.StartsWith(','))
            {
                rest = rest[1..];
            }

            return Tidy(rest);
        }

        if (text.Length > name.Length && text.EndsWith(name, StringComparison.Ordinal) &&
            text[text.Length - name.Length - 1] is ' ' or ',')
        {
            var rest = text[..^name.Length].TrimEnd(' ');
            if (rest.EndsWith(','))
            {
                rest = rest[..^1];
            }

            return Tidy(rest);
        }

        return text;
    }

    // ================================================================================================================
    // Design v6 12.1: the two question lists. Closed and exact; when in doubt, no match. No intent model. (2026-11-22:
    // the "say it again" question alone also has a small word rule - LooseRemind below.)
    // "Any": apply while an ask is pending AND while an errand is open with this townsperson. "Pending": only on the
    // player's next line after an ask - a short question can then only be about the ask (Codex R1's narrowing).
    // ================================================================================================================

    public static readonly string[] RewardAny =
    [
        "what will you give me", "what will you give me for it", "what would i get for it", "what do i get for it",
        "what is in it for me", "what's in it for me", "what does it pay", "what will you pay", "what will you pay me",
        "will you pay me", "is there a reward", "what is the reward", "what's the reward", "what reward",
        // the owner on live, 2026-11-22: closed an offer - only the forms were listed.
        "how much does it pay", "how much will you pay", "how much will you pay me", "how much is the reward",
        "how much do i get for it", "what is the pay", "what's the pay", "what do you pay", "does it pay",
        "do i get paid", "is there pay", "is there any reward"
    ];

    public static readonly string[] RewardPending = ["what would i get", "what do i get"];

    public static readonly string[] RemindAny =
    [
        "what was it you wanted", "what was it you wanted me to do", "what was it you wanted me to do again",
        "what did you want me to do", "what did you ask of me", "what was the errand", "what was the favour",
        "what was the favor", "what was the message", "remind me of the errand", "what shall i tell them",
        "what should i tell them", "what do i tell them", "what shall i tell him", "what shall i tell her",
        "what should i tell him", "what should i tell her"
    ];

    public static readonly string[] RemindPending =
        ["what did you want", "what did you ask", "remind me", "tell me again", "say it again", "what shall i say", "what should i say"];

    // 1 the RAW text: length 1 to 60, the yes/no path's characters plus '?'; 2 lower-case, trim, one space, up to three
    // closing '.', '!' or '?' removed; 3 the townsperson's first name removed once, as a whole word, from the very start
    // or the very end - not at all if that name is a word of ANY of the lists or of the guard words - then one
    // adjoining comma and step 2 again, as the yes/no path does; 4 exact comparison.
    public static ErrandQuestion Question(string raw, string npcName, bool pending)
    {
        if (raw == null || raw.Length < 1 || raw.Length > MaxQuestionLength)
        {
            return ErrandQuestion.None;
        }

        foreach (var ch in raw)
        {
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or ' ' or '\'' or ',' or '.' or '!' or '?'))
            {
                return ErrandQuestion.None;
            }
        }

        var text = TidyQuestion(raw.ToLowerInvariant(), 3, out var marks);
        var name = FirstName(npcName);
        if (name.Length > 0 && !IsAnyListWord(name))
        {
            // Step 2 again only if the name was really removed, and only for what is left of the three closing marks:
            // never more than three in all, wherever the name stood. (StripName tidies with the yes/no path's own step,
            // which knows '.' and '!'; a mark it takes is counted by the length it leaves.)
            var stripped = StripNameOnly(text, name);
            if (stripped != null)
            {
                text = TidyQuestion(stripped, 3 - marks, out _);
            }
        }

        if (Contains(RewardAny, text) || pending && (Contains(RewardPending, text) || LooseReward(text)))
        {
            return ErrandQuestion.Reward;
        }

        return Contains(RemindAny, text) || pending && Contains(RemindPending, text) || LooseRemind(text)
            ? ErrandQuestion.Remind
            : ErrandQuestion.None;
    }

    // Decided by the owner after the dev play test of 2026-11-22 (his
    // "What is it you wanted?", "what was I doing again?" and "who did you want me to take a message to?" all missed).
    // Beyond the exact lists, a line is a "say it again" question when its FIRST word is one of the openers and any
    // LATER word is one of the errand words. It is asked only where the exact lists are: right after an ask, or while
    // an errand is open with this townsperson. A wrong match costs one thing: the townsperson says the errand's own
    // sentence again when the player meant something else. It gives no authority - the sentence is the stored one.
    // The reward question stays exact, and so does consent: this is never a yes.
    public static readonly string[] LooseOpeners = ["what", "what's", "who", "whom", "where", "which", "remind", "repeat"];

    public static readonly string[] LooseWords =
        ["wanted", "want", "errand", "favour", "favor", "message", "doing", "supposed", "deliver", "carry", "take"];

    // the owner on live, 2026-11-22: ONLY on the player's next
    // line after an ask, a line that holds a pay word is the reward question - the fixed line is said and the offer
    // stays open, once, exactly as for a listed question. Not while an errand is merely open: a shopkeeper asked about
    // gold days later is asked about their wares. Never a yes; the caller looks at consent first.
    public static readonly string[] LoosePayWords = ["pay", "pays", "paid", "payment", "reward", "gold", "coin", "coins", "worth"];

    internal static bool LooseReward(string text)
    {
        foreach (var word in text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (Array.IndexOf(LoosePayWords, word.Trim('.', '!', '?')) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool LooseRemind(string text)
    {
        var words = text.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2 || Array.IndexOf(LooseOpeners, words[0]) < 0)
        {
            return false;
        }

        for (var i = 1; i < words.Length; i++)
        {
            if (Array.IndexOf(LooseWords, words[i].Trim('.', '!', '?')) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    // The question path's own tidy: trim ASCII spaces; runs of spaces to one; up to three closing '.', '!' or '?'
    // removed. Tidy (the yes/no path's) is left exactly as it was and is not used here.
    internal static string TidyQuestion(string s) => TidyQuestion(s, 3, out _);

    private static string TidyQuestion(string s, int most, out int removed)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (ch == ' ')
            {
                space = sb.Length > 0;
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(ch);
        }

        var end = sb.Length;
        removed = 0;
        while (removed < most && end > 0 && sb[end - 1] is '.' or '!' or '?')
        {
            end--;
            removed++;
        }

        return sb.ToString(0, end).TrimEnd(' ');
    }

    // The name, as a whole word, once from the very start or the very end, with one adjoining comma - and nothing else
    // touched. Null = the name was not there. (The question path's own; StripName, the yes/no path's, is left as it was.)
    private static string StripNameOnly(string text, string name)
    {
        if (text.Length > name.Length && text.StartsWith(name, StringComparison.Ordinal) && text[name.Length] is ' ' or ',')
        {
            var rest = text[name.Length..].TrimStart(' ');
            return rest.StartsWith(',') ? rest[1..] : rest;
        }

        if (text.Length > name.Length && text.EndsWith(name, StringComparison.Ordinal) &&
            text[text.Length - name.Length - 1] is ' ' or ',')
        {
            var rest = text[..^name.Length].TrimEnd(' ');
            return rest.EndsWith(',') ? rest[..^1] : rest;
        }

        return null;
    }

    private static readonly string[][] QuestionLists = [RewardAny, RewardPending, RemindAny, RemindPending, LooseOpeners, LooseWords, LoosePayWords];

    private static bool IsAnyListWord(string name)
    {
        if (IsListWord(name, DefaultYes, DefaultNo))
        {
            return true;
        }

        foreach (var list in QuestionLists)
        {
            foreach (var entry in list)
            {
                foreach (var word in entry.Split(' ', ','))
                {
                    if (word == name)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // The load check (12.1): every entry is in its own normal form and within its limit; no entry is in two lists; none
    // is a guard word. Null = sound; otherwise the first fault found, and the errand module stays switched off.
    public static string Validate()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (list, question) in new[]
                 {
                     (DefaultYes, false), (DefaultNo, false), (RewardAny, true), (RewardPending, true), (RemindAny, true),
                     (RemindPending, true)
                 })
        {
            foreach (var entry in list)
            {
                if (string.IsNullOrEmpty(entry) || entry.Length > MaxLength || // 40 for question entries too: see MaxLength
                    entry != (question ? TidyQuestion(entry.ToLowerInvariant()) : Tidy(entry.ToLowerInvariant())))
                {
                    return $"'{entry}' is not in its normal form";
                }

                foreach (var ch in entry)
                {
                    if (!(ch is >= 'a' and <= 'z' or ' ' or '\'' or ','))
                    {
                        return $"'{entry}' holds a character no player line could match";
                    }
                }

                if (!seen.Add(entry))
                {
                    return $"'{entry}' is in more than one list";
                }

                if (Array.IndexOf(Guard, entry) >= 0)
                {
                    return $"'{entry}' is a guard word";
                }
            }
        }

        foreach (var word in LooseYesWords)
        {
            if (Array.IndexOf(LooseTurnDown, word) >= 0)
            {
                return $"'{word}' is an agreeing word and a turning-down word";
            }
        }

        foreach (var word in LooseYesFirst)
        {
            if (Array.IndexOf(LooseYesWords, word) < 0)
            {
                return $"'{word}' may start a yes but is not an agreeing word";
            }
        }

        // no listed yes may be turned away by the word-order rule, should a longer yes ever be read that way
        foreach (var entry in DefaultYes)
        {
            if (AsksByWordOrder(entry.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)))
            {
                return $"'{entry}' is a listed yes that reads as a question";
            }
        }

        // a question entry must never be read as consent, nor a consent entry as a question
        foreach (var list in QuestionLists)
        {
            foreach (var entry in list)
            {
                if (Classify(entry, null) != ErrandAnswer.Other || Classify(entry + "?", null) != ErrandAnswer.Other)
                {
                    return $"'{entry}' matches the yes/no path";
                }
            }
        }

        foreach (var entry in DefaultYes)
        {
            if (Question(entry, null, true) != ErrandQuestion.None || Question(entry + "?", null, true) != ErrandQuestion.None)
            {
                return $"'{entry}' matches the question path";
            }
        }

        foreach (var entry in DefaultNo)
        {
            if (Question(entry, null, true) != ErrandQuestion.None || Question(entry + "?", null, true) != ErrandQuestion.None)
            {
                return $"'{entry}' matches the question path";
            }
        }

        return null;
    }
}
