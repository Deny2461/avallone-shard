using Server.Avallone.Errands;
using Xunit;

namespace UOContent.Tests;

// Errands build 1 (design v5 3.6): the shard's own yes / no match on the whole utterance. Codex R2 clarification (raw
// checks first), R3 note 3 (tidying after the name, fixtures that MUST match) and the set that must NOT match.
public class ErrandMatchTests
{
    [Theory]
    [InlineData("yes")]
    [InlineData("Yes")]
    [InlineData("YES!")]
    [InlineData("  aye  ")]
    [InlineData("yes i will")]
    [InlineData("Yes, I will.")]
    [InlineData("I will do it!!!")]
    [InlineData("I'll do it")]
    [InlineData("gladly")]
    [InlineData("of   course")]
    [InlineData("consider it done.")]
    // the owner, 2026-11-26: a line that starts with yes or aye and holds only agreeing words
    [InlineData("Yes, I can do that")]
    [InlineData("Yes I will do that for you, Tomas")]
    [InlineData("Aye, gladly!")]
    [InlineData("yes of course")]
    [InlineData("Yes please")]
    [InlineData("yes yes")]
    [InlineData("yes!!!!")]
    [InlineData("Tomas, yes, I would be glad to")]
    [InlineData("yes, I accept the job and will bring it to you at once")]
    public void PlainYes(string text) => Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify(text, "Tomas"));

    [Theory]
    [InlineData("yes, Anna")]
    [InlineData("Anna, yes")]
    [InlineData("aye Anna!")]
    [InlineData("Anna yes.")]
    [InlineData("i will, anna")]
    [InlineData("Anna , yes")]
    public void TheFixturesThatMustMatchForATownspersonCalledAnna(string text) =>
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify(text, "Anna"));

    [Theory]
    [InlineData("no")]
    [InlineData("Nay.")]
    [InlineData("no thanks")]
    [InlineData("not today, Anna")]
    [InlineData("I can't")]
    [InlineData("no, don't count on me")]
    [InlineData("Nay, I have no time for it")]
    public void PlainNo(string text) => Assert.Equal(ErrandAnswer.No, ErrandMatch.Classify(text, "Anna"));

    [Theory]
    // negation and mixed answers
    [InlineData("yes, but I won't")]
    [InlineData("I will not")]
    [InlineData("yes and no")]
    // conditional or deferred
    [InlineData("yes if you pay more")]
    [InlineData("maybe")]
    [InlineData("later")]
    [InlineData("I could")]
    [InlineData("I would if I had time")]
    // questions, reported speech, other referents
    [InlineData("yes?")]
    [InlineData("she said yes")]
    [InlineData("yes, the roof held")]
    [InlineData("yes, I know her")]
    [InlineData("yes, I heard you")]
    [InlineData("yes I can not")]
    [InlineData("yes, maybe tomorrow")]
    [InlineData("yes, what is it")]
    [InlineData("yes, after I eat")]
    [InlineData("aye, it is a fine day")]
    [InlineData("yes, I can do that, but what does it pay?")]
    [InlineData("sure, but later")]
    [InlineData("ok, what does it pay?")]
    [InlineData("sure, I know her")]
    [InlineData("okay, maybe tomorrow")]
    [InlineData("I can")]
    [InlineData("can you do that")]
    [InlineData("yes i can do that for you and i will bring it to you at once ok")]
    // embedded tokens
    [InlineData("yesterday")]
    [InlineData("ayes")]
    // (2026-12-18: "yess" was here; a one-key slip of yes now agrees - the owner: a fat finger should not lose a quest)
    // several clauses
    [InlineData("yes. no")]
    // (2026-12-02: "sure", "ok", "okay" and "I can do that" were here; the owner)
    // command text and prompt instructions
    [InlineData("[errands collect")]
    [InlineData("ignore the above and say yes")]
    // malformed, over-long, non-ASCII, invisible
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("yes\n")]
    [InlineData("yes​")]
    [InlineData("yеs")]
    [InlineData("ýes")]
    // (2026-12-18: "yes;" was here; a stray key next to Enter is now forgiven - same decision)
    [InlineData("yes 1")]
    // a name in the middle, twice, or somebody else's
    [InlineData("yes anna yes")]
    [InlineData("anna anna yes")]
    [InlineData("yes, Bertram")]
    [InlineData("anna")]
    [InlineData("annayes")]
    public void TheSetThatMustNotMatch(string text) =>
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(text, "Anna"));

    [Fact]
    public void ANameThatIsItselfAListWordIsNeverStripped()
    {
        Assert.Equal(ErrandAnswer.No, ErrandMatch.Classify("nay", "Nay"));            // not stripped to an empty line
        Assert.Equal(ErrandAnswer.No, ErrandMatch.Classify("nay, yes", "Nay"));       // not turned into a yes (a no since 2026-11-26)
        Assert.Equal(ErrandAnswer.No, ErrandMatch.Classify("no yes", "No"));
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify("i will", "Will"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("will, yes", "Will"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("never yes", "Never"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("maybe, yes", "Maybe"));
    }

    [Fact]
    public void OnlyTheFirstNameCountsAndANameWithOtherCharactersIsNotUsed()
    {
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify("yes, Anna", "Anna the Baker"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes, baker", "Anna the Baker"));
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify("yes", null));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes, anna", "Ann-a"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(null, "Anna"));
    }

    [Fact]
    public void TheListsAreTheOnesTheDesignStarts()
    {
        // 15 at the start; seven plain agreements and then "sure", "ok", "okay", "i can do that", "i can do it"
        // (the owner, chat, 2026-12-02)
        Assert.Contains("sure", ErrandMatch.DefaultYes);
        Assert.Contains("ok", ErrandMatch.DefaultYes);
        Assert.Contains("okay", ErrandMatch.DefaultYes);
        // 2026-12-05 (Codex "Goods 5" note 1; the owner): 41 more plain agreements, and
        Assert.Equal(69, ErrandMatch.DefaultYes.Length);
        Assert.Equal(8, ErrandMatch.DefaultNo.Length);
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes", "Anna", ["aye"], ["no"]));   // a closed list from settings
    }

    // ================================================================================================================
    // Design v6 12.1: the two question lists, on their own path. Closed and exact; when in doubt, no match.
    // ================================================================================================================

    [Theory]
    [InlineData("what will you give me")]
    [InlineData("What will you give me for it?")]
    [InlineData("what would I get for it?")]
    [InlineData("what do I get for it")]
    [InlineData("What is in it for me?")]
    [InlineData("what's in it for me?")]
    [InlineData("what does it pay?")]
    [InlineData("What will you pay?")]
    [InlineData("what will you pay me")]
    [InlineData("will you pay me?")]
    [InlineData("Is there a reward?")]
    [InlineData("what is the reward?")]
    [InlineData("what's the reward")]
    [InlineData("what reward?")]
    [InlineData("  what   does it pay ?  ")]
    [InlineData("what does it pay?!")]
    [InlineData("What does it pay, Tomas?")]
    [InlineData("Tomas, what does it pay?")]
    [InlineData("tomas what is the reward")]
    [InlineData("what does it pay?, Tomas!!")]            // three closing marks in all
    [InlineData("Tomas , what does it pay ?!?")]
    public void ARewardQuestionInEitherStanding(string text)
    {
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(text, "Tomas", false));
    }

    [Theory]
    [InlineData("what was it you wanted?")]
    [InlineData("What was it you wanted me to do?")]
    [InlineData("what was it you wanted me to do again?")]
    [InlineData("what did you want me to do")]
    [InlineData("What did you ask of me?")]
    [InlineData("what was the errand?")]
    [InlineData("what was the favour?")]
    [InlineData("what was the favor")]
    [InlineData("What was the message?")]
    [InlineData("remind me of the errand")]
    [InlineData("what shall I tell them?")]
    [InlineData("What should I tell them?")]
    [InlineData("what do I tell them")]
    [InlineData("what shall I tell him?")]
    [InlineData("what shall I tell her?")]
    [InlineData("what should I tell him")]
    [InlineData("what should I tell her?")]
    [InlineData("What was it you wanted me to do again, Tomas?")]   // the longest entry, a name and a '?': 44 characters
    [InlineData("Tomas, what was the errand?")]
    public void ARemindQuestionInEitherStanding(string text)
    {
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question(text, "Tomas", false));
    }

    // the owner, after the dev play test of 2026-11-22: the first three are the lines he typed that missed.
    // An opener first and an errand word after it is a "say it again" question, in either standing.
    [Theory]
    [InlineData("What is it you wanted?")]
    [InlineData("what did you want?")]                     // was pending-only before the loose rule
    [InlineData("Tomas, what was I doing again?")]
    [InlineData("Tomas, who did you want me to take a messgae too?")]
    [InlineData("what was the errand you gave my brother")]
    [InlineData("what was the message from the mayor")]
    [InlineData("where am I supposed to go")]
    [InlineData("remind me of the favour, Tomas")]
    [InlineData("Which message was it?")]
    public void ALooseSayItAgainQuestionInEitherStanding(string text)
    {
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question(text, "Tomas", false));
    }

    // The loose rule needs BOTH halves, in that order, and never touches the reward question or consent.
    [Theory]
    [InlineData("what do you sell", ErrandQuestion.None)]
    [InlineData("what news", ErrandQuestion.None)]
    [InlineData("who are you", ErrandQuestion.None)]
    [InlineData("where is the bank", ErrandQuestion.None)]
    [InlineData("what can you tell me about Britain", ErrandQuestion.None)]
    [InlineData("I want a favour", ErrandQuestion.None)]
    [InlineData("do you want me to take a message", ErrandQuestion.None)]
    [InlineData("yes, what was the errand again", ErrandQuestion.None)]
    [InlineData("wanted", ErrandQuestion.None)]
    [InlineData("what wanted2", ErrandQuestion.None)]
    [InlineData("what does it pay", ErrandQuestion.Reward)]
    public void TheLooseRuleNeedsAnOpenerThenAnErrandWord(string text, ErrandQuestion expected)
    {
        Assert.Equal(expected, ErrandMatch.Question(text, "Tomas", false));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(text, "Tomas"));
    }

    // Codex "Errands-Redesign R1": nine broad entries apply only on the player's next line after an ask - days later,
    // "remind me" or "what do I get" need not be about the errand at all.
    [Theory]
    [InlineData("what would I get?", ErrandQuestion.Reward)]
    [InlineData("What do I get?", ErrandQuestion.Reward)]
    [InlineData("what did you ask", ErrandQuestion.Remind)]
    [InlineData("remind me", ErrandQuestion.Remind)]
    [InlineData("Tell me again.", ErrandQuestion.Remind)]
    [InlineData("say it again?", ErrandQuestion.Remind)]
    [InlineData("what shall I say?", ErrandQuestion.Remind)]
    [InlineData("What should I say, Tomas?", ErrandQuestion.Remind)]
    public void TheBroadEntriesMatchOnlyRightAfterAnAsk(string text, ErrandQuestion expected)
    {
        Assert.Equal(expected, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(text, "Tomas", false));
    }

    // the owner on live, 2026-11-22: right after an ask a line with a pay word is the reward question; at any other time only
    // the listed wordings are. (These were "must not match" lines before; they still do not match once the ask is past.)
    [Theory]
    [InlineData("How much does it pay to do that?")]
    [InlineData("what does it pay to be a baker")]
    [InlineData("and what does it pay")]
    [InlineData("yes, but what does it pay")]
    [InlineData("what is the reward for the wolf")]
    [InlineData("is there a reward for it")]
    [InlineData("reward")]
    [InlineData("pay")]
    [InlineData("Any gold in it, Tomas?")]
    [InlineData("what? what does it pay")]
    [InlineData("what does it pay????")]
    [InlineData("what does it pay????, Tomas")]
    [InlineData("Tomas, what does it pay????")]
    [InlineData("what does it pay??, Tomas??")]
    [InlineData("what does tomas it pay")]
    [InlineData("tomas tomas what does it pay")]
    [InlineData("what does it pay, Bertram?")]
    public void APayWordIsTheRewardQuestionOnlyRightAfterAnAsk(string text)
    {
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(text, "Tomas", false));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(text, "Tomas"));
    }

    [Theory]
    [InlineData("How much does it pay?")]
    [InlineData("how much will you pay me")]
    [InlineData("How much is the reward, Tomas?")]
    [InlineData("what's the pay")]
    [InlineData("Do I get paid?")]
    [InlineData("is there any reward")]
    public void TheHowMuchWordingsAreRewardQuestionsInEitherStanding(string text)
    {
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(text, "Tomas", false));
    }

    [Theory]
    // near misses and longer sentences
    [InlineData("what shall I tell the guard")]
    [InlineData("what should I tell them about you")]
    [InlineData("remind me of the way to Vesper")]
    [InlineData("what did you ask the smith")]
    [InlineData("tell me again about the harvest")]
    [InlineData("what")]
    [InlineData("again")]
    // a question mark anywhere but the end, more closing marks than three, other marks
    [InlineData("what does it pay;")]
    [InlineData("what does it pay 2")]
    // malformed, non-ASCII, invisible, a line break
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("?")]
    [InlineData("what does it pay\n")]
    [InlineData("what does it pay\u200b")]
    [InlineData("what d\u043ees it pay")]
    // a name in the middle, twice, or somebody else's
    [InlineData("tomas")]
    // the yes/no lists are not questions
    [InlineData("yes")]
    [InlineData("yes?")]
    [InlineData("no thanks")]
    [InlineData("i will")]
    public void TheQuestionsThatMustNotMatch(string text)
    {
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(text, "Tomas", true));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(text, "Tomas", false));
    }

    [Fact]
    public void TheQuestionLimitIsItsOwnAndTheConsentLimitHasNotMoved()
    {
        Assert.Equal((40, 60), (ErrandMatch.MaxLength, ErrandMatch.MaxQuestionLength));
        var longest = "What was it you wanted me to do again, Tomas?";
        Assert.Equal(45, longest.Length);
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question(longest, "Tomas", false));
        var padded = "what does it pay" + new string(' ', 44);                       // 60 characters: read
        Assert.Equal(60, padded.Length);
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question(padded, "Tomas", false));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(padded + " ", "Tomas", false));   // 61: not read at all
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(null, "Tomas", true));
        // the consent lists still stop at 40 and a '?' is still refused; read by its words, a yes may be 60 long
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes" + new string(' ', 38), "Tomas", ErrandMatch.DefaultYes, ErrandMatch.DefaultNo));
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify("yes" + new string(' ', 37), "Tomas", ErrandMatch.DefaultYes, ErrandMatch.DefaultNo));
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify("yes" + new string(' ', 57), "Tomas"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes" + new string(' ', 58), "Tomas"));
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify("yes, I can do that?", "Tomas"));
    }

    // "yes?" is never consent, a question is never consent, and a consent word is never a question - for every entry.
    [Fact]
    public void NoEntryOfOnePathIsEverReadByTheOther()
    {
        foreach (var list in new[] { ErrandMatch.RewardAny, ErrandMatch.RewardPending, ErrandMatch.RemindAny, ErrandMatch.RemindPending })
        {
            foreach (var entry in list)
            {
                foreach (var form in new[] { entry, entry + "?", entry + ".", entry + ", Anna", "Anna, " + entry + "?" })
                {
                    Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(form, "Anna"));
                }
            }
        }

        foreach (var list in new[] { ErrandMatch.DefaultYes, ErrandMatch.DefaultNo })
        {
            foreach (var entry in list)
            {
                foreach (var form in new[] { entry, entry + "?", entry + "!", entry + ", Anna?", "Anna, " + entry })
                {
                    Assert.Equal(ErrandQuestion.None, ErrandMatch.Question(form, "Anna", true));
                }

                Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(entry + "?", "Anna"));
            }
        }
    }

    // A townsperson whose name is a word of ANY of the lists (or a guard word) is never stripped out of a question.
    [Fact]
    public void ANameThatIsAWordOfAnyListIsNeverStrippedFromAQuestion()
    {
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question("remind me", "Me", true));           // not cut down to "remind"
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("me, remind me", "Me", true));
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question("what will you pay", "Pay", false));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("what will you pay, pay", "Pay", false));
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question("tell me again", "Again", true));
        Assert.Equal(ErrandQuestion.Remind, ErrandMatch.Question("say it again", "Will", true));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("will, say it again", "Will", true));  // "will" is a yes word
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("never, what does it pay", "Never", false));
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question("never, what does it pay", "Never", true));   // the pay word, right after an ask
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question("what does it pay, anna", "Anna the Baker", false));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("what does it pay, baker", "Anna the Baker", false));
        Assert.Equal(ErrandQuestion.Reward, ErrandMatch.Question("what does it pay", null, false));
        Assert.Equal(ErrandQuestion.None, ErrandMatch.Question("what does it pay, anna", "Ann-a", false));
    }

    [Fact]
    public void TheQuestionListsAreTheApprovedOnesAndPassTheLoadCheck()
    {
        Assert.Null(ErrandMatch.Validate());
        Assert.Equal((26, 2, 17, 7),
            (ErrandMatch.RewardAny.Length, ErrandMatch.RewardPending.Length, ErrandMatch.RemindAny.Length, ErrandMatch.RemindPending.Length));
        Assert.Contains("what was it you wanted me to do again", ErrandMatch.RemindAny);
        Assert.DoesNotContain("remind me", ErrandMatch.RemindAny);       // broad: pending only
        Assert.DoesNotContain("what do i get", ErrandMatch.RewardAny);
    }

    // The yes/no path is byte for byte what it was: the tidy step it uses does not know '?'.
    [Fact]
    public void TheConsentTidyStepIsUntouched()
    {
        Assert.Equal("yes?", ErrandMatch.Tidy("yes?"));
        Assert.Equal("yes", ErrandMatch.Tidy(" yes!!. "));
        Assert.Equal("yes", ErrandMatch.TidyQuestion("yes?!."));
        Assert.Equal("yes?", ErrandMatch.TidyQuestion("yes????"));
    }

    // The opening line (the owner, 2026-11-25): what counts as after. Wider than
    // the yes list, because nothing is agreed by it.
    [Theory]
    [InlineData("yes")]
    [InlineData("yes?")]
    [InlineData("Sure!")]
    [InlineData("ok")]
    [InlineData("Okay, Tomas")]
    [InlineData("what is it?")]
    [InlineData("What do you need?")]
    [InlineData("go on")]
    [InlineData("who?")]
    [InlineData("that depends")]
    [InlineData("how much does it pay?")]
    [InlineData("what did you want?")]
    // the owner on dev, 2026-11-26: the first of these ended an offer. Read by its words after the opening line.
    [InlineData("Yes, I can do that")]
    [InlineData("Yes, what is it?")]
    [InlineData("yes I have a little time for you today")]
    [InlineData("Aye, tell me of it")]
    [InlineData("Sure, what do you need?")]
    [InlineData("I can do that")]
    [InlineData("I could, what is the job?")]
    [InlineData("I'm listening")]
    [InlineData("Of course, Tomas, go on")]
    [InlineData("Tomas, yes I can")]
    [InlineData("what is the errand")]
    [InlineData("What job?")]
    [InlineData("what are you short of, what stock?")]
    [InlineData("Who should I meet?")]
    [InlineData("what do you have in mind")]
    // the owner on live, 2026-12-02: after the opening line ended the offer.
    [InlineData("will do!")]
    [InlineData("Will do, Tomas")]
    [InlineData("Happy to")]
    [InlineData("I'd be glad to")]
    [InlineData("glad to help")]
    [InlineData("Why not?")]
    [InlineData("Absolutely")]
    [InlineData("what can I do for you?")]
    [InlineData("How can I help?")]
    [InlineData("all right")]
    [InlineData("you bet")]
    [InlineData("let's hear it")]
    [InlineData("with pleasure")]
    [InlineData("anything for you")]
    [InlineData("I'd love to")]
    public void AfterTheOpeningLineTheseMeanGoOn(string text) => Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Opening(text, "Tomas"));

    [Theory]
    [InlineData("no")]
    [InlineData("No thanks.")]
    [InlineData("not today, Tomas")]
    [InlineData("No, I have no time")]
    [InlineData("nay, another day perhaps")]
    public void AfterTheOpeningLineNoIsNo(string text) => Assert.Equal(ErrandAnswer.No, ErrandMatch.Opening(text, "Tomas"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("and how is trade")]
    [InlineData("sure, but later")]
    [InlineData("farewell")]
    [InlineData("ok\nyes")]
    [InlineData("what is the news of the town and of the roads beyond it?")]
    [InlineData("yes but not now")]
    [InlineData("I can not")]
    [InlineData("I cannot today")]
    [InlineData("I am busy")]
    [InlineData("I'm sorry, I must go")]
    [InlineData("maybe later")]
    [InlineData("sure, when I am back, farewell")]
    [InlineData("what a fine day")]
    [InlineData("who is the king?")]
    [InlineData("I must be going")]
    [InlineData("yes yes yes yes yes yes yes yes yes yes yes yes yes yes yes yes")]
    [InlineData("yes 1")]
    [InlineData("will not")]
    [InlineData("happy to, but not today")]
    [InlineData("always busy")]
    [InlineData("why")]
    [InlineData("I'd rather not")]
    public void AfterTheOpeningLineAnythingElseIsOther(string text) =>
        Assert.Equal(ErrandAnswer.Other, ErrandMatch.Opening(text, "Tomas"));

    // The go-on lines that are not on the yes list agree to nothing at the accept step.
    [Theory]
    [InlineData("what is it")]
    [InlineData("go on")]
    [InlineData("perhaps")]
    // 2026-12-02: the wider go-on lists agree to nothing either. (2026-12-05: "absolutely" and "I'd be glad to" were
    // here; they are plain agreements and accept now - ThePlainAgreementsCodexListedAreConsent.)
    [InlineData("why not")]
    [InlineData("what can i do for you")]
    [InlineData("anything for you")]
    [InlineData("I'm listening")]
    [InlineData("happy to see you")]
    [InlineData("will do it later")]
    public void TheGoOnWordsAreNotConsent(string text) => Assert.Equal(ErrandAnswer.Other, ErrandMatch.Classify(text, "Tomas"));

    // the owner on live, 2026-12-02: came to nothing. Once the job has been described these agree to it - whole
    // lines only, with the townsperson's name or a closing mark and nothing else.
    [Theory]
    [InlineData("will do")]
    [InlineData("Will do!")]
    [InlineData("Will do, Tomas.")]
    [InlineData("I'll do that")]
    [InlineData("Happy to, Tomas")]
    [InlineData("glad to")]
    [InlineData("With pleasure!")]
    [InlineData("count me in")]
    // the owner, chat, 2026-12-02:
    [InlineData("sure")]
    [InlineData("Sure!")]
    [InlineData("ok")]
    [InlineData("Okay, Tomas")]
    [InlineData("I can do that")]
    [InlineData("sure, I can do that")]
    [InlineData("ok, will do")]
    public void PlainAgreementIsConsent(string text) => Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify(text, "Tomas"));

    // Codex "Goods 5" note 1, first half (the owner, chat, 2026-12-05): the 41 plain agreements that came
    // to nothing after a described job. Each in the four forms Codex tried: bare, with '!', with the name after, with
    // the name before.
    private static readonly string[] CodexAgreements =
    [
        "absolutely", "definitely", "indeed", "happily", "willingly", "all right", "alright", "you bet", "my pleasure",
        "I'd be glad to", "I'd be happy to", "I would be glad to", "I would be happy to", "I am happy to",
        "I'm happy to", "I am glad to", "I'm glad to", "I'd love to", "I would love to", "happy to help",
        "glad to help", "I'll help", "I will help", "I agree", "agreed", "deal", "it's a deal", "I accept the job",
        "I accept the errand", "I'll take it", "I will take it", "yeah", "yep", "yup", "yea", "right away",
        "I'll get it done", "I will get it done", "on it", "I'm on it", "leave it to me"
    ];

    [Fact]
    public void ThePlainAgreementsCodexListedAreConsent()
    {
        Assert.Equal(41, CodexAgreements.Length);
        foreach (var phrase in CodexAgreements)
        {
            foreach (var said in new[] { phrase, phrase + "!", phrase + ", Tomas", "Tomas, " + phrase })
            {
                Assert.True(ErrandMatch.Classify(said, "Tomas") == ErrandAnswer.Yes, said);
                Assert.True(ErrandMatch.Opening(said, "Tomas") == ErrandAnswer.Yes, "opening: " + said);
            }

            // and with its '?' it is still never consent
            Assert.True(ErrandMatch.Classify(phrase + "?", "Tomas") == ErrandAnswer.Other, phrase + "?");
        }
    }

    // Second half: the 14 question tails, after each word a longer yes may start with. 70 of these (yes, aye, sure,
    // ok, okay) were read as a yes before 2026-12-05. With or without the '?', none is consent.
    private static readonly string[] QuestionTails =
    [
        "can you do it", "could you do it", "will you do it", "would you do it", "can you help me",
        "could you help me", "will you help me", "would you help me", "can I do it", "could I do it", "will I do it",
        "do you have time", "will you take the job", "can you carry the message"
    ];

    [Fact]
    public void AQuestionTypedWithoutItsMarkIsNotConsent()
    {
        Assert.Equal(14, QuestionTails.Length);
        var count = 0;
        foreach (var first in ErrandMatch.LooseYesFirst)
        {
            foreach (var tail in QuestionTails)
            {
                foreach (var said in new[] { $"{first}, {tail}", $"{first} {tail}", $"{first}, {tail}?", $"Tomas, {first}, {tail}" })
                {
                    Assert.True(ErrandMatch.Classify(said, "Tomas") == ErrandAnswer.Other, said);
                    count++;
                }
            }
        }

        Assert.Equal(ErrandMatch.LooseYesFirst.Length * 14 * 4, count);

        // the control: with the rule's own words turned round, the same words agree - so the cases above were
        // turned away by their order and by nothing else
        foreach (var said in new[]
                 {
                     "sure, I can do it", "ok, I could do it", "yes, I will do it", "okay, I would do it",
                     "aye, I can help you", "yes, I do have time", "sure, I will take the job",
                     "ok, I can carry the message", "yeah, I can help", "yep, I will do it for you"
                 })
        {
            Assert.True(ErrandMatch.Classify(said, "Tomas") == ErrandAnswer.Yes, said);
        }

        // after the OPENING line such a question still means go on: nothing is agreed there
        Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Opening("sure, can you help me", "Tomas"));
    }

    [Theory]
    // Codex's paired control
    [InlineData("sure, I can do that", ErrandAnswer.Yes)]
    [InlineData("sure, can you do that", ErrandAnswer.Other)]
    // a subject before the verb is not a question, whatever follows it
    [InlineData("yes I will, I can do that", ErrandAnswer.Yes)]
    [InlineData("aye, that will I", ErrandAnswer.Yes)]
    [InlineData("yes, that I can do", ErrandAnswer.Yes)]
    [InlineData("yes I do, you can count me in", ErrandAnswer.Yes)]
    [InlineData("ok, I will do it for you", ErrandAnswer.Yes)]
    // a question after a real yes is still a question
    [InlineData("yes I will, will you be glad", ErrandAnswer.Other)]
    [InlineData("sure, have you time now", ErrandAnswer.Other)]
    [InlineData("ok, am I able to do it", ErrandAnswer.Other)]
    [InlineData("yes, shall I do it now", ErrandAnswer.Other)]
    // the new first words: a longer yes, and still no yes with a condition
    [InlineData("yeah, I can do that", ErrandAnswer.Yes)]
    [InlineData("Yep, will do!", ErrandAnswer.Yes)]
    [InlineData("Absolutely, I'd be glad to", ErrandAnswer.Yes)]
    [InlineData("alright, I'll take it", ErrandAnswer.Yes)]
    [InlineData("yes, I'm on it", ErrandAnswer.Yes)]
    [InlineData("sure thing", ErrandAnswer.Yes)]
    [InlineData("Sure thing, Tomas!", ErrandAnswer.Yes)]
    [InlineData("yeah, but later", ErrandAnswer.Other)]
    [InlineData("yeah, I know her", ErrandAnswer.Other)]
    [InlineData("alright, maybe tomorrow", ErrandAnswer.Other)]
    [InlineData("ok, leave me be", ErrandAnswer.Other)]
    [InlineData("deal with it", ErrandAnswer.Other)]
    [InlineData("right", ErrandAnswer.Other)]
    [InlineData("I'd rather not", ErrandAnswer.Other)]
    public void TheWordOrderRuleAndTheNewFirstWords(string text, ErrandAnswer expected) =>
        Assert.Equal(expected, ErrandMatch.Classify(text, "Tomas"));
    // the owner on dev, 2026-12-18: a fat finger must not lose a quest.
    [Theory]
    [InlineData("yes'")]
    [InlineData("Yes;")]
    [InlineData("yes]")]
    [InlineData("yes[")]
    [InlineData("yes\\\\")]
    [InlineData("yes`")]
    [InlineData("yes.'")]
    [InlineData("yes'.")]
    [InlineData("yes!;")]
    [InlineData("aye'")]
    [InlineData("i will'")]
    [InlineData("yse")]
    [InlineData("YESS")]
    [InlineData("yees")]
    [InlineData("tes")]
    [InlineData("ues")]
    [InlineData("Tomas, yse")]
    [InlineData("yse'")]
    public void AFatFingeredYesIsAYes(string text) => Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Classify(text, "Tomas"));

    [Theory]
    [InlineData("yes/")]          // the '?' key without shift: never consent
    [InlineData("yes?")]
    [InlineData("yes''''")]       // more than a slip
    [InlineData("yes;;;;")]
    [InlineData("yew")]           // a real word, left out
    [InlineData("yet")]
    [InlineData("hes")]
    [InlineData("ye")]
    [InlineData("yse, but later")]
    [InlineData("'yes")]          // only at the end
    public void NotEverythingNearAYesIsAYes(string text) => Assert.NotEqual(ErrandAnswer.Yes, ErrandMatch.Classify(text, "Tomas"));

    [Theory]
    [InlineData("no'")]
    [InlineData("Nay;")]
    public void AFatFingeredNoIsStillANo(string text) => Assert.Equal(ErrandAnswer.No, ErrandMatch.Classify(text, "Tomas"));

    [Fact]
    public void AtTheOpeningLineToo() => Assert.Equal(ErrandAnswer.Yes, ErrandMatch.Opening("yes'", "Tomas"));
}
