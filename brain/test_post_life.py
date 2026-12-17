"""Dungeon healers piece 2: the stored life of a person at a post and their one cousin in town.
Run: python3 -m unittest test_post_life"""
import hashlib
import json
import os
import tempfile
import unittest

import errands_people
import memory
import people_store
import post_life
import townroster


def pid(i):
    return f"{i:08d}-1111-4111-8111-111111111111"


def held_of(towns, posts):
    content = json.dumps({"towns": towns, "posts": posts}, separators=(",", ":"))
    h = hashlib.sha256(content.encode()).hexdigest()
    t, by, p, pby = townroster.parse_all(content, h)
    return townroster.Held(h, 1, 1, t, by, "x", content, p, pby)


def post_person(i, name, sex="man", level=2, home="Moonglow", fixed=False):
    return {"id": pid(i), "name": name, "role": "healer", "sex": sex, "level": level, "home": home,
            "supply": "Moonglow", "fixed": fixed}


def resident(i, name, role="tailor", sex="woman"):
    return {"id": pid(i), "name": name, "role": role, "sex": sex, "kind": "resident", "home": None}


POSTS = [{"map": "Trammel", "place": "Deceit", "people": [
    post_person(50, "Svetlana", "woman", 1, "Delucia", fixed=True), post_person(51, "Bram"),
    post_person(52, "Deb", "woman", 3), post_person(53, "Autumn", "woman", 4)]}]
TOWNS = [{"map": "Trammel", "town": "Moonglow", "people": [resident(i, n) for i, n in
                                                           ((1, "Mady"), (2, "Anna"), (3, "Dara"), (4, "Bryn"))]},
         {"map": "Trammel", "town": "Delucia", "people": [resident(10, "Corwin", "smith", "man")]},
         {"map": "Felucca", "town": "Moonglow", "people": [resident(20, "Garrick", "smith", "man")]}]


class Base(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.led = memory.Ledger(os.path.join(self.dir.name, "m.db"))
        assert self.led.reconcile(1, 0, 0)[0] in ("ok", "fresh")
        people_store.ensure_tables(self.led)
        import backgrounds
        backgrounds.ensure_table(self.led)
        with self.led.lock:
            errands_people.ensure_tables(self.led.db)
            post_life.ensure_tables(self.led.db)
        self.held = held_of(TOWNS, POSTS)
        for t in TOWNS:
            for p in t["people"]:
                self.store(p, t["map"], t["town"], 40)

    def tearDown(self):
        self.led.db.close()
        self.led.rdb.close()
        self.dir.cleanup()

    def store(self, p, map_, town, age, status="resolved", bg=None):
        rec = {"id": p["id"], "map": map_, "town": town, "status": status, "age": age, "sex": p["sex"], "role": p["role"], "bg": bg}
        self.led.db.execute("INSERT OR REPLACE INTO people_person (person_id, map, town, status, record, built_utc) "
                            "VALUES (?, ?, ?, ?, ?, 'x')", (p["id"], map_, town, status, json.dumps(rec)))

    def rows(self, table):
        return [tuple(r) for r in self.led.db.execute(f"SELECT * FROM {table} ORDER BY 1").fetchall()]


class Lives(Base):
    def test_every_person_at_a_post_gets_one_life_and_a_second_pass_changes_nothing(self):
        town_before = self.rows("people_person")
        self.assertEqual(post_life.build_all(self.led, self.held, 1), {"built": 4})
        first = self.rows("people_post")
        self.assertEqual(len(first), 4)
        self.assertEqual(post_life.build_all(self.led, self.held, 1, now=None), {"already": 4})
        self.assertEqual(self.rows("people_post"), first)                 # byte for byte
        self.assertEqual(self.rows("people_person"), town_before)         # no town table is written
        for t in ("people_town", "people_offstage", "people_tie", "people_household", "npc_backgrounds", "people_cousin"):
            self.assertEqual(self.rows(t), [])

    def test_a_life_is_never_rebuilt_even_if_the_listed_facts_change(self):
        post_life.build_all(self.led, self.held, 1)
        first = self.rows("people_post")
        moved = json.loads(json.dumps(POSTS))
        moved[0]["people"][1].update(home="Vesper", level=4, name="Other")
        post_life.build_all(self.led, held_of(TOWNS, moved), 1)
        self.assertEqual(self.rows("people_post"), first)
        self.assertEqual(post_life.get(self.led, pid(51))["home"], "Moonglow")   # the home it was built with

    def test_nothing_is_written_without_a_reconciled_session(self):
        self.assertEqual(post_life.build_all(self.led, self.held, None), {"not-reconciled": 4})
        self.assertEqual(post_life.build_all(self.led, self.held, 2), {"not-reconciled": 4})   # another session's number
        self.assertEqual(self.rows("people_post"), [])

    def test_a_fixed_past_gets_an_age_and_years_only(self):
        post_life.build_all(self.led, self.held, 1)
        rec = post_life.get(self.led, pid(50))["record"]
        self.assertTrue(rec["fixed"])
        self.assertEqual((rec["marital"], rec["kin"]), (None, []))
        text = post_life.lines(post_life.get(self.led, pid(50)))
        self.assertIn("kept this post for", text)
        for word in ("born", "married", "Delucia", "Moonglow", "brother", "sister", "mother", "father", "son", "daughter"):
            self.assertNotIn(word, text)

    def test_generated_lives_are_sound_and_post_shaped(self):
        names, _ = post_life._names()
        seen = set()
        for i in range(400):
            sex = ("man", "woman")[i % 2]
            rec = post_life.generate(pid(1000 + i), {"name": "Bram", "sex": sex, "fixed": False}, names, taken=["Deb", "Autumn"])
            self.assertEqual(post_life.audit(rec), [], rec)
            self.assertLessEqual(rec["years_post"], rec["age"] - post_life.START_MIN)
            kin = {k["rel"] for k in rec["kin"]}
            self.assertEqual("spouse" in kin, rec["marital"] == "married")
            if "child" in kin:
                self.assertGreaterEqual(rec["age"], post_life.CHILD_MIN_AGE)
                self.assertNotEqual(rec["marital"], "single")
            if "parent" in kin:
                self.assertLessEqual(rec["age"], post_life.PARENT_MAX_AGE)
            for k in rec["kin"]:
                self.assertNotIn(k["name"].lower(), ("bram", "deb", "autumn"))
                if k["rel"] == "spouse":
                    self.assertNotEqual(k["sex"], sex)
            seen.add(rec["marital"])
            text = post_life.lines({"home": "Moonglow", "record": rec})
            self.assertIn("born in Moonglow", text)
            self.assertIn("sleep at your post", text)
            for word in ("house", "street", "neighbour", "lives with you"):
                self.assertNotIn(word, text)
            self.assertEqual(rec, post_life.generate(pid(1000 + i), {"name": "Bram", "sex": sex, "fixed": False}, names,
                                                     taken=["Deb", "Autumn"]))      # the same id, the same life
        self.assertEqual(seen, {"single", "widowed", "married"})

    def test_a_relative_whose_name_arrives_on_the_request_is_left_out(self):
        names, _ = post_life._names()
        rec = next(r for r in (post_life.generate(pid(2000 + i), {"name": "Bram", "sex": "man", "fixed": False}, names)
                               for i in range(200)) if r["marital"] == "married" and len(r["kin"]) == 2)
        spouse = rec["kin"][0]["name"]
        text = post_life.lines({"home": "Moonglow", "record": rec}, avoid=[spouse + " the Bold"])
        self.assertNotIn(spouse, text)
        self.assertIn("You are married", text)          # still married, just not named this turn
        self.assertIn(rec["kin"][1]["name"], text)

    def test_someone_with_a_town_life_or_a_town_past_is_left_alone(self):
        self.store(POSTS[0]["people"][1], "Trammel", "Vesper", 44)
        self.led.db.execute("INSERT INTO npc_backgrounds (npc_id, town, home_id, life_id, event_id, assigned_utc) "
                            "VALUES (?, 'Vesper', 'h', 'l', 'e', 'x')", (pid(52),))
        self.assertEqual(post_life.build_all(self.led, self.held, 1), {"built": 2, "has-a-town-life": 2})
        self.assertIsNone(post_life.get(self.led, pid(51)))
        self.assertIsNone(post_life.get(self.led, pid(52)))

    def test_a_damaged_or_other_version_row_is_not_used(self):
        post_life.build_all(self.led, self.held, 1)
        self.led.db.execute("UPDATE people_post SET record = '{\"age\": 5}' WHERE person_id = ?", (pid(51),))
        self.led.db.execute("UPDATE people_post SET rules_version = 'post-9' WHERE person_id = ?", (pid(52),))
        self.assertIsNone(post_life.get(self.led, pid(51)))
        self.assertIsNone(post_life.get(self.led, pid(52)))
        self.assertIsNotNone(post_life.get(self.led, pid(53)))
        self.assertIsNone(post_life.get(self.led, pid(1)))          # a town person has no post life


class Cousins(Base):
    def setUp(self):
        super().setUp()
        post_life.build_all(self.led, self.held, 1)
        for p in TOWNS[0]["people"]:                                # ages near every generated life (27 to 64)
            self.store(p, "Trammel", "Moonglow", 45)
        self.store(TOWNS[1]["people"][0], "Trammel", "Delucia", 45)
        self.drawn()

    def drawn(self):     # the town cousin table counts as drawn once its provenance record exists
        with self.led.lock:
            self.led.db.execute("INSERT OR IGNORE INTO people_extra (name, record) VALUES ('cousin', '{}')")
            self.led.db.commit()

    def test_nothing_is_written_unless_the_session_and_the_town_list_are_confirmed(self):
        # Codex Dungeon Healers 4, F01
        for kw, why in ((dict(epoch=None), "not reconciled"), (dict(epoch=7), "not reconciled"),
                        (dict(epoch=1, confirmed=lambda: False), "not confirmed")):
            out = post_life.add_cousin(self.led, self.held, pid(51), kw.pop("epoch"), **kw)
            self.assertEqual(out["outcome"], "none")
            self.assertIn(why, out["reason"])
        self.assertEqual(post_life.add_cousin(self.led, None, pid(51), 1)["outcome"], "none")
        self.assertEqual(self.rows("people_post_cousin"), [])
        self.led.reconcile(2, 0, 0)                                  # a new session: the old one no longer counts
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(51), 1, confirmed=lambda: True)["outcome"], "none")
        self.assertEqual(self.rows("people_post_cousin"), [])
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(51), 2, confirmed=lambda: True)["outcome"], "added")

    def test_no_cousin_before_the_town_cousin_table_is_drawn(self):
        # Codex H4-N01
        with self.led.lock:
            self.led.db.execute("DELETE FROM people_extra")
            self.led.db.commit()
        out = post_life.add_cousin(self.led, self.held, pid(51), 1)
        self.assertEqual((out["outcome"], self.rows("people_post_cousin")), ("none", []))
        self.assertIn("not drawn", out["reason"])

    def test_the_post_side_says_nothing_when_the_speaker_is_not_listed_at_a_post(self):
        # Codex H4-N02
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(51), 1)["outcome"], "added")
        self.assertTrue(post_life.cousin_line_for_post(self.led, self.held, pid(51)))
        self.assertEqual(post_life.cousin_line_for_post(self.led, held_of(TOWNS, []), pid(51)), "")

    def test_one_cousin_from_the_home_town_written_once(self):
        legacy = self.rows("people_cousin")
        out = post_life.add_cousin(self.led, self.held, pid(51), 1)
        self.assertEqual((out["outcome"], out["town"]), ("added", "Moonglow"))
        self.assertIn(out["cousin"], [pid(i) for i in (1, 2, 3, 4)])
        again = post_life.add_cousin(self.led, self.held, pid(51), 1)
        self.assertEqual((again["outcome"], again["cousin"]), ("already", out["cousin"]))
        self.assertEqual(len(self.rows("people_post_cousin")), 1)
        self.assertEqual(self.rows("people_cousin"), legacy)        # the pinned table is not touched

    def test_the_fixed_person_gets_a_cousin_in_their_own_home_town(self):
        out = post_life.add_cousin(self.led, self.held, pid(50), 1)
        self.assertEqual((out["outcome"], out["town"], out["cousin"]), ("added", "Delucia", pid(10)))

    def test_nobody_is_the_cousin_of_two_posts_and_legacy_pairs_are_respected(self):
        self.led.db.execute("INSERT INTO people_cousin (a, b, map, town_a, town_b, rules_version) VALUES (?, ?, 'Trammel', 'Moonglow', 'Delucia', 1)",
                            (pid(1), pid(10)))
        got = [post_life.add_cousin(self.led, self.held, pid(i), 1) for i in (51, 52, 53)]
        self.assertEqual([g["outcome"] for g in got], ["added"] * 3)
        self.assertEqual(sorted(g["cousin"] for g in got), [pid(2), pid(3), pid(4)])    # never pid(1): already paired
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(50), 1)["outcome"], "none")   # Delucia's one is paired

    def test_who_does_not_fit_is_never_picked(self):
        self.store(TOWNS[0]["people"][0], "Trammel", "Moonglow", 45, status="unresolved")
        self.store(TOWNS[0]["people"][1], "Trammel", "Moonglow", 110)                    # outside the age gap
        self.store(TOWNS[0]["people"][2], "Trammel", "Vesper", 45)                       # the stored life is another town's
        self.store(TOWNS[0]["people"][3], "Trammel", "Moonglow", 45, bg={"unreadable": True})   # a past that cannot be read
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(51), 1)["outcome"], "none")
        self.assertEqual(post_life.add_cousin(self.led, self.held, pid(1), 1)["outcome"], "none")   # not at a post
        self.assertEqual(self.rows("people_post_cousin"), [])

    def test_both_sides_speak_of_it_only_on_a_list_that_holds_them_both(self):
        out = post_life.add_cousin(self.led, self.held, pid(52), 1)
        c = out["cousin"]
        name = self.held.where(c)[2]["name"]
        self.assertEqual(post_life.cousin_line_for_post(self.led, self.held, pid(52)),
                         f"You have a cousin in Moonglow: {name}, who works there as a tailor.")
        self.assertIn("Deb, who keeps the healer's post on the third level of Deceit",
                      post_life.cousin_line_for_town(self.led, self.held, c))
        self.assertEqual(post_life.cousin_line_for_post(self.led, None, pid(52)), "")
        self.assertEqual(post_life.cousin_line_for_town(self.led, None, c), "")
        towns_only = held_of(TOWNS, [])
        self.assertEqual(post_life.cousin_line_for_town(self.led, towns_only, c), "")     # the healer is not listed now
        gone = held_of([t for t in TOWNS if t["town"] != "Moonglow" or t["map"] != "Trammel"], POSTS)
        self.assertEqual(post_life.cousin_line_for_post(self.led, gone, pid(52)), "")     # the cousin is not listed now
        self.assertEqual(post_life.cousin_line_for_post(self.led, self.held, pid(53)), "")  # no cousin given
        self.assertEqual(post_life.cousin_line_for_town(self.led, self.held, pid(20)), "")


class News(Base):
    def test_a_person_at_a_post_hears_the_supply_towns_news_and_nobody_else_does(self):
        known = {"moonglow": "Moonglow", "delucia": "Delucia"}

        def resolve(name):
            return known.get(str(name or "").lower())
        self.assertEqual(post_life.news_town(self.held, pid(50), resolve), "Moonglow")   # supply, not her home Delucia
        self.assertEqual(post_life.news_town(self.held, pid(52), resolve), "Moonglow")
        self.assertIsNone(post_life.news_town(self.held, pid(1), resolve))               # a town person: no second answer
        self.assertIsNone(post_life.news_town(None, pid(52), resolve))                   # no usable list this turn
        self.assertIsNone(post_life.news_town(held_of(TOWNS, []), pid(52), resolve))     # not listed now
        self.assertIsNone(post_life.news_town(self.held, pid(52), lambda name: None))    # a town the rumours do not know
        self.assertIn("word from Moonglow", post_life.news_frame("Moonglow"))


class SmallTalk(unittest.TestCase):
    def test_a_person_at_a_post_never_gets_a_shop_gesture_and_a_town_person_still_can(self):
        import mood
        import posts
        import random
        shop = [x for pool in mood.cfg()["actions"].values() for x in pool if any(w in x for w in mood.SHOP_PROPS)]
        self.assertTrue(shop)                                        # control: the list does hold such gestures
        chance = mood.cfg()["action"]["chance"]
        mood.cfg()["action"]["chance"] = 1.0
        try:
            seen = {False: set(), True: set()}
            for band in mood.cfg()["actions"]:
                for i in range(300):
                    for post in (False, True):
                        seen[post].add(mood.pick_action({"band": band}, f"n{band}{i}{post}", "s", rng=random.Random(i),
                                                        at_post=post))
        finally:
            mood.cfg()["action"]["chance"] = chance
        self.assertTrue(seen[False] & set(shop))
        self.assertFalse(seen[True] & set(shop))
        self.assertTrue(seen[True] - {""})
        self.assertFalse(posts.at_post(None))
        self.assertFalse(posts.at_post("nonsense"))
        self.assertIn("no daylight", posts.lines({"where": "the first level of Deceit", "home": "", "story": "", "company": ""}))


if __name__ == "__main__":
    unittest.main()
