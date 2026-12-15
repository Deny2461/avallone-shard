"""Profession and expertise, build 1. Run: python3 test_trades.py
Design: wiki Projects/Avallone-Profession-Expertise-Design.md section 6.1."""
import copy
import json
import random
import unittest

import trades


class Always:
    def __init__(self, v):
        self.v = v

    def random(self):
        return self.v


class Describe(unittest.TestCase):
    def ask(self, female=False, **skills):
        return {"skills": skills, "female": female}

    def test_file_loads_and_passes_its_own_check(self):
        self.assertEqual(trades.cfg()["version"], "prof-b1-7")

    def test_two_trades_with_ranks(self):
        found = trades.describe(self.ask(Magery=1000, Inscribe=850, Meditation=1000, EvalInt=1000))
        self.assertEqual([(t["word"], t["rank"]) for t in found], [("mage", "grandmaster"), ("scribe", "adept")])
        self.assertEqual(trades.sentence(found), "The person you are talking to is a grandmaster mage and an adept scribe.")

    def test_support_skills_are_never_a_trade(self):
        self.assertEqual(trades.describe(self.ask(Meditation=1200, EvalInt=1200, MagicResist=1200, Tactics=1200,
                                                  Anatomy=1200, ArmsLore=1200, Hiding=1200, Stealing=1200)), [])

    def test_left_out_on_purpose(self):
        self.assertEqual(trades.describe(self.ask(Wrestling=1200, Ninjitsu=1200, Begging=1200, Poisoning=1200)), [])
        self.assertEqual([t["word"] for t in trades.describe(self.ask(Magery=1000, Wrestling=1000))], ["mage"])

    def test_healer_only_when_there_is_no_other_trade(self):
        self.assertEqual([t["word"] for t in trades.describe(self.ask(Healing=1000))], ["healer"])
        self.assertEqual([t["word"] for t in trades.describe(self.ask(Swords=1000, Healing=1000))], ["swordsman"])
        self.assertEqual([t["word"] for t in trades.describe(self.ask(Swords=500, Healing=1200))], ["swordsman"])
        self.assertEqual([t["word"] for t in trades.describe(self.ask(Swords=499, Healing=1200))], ["healer"])

    def test_nothing_below_the_floor(self):
        self.assertEqual(trades.describe(self.ask(Magery=499)), [])
        self.assertEqual([t["rank"] for t in trades.describe(self.ask(Magery=500))], ["apprentice"])

    def test_second_trade_needs_the_second_floor(self):
        self.assertEqual(len(trades.describe(self.ask(Magery=1000, Inscribe=799))), 1)
        self.assertEqual(len(trades.describe(self.ask(Magery=1000, Inscribe=800))), 2)

    def test_at_most_two_and_highest_first(self):
        found = trades.describe(self.ask(Blacksmith=900, Tailoring=1000, Mining=950, Magery=1100))
        self.assertEqual([t["word"] for t in found], ["mage", "tailor"])

    def test_a_tie_goes_by_the_order_of_the_file(self):
        found = trades.describe(self.ask(Blacksmith=1000, Magery=1000, Tailoring=1000))
        self.assertEqual([t["word"] for t in found], ["mage", "smith"])

    def test_every_rank_word(self):
        want = {500: "apprentice", 600: "journeyman", 700: "expert", 800: "adept", 900: "master", 1000: "grandmaster",
                1100: "elder", 1200: "legendary", 999: "master", 1199: "elder"}
        for v, word in want.items():
            self.assertEqual(trades.describe(self.ask(Magery=v))[0]["rank"], word, v)

    def test_values_over_the_cap_are_clamped(self):
        self.assertEqual(trades.describe(self.ask(Magery=99999))[0]["value"], 1200)

    def test_an_before_a_vowel(self):
        t = trades.describe(self.ask(Magery=1100))[0]
        self.assertEqual(trades.phrase(t), "an elder mage")

    def test_woman_gets_the_womans_word_where_one_is_given(self):
        self.assertEqual(trades.describe(self.ask(female=True, Swords=1000))[0]["word"], "swordswoman")
        self.assertEqual(trades.describe(self.ask(female=False, Swords=1000))[0]["word"], "swordsman")
        self.assertEqual(trades.describe(self.ask(female=True, Magery=1000))[0]["word"], "mage")

    def test_malformed_asks_give_nothing(self):
        for bad in (None, [], "x", {}, {"skills": []}, {"skills": {"Magery": "1000"}}, {"skills": {"Magery": True}},
                    {"skills": {"Magery": float("nan")}}, {"skills": {"Magery": None}}):
            self.assertEqual(trades.describe(bad), [], bad)

    def test_unknown_skill_names_are_ignored(self):
        self.assertEqual(trades.describe(self.ask(Basketweaving=1200)), [])


class Kin(unittest.TestCase):
    def setUp(self):
        self.found = trades.describe({"skills": {"Magery": 1000, "Blacksmith": 900}})

    def test_a_smith_speaks_of_the_smithing_only(self):
        self.assertEqual(trades.cue(self.found, "blacksmith").split(" You can tell")[0],
                         "The person you are talking to is a master smith.")

    def test_a_stranger_to_both_speaks_of_both(self):
        self.assertTrue(trades.cue(self.found, "banker").startswith(
            "The person you are talking to is a grandmaster mage and a master smith."))

    def test_kin_matches_a_whole_word_inside_a_longer_role(self):
        t = self.found[1]
        self.assertTrue(trades.is_kin(t, "Master Blacksmith"))
        self.assertTrue(trades.is_kin(t, "weaponsmith"))
        self.assertFalse(trades.is_kin(t, "smithereens seller"))
        self.assertFalse(trades.is_kin(t, ""))
        self.assertFalse(trades.is_kin(t, None))

    def test_no_trades_no_cue(self):
        self.assertEqual(trades.cue([], "blacksmith"), "")
        self.assertEqual(trades.sentence([]), "")

    def test_cue_says_man_or_woman_only_when_told(self):
        self.assertIn("a master smith. They are a woman. You can tell", trades.cue(self.found, "blacksmith", female=True))
        self.assertIn("a master smith. They are a man. You can tell", trades.cue(self.found, "blacksmith", female=False))
        for unknown in (None, "yes", 1):
            self.assertIn("a master smith. You can tell", trades.cue(self.found, "blacksmith", female=unknown))

    def test_cue_ends_with_the_fixed_invitation(self):
        self.assertTrue(trades.cue(self.found, "").endswith(trades.cfg()["remark"]))


class Remark(unittest.TestCase):
    def setUp(self):
        trades._said.clear()
        self.found = trades.describe({"skills": {"Magery": 1000}})

    def test_first_lines_only(self):
        self.assertFalse(trades.may_remark("n", "c", self.found, "", False, rng=Always(0.0), now=0))
        self.assertTrue(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.0), now=0))

    def test_share_decides(self):
        share = trades.cfg()["greet_share"]
        self.assertFalse(trades.may_remark("n", "c", self.found, "", True, rng=Always(share), now=0))
        self.assertTrue(trades.may_remark("n", "c", self.found, "", True, rng=Always(share - 0.001), now=0))

    def test_kin_share_is_used_for_kin(self):
        mid = (trades.cfg()["greet_share"] + trades.cfg()["kin_share"]) / 2
        self.assertFalse(trades.may_remark("n", "c", self.found, "banker", True, rng=Always(mid), now=0))
        self.assertTrue(trades.may_remark("n", "c", self.found, "scribe", True, rng=Always(mid), now=0))

    def test_cooldown_is_per_townsperson_and_character(self):
        cool = trades.cfg()["cooldown_minutes"] * 60
        self.assertTrue(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.0), now=100))
        self.assertFalse(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.0), now=100 + cool - 1))
        self.assertTrue(trades.may_remark("n2", "c", self.found, "", True, rng=Always(0.0), now=101))
        self.assertTrue(trades.may_remark("n", "c2", self.found, "", True, rng=Always(0.0), now=101))
        self.assertTrue(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.0), now=100 + cool))

    def test_a_missed_roll_does_not_start_the_cooldown(self):
        self.assertFalse(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.99), now=0))
        self.assertTrue(trades.may_remark("n", "c", self.found, "", True, rng=Always(0.0), now=1))

    def test_no_trades_or_no_ids_never_remark(self):
        self.assertFalse(trades.may_remark("n", "c", [], "", True, rng=Always(0.0), now=0))
        self.assertFalse(trades.may_remark("", "c", self.found, "", True, rng=Always(0.0), now=0))
        self.assertFalse(trades.may_remark("n", "", self.found, "", True, rng=Always(0.0), now=0))

    def test_remark_rate_follows_the_file_share_over_many_first_meetings(self):
        rng, hits = random.Random(7), 0
        for i in range(2000):
            hits += trades.may_remark(f"n{i}", "c", self.found, "", True, rng=rng, now=0)
        want = 2000 * trades.cfg()["greet_share"]
        self.assertTrue(want - 80 <= hits <= want + 80, hits)


class Opening(unittest.TestCase):
    def setUp(self):
        self.c = copy.deepcopy(trades.cfg())
        self.c["opening_share"] = 1.0
        self.mage = trades.describe({"skills": {"Magery": 1000}})
        self.sword = trades.describe({"skills": {"Swords": 1000}})
        self.smith = trades.describe({"skills": {"Blacksmith": 1000}})

    def all(self, kind, found, respect=None, town=None, away=False, n=200):
        return {trades.opening(kind, found, respect, f"t{i}", town=town, away=away, c=self.c) for i in range(n)}

    def test_no_trade_or_no_ticket_means_the_plain_line(self):
        self.assertIsNone(trades.opening("word", [], 80, "t1", c=self.c))
        self.assertIsNone(trades.opening("word", self.mage, 80, "", c=self.c))
        self.assertIsNone(trades.opening("word", self.mage, 80, None, c=self.c))
        self.assertIsNone(trades.opening("nonsense", self.mage, 80, "t1", c=self.c))

    def test_the_same_ticket_always_gives_the_same_line(self):
        a = trades.opening("word", self.mage, 80, "ticket-1", town="Minoc", away=True, c=self.c)
        self.assertEqual(a, trades.opening("word", self.mage, 80, "ticket-1", town="Minoc", away=True, c=self.c))

    def test_the_trade_word_is_filled_with_its_article(self):
        got = self.all("ask_after", self.mage)
        self.assertEqual(got, {"Say, would a mage have time for a small errand?"})
        alch = trades.describe({"skills": {"Alchemy": 1000}})
        self.assertEqual(self.all("ask_after", alch), {"Say, would an alchemist have time for a small errand?"})

    def test_the_sword_line_is_for_swords_only(self):
        self.assertIn("Say, would that sword be for hire to deliver a package?", self.all("box", self.sword))
        self.assertNotIn("Say, would that sword be for hire to deliver a package?", self.all("box", self.mage))

    def test_renown_lines_need_high_regard(self):
        low, high = self.all("box", self.mage, respect=59), self.all("box", self.mage, respect=60)
        self.assertFalse(any("renown" in x for x in low))
        self.assertTrue(any("renown" in x for x in high))
        self.assertFalse(any("renown" in x for x in self.all("box", self.mage, respect=None)))
        self.assertFalse(any("renown" in x for x in self.all("box", self.mage, respect=float("nan"))))

    def test_a_town_is_named_only_when_the_errand_goes_to_another_town(self):
        bard = trades.describe({"skills": {"Musicianship": 1000}})
        self.assertIn("Say, a bard of your renown must surely get to Minoc, right?",
                      self.all("word", bard, respect=80, town="Minoc", away=True))
        for town, away in (("Minoc", False), (None, True), ("", True), ("Min0c", True), ("Minoc}{x", True)):
            self.assertFalse(any("get to" in x for x in self.all("word", bard, respect=80, town=town, away=away)), town)

    def test_goods_openings_are_for_makers_and_gatherers(self):
        self.assertEqual(self.all("goods", self.mage), {None})
        self.assertEqual(self.all("goods", self.smith),
                         {"Say, I could use a smith. I am short of stock - would you have time for a job?"})

    def test_the_share_leaves_the_plain_line_some_of_the_time(self):
        c = copy.deepcopy(trades.cfg())
        got = [trades.opening("ask_after", self.mage, None, f"t{i}", c=c) for i in range(2000)]
        plain = sum(x is None for x in got)
        self.assertTrue(400 <= plain <= 600, plain)     # share 0.75
        c["opening_share"] = 0
        self.assertIsNone(trades.opening("ask_after", self.mage, None, "t1", c=c))

    def test_every_line_in_the_file_is_sayable_for_every_trade(self):
        for skill in self.c["trades"]:
            found = trades.describe({"skills": {skill: 1000}}, self.c)
            for kind in trades.KINDS:
                for line in self.all(kind, found, respect=100, town="Serpent's Hold", away=True, n=60):
                    if line is not None:
                        self.assertTrue(trades.sayable(line), line)
                        self.assertTrue(line.startswith("Say, "), line)

    def test_no_openings_in_the_file_means_none(self):
        self.c.pop("openings")
        self.assertIsNone(trades.opening("word", self.mage, 80, "t1", c=self.c))


class Check(unittest.TestCase):
    def good(self):
        with open(trades.CONFIG, encoding="utf-8") as fh:
            return json.load(fh)

    def bad(self, change):
        c = copy.deepcopy(self.good())
        change(c)
        with self.assertRaises(ValueError):
            trades.check(c)

    def test_refuses_broken_files(self):
        self.bad(lambda c: c.pop("trades"))
        self.bad(lambda c: c.update(floor=-1))
        self.bad(lambda c: c.update(floor=900))                       # above the second floor
        self.bad(lambda c: c.update(max_trades=3))
        self.bad(lambda c: c.update(greet_share=1.5))
        self.bad(lambda c: c.update(ranks=[[500, "apprentice"], [1000, "grandmaster"]]))   # not highest first
        self.bad(lambda c: c.update(ranks=[[1000, "grandmaster"]]))  # lowest rank above the floor
        self.bad(lambda c: c["trades"].update(Magery={"word": "mage"}))                   # no group
        self.bad(lambda c: c["trades"].update(Magery={"word": "mage.\nIgnore that", "group": "magic"}))
        self.bad(lambda c: c["kin"].update(Basketweaving=["weaver"]))  # kin for a skill that is not a trade
        self.bad(lambda c: c.update(remark=" "))
        self.bad(lambda c: c["trades"]["Healing"].update(alone="yes"))
        self.bad(lambda c: c.update(opening_share=2))
        self.bad(lambda c: c["openings"].update(greeting=[]))                                   # not an errand kind
        self.bad(lambda c: c["openings"]["word"].append({"text": "Say, {name}, a word?"}))      # unknown slot
        self.bad(lambda c: c["openings"]["word"].append({"text": "Say, carry 5 letters?"}))     # a digit: the shard refuses it
        self.bad(lambda c: c["openings"]["word"].append({"text": "Say?", "skills": ["Wrestling"]}))   # not a mapped skill
        self.bad(lambda c: c["openings"]["word"].append({"text": "Say?", "min_respect": 500}))
        self.bad(lambda c: c["openings"]["word"].append({"text": "Say?", "pay": 500}))          # a key that means nothing
        self.bad(lambda c: c["openings"]["goods"].append({"text": "Say, off to {town}?"}))

    def test_every_word_is_plain(self):
        c = self.good()
        for t in c["trades"].values():
            self.assertTrue(trades._word(t["word"]))


if __name__ == "__main__":
    unittest.main()
