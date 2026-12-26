"""Supply runs, the brain side: who a crate may go to, its sentences, the readiness flag and the completion record. No
model, no database but a throwaway one, no network."""
import copy
import os
import tempfile
import unittest

import decency
import errands
import errands_text
import memory
import supply

TABLES = {"cousin": {"fingerprint": "a"}, "contact": {"fingerprint": "b"}}


def uid(n):
    return f"{n:08d}-2222-3333-4444-555555555555"


HEALER, HERBALIST, BLACKSMITH, WANDERER, YEW_HEALER, MAGE, MASTER, FELUCCA = (uid(n) for n in range(1, 9))
SVET, AUTUMN, OTHER = uid(21), uid(22), uid(23)
CHAR = uid(99)
TOWNS = {
    ("Trammel", "Moonglow"): [(HEALER, "Walker", "healer"), (HERBALIST, "Fern", "herbalist"), (BLACKSMITH, "Sam", "blacksmith"),
                              (WANDERER, "Roam", "wandering healer")],
    ("Trammel", "Britain"): [(MAGE, "Anna", "mage"), (MASTER, "Odo", "mage guildmaster")],
    ("Trammel", "Yew"): [(YEW_HEALER, "Ivy", "healer")],
    ("Felucca", "Moonglow"): [(FELUCCA, "Tess", "healer")],
}
POSTS = {("Trammel", "Deceit"): [(SVET, "Svetlana", 1, "Moonglow"), (AUTUMN, "Autumn", 2, "Moonglow"), (OTHER, "Zed", 3, "Vesper")]}


class Held:
    def __init__(self):
        self.towns = {k: tuple({"id": i, "name": n, "role": r, "kind": "resident", "sex": "man"} for i, n, r in v)
                      for k, v in TOWNS.items()}
        self.posts = {k: tuple({"id": i, "name": n, "role": "healer", "level": l, "supply": s} for i, n, l, s in v)
                      for k, v in POSTS.items()}

    def people(self, map_, town):
        return self.towns.get((map_, town), ())

    def where(self, pid):
        return next(((m, t, p) for (m, t), ps in self.towns.items() for p in ps if p["id"] == pid), None)


def world(held=None, avoid=()):
    return errands.World(None, held or Held(), TABLES, errands_text.load(), avoid=avoid)


def ask(sender, seed="t1", w=None, ok=None, **k):
    return errands.prove(w or world(), dict({"step": "ask", "kind": "box", "supply": True, "sender": sender, "seed": seed}, **k), ok)


def accept(p, seed="t1", w=None, **k):
    return errands.prove(w or world(), dict({"step": "accept", "kind": "box", "route": "supply", "sender": p["sender"],
                                             "receiver": p["receiver"], "about": None, "line_key": None, "seed": seed}, **k))


def event(route, seq=1):
    return {"event_id": f"1-{seq}", "epoch": 1, "seq": seq, "kind": "errand_done", "schema": memory.SCHEMA_VERSION,
            "npc_id": HEALER, "char_id": CHAR, "at_utc": "2026-12-17T21:00:00Z",
            "facts": {"v": 1, "errand": seq, "kind": "box", "route": route, "sender_id": HEALER, "sender_map": "Trammel",
                      "sender_town": "Moonglow", "receiver_id": SVET, "receiver_map": "Trammel", "receiver_town": "Deceit",
                      "played": 10, "memory": 10, "day": "2026-12-17", "head_start": False}}


class Supply(unittest.TestCase):
    def test_a_moonglow_healer_sends_only_to_the_posts_moonglow_supplies(self):
        got = {ask(HEALER, f"s{i}")["receiver"] for i in range(60)}
        self.assertEqual(got, {SVET, AUTUMN})                 # never Zed, whose post another town supplies

    def test_a_run_to_a_post_holds_every_fact_the_shard_needs(self):
        p = ask(HEALER)
        self.assertEqual((p["kind"], p["route"], p["receiver_map"], p["receiver_town"], p["sender_town"], p["band"]),
                         ("box", "supply", "Trammel", "Deceit", "Moonglow", "far"))
        self.assertEqual(p["sign"], "candle")
        self.assertIn(p["cargo"], ("clean bandages", "blankets"))
        self.assertEqual(p["level"], {SVET: 1, AUTUMN: 2}[p["receiver"]])
        for k in ("opening_line", "ask_line", "yes_line", "no_line", "wait_line", "thanks_line"):
            self.assertTrue(p[k])

    def test_the_yes_proves_the_same_run_with_the_same_words(self):
        for sender in (HEALER, HERBALIST):
            for i in range(60):
                a = ask(sender, f"s{i}")
                b = accept(a, f"s{i}")
                self.assertIsNotNone(b, (sender, i))
                for k in ("digest", "cargo", "yes_line", "wait_line", "thanks_line", "receiver", "receiver_town"):
                    self.assertEqual(a[k], b[k], (sender, i, k))

    def test_a_herbalist_sends_to_the_dungeon_and_to_britain(self):
        ends = [ask(HERBALIST, f"s{i}")["receiver_town"] for i in range(80)]
        self.assertEqual(set(ends), {"Deceit", "Britain"})
        self.assertGreater(ends.count("Deceit"), 20)          # picked by place first: neither crowds the other out
        self.assertEqual({ask(HERBALIST, f"s{i}", supply_post=False)["receiver_town"] for i in range(40)}, {"Britain"})

    def test_who_never_sends_one(self):
        for who in (BLACKSMITH, WANDERER, FELUCCA, SVET, uid(77)):
            self.assertIsNone(ask(who), who)
        self.assertIsNotNone(ask(HEALER))                     # positive control
        self.assertIsNone(ask(HEALER, supply_post=False))     # a healer's only route is the dungeon

    def test_a_yes_is_refused_when_the_facts_no_longer_hold(self):
        p = ask(HEALER)
        self.assertIsNotNone(accept(p))
        self.assertIsNone(accept(dict(p, receiver=OTHER)))
        self.assertIsNone(accept(dict(p, receiver=MAGE)))
        self.assertIsNone(accept(dict(p, sender=BLACKSMITH)))
        gone = Held()
        gone.posts = {}
        self.assertIsNone(accept(p, w=world(gone)))
        moved = Held()
        moved.towns[("Trammel", "Moonglow")] = ()
        self.assertIsNone(accept(p, w=world(moved)))
        none = world()
        none.held = None                                      # the town list is not usable for this turn
        self.assertIsNone(accept(p, w=none))
        self.assertIsNone(ask(HEALER, w=none))

    def test_a_withheld_name_or_a_refused_sentence_means_no_run(self):
        self.assertEqual({ask(HEALER, f"s{i}", w=world(avoid=["Svetlana"]))["receiver"] for i in range(40)}, {AUTUMN})
        self.assertIsNone(ask(HEALER, ok=lambda t: "crate" not in t))

    def test_an_ordinary_box_never_becomes_a_supply_run(self):
        self.assertIsNone(errands.prove(world(), {"step": "accept", "kind": "box", "route": "cousin", "sender": HEALER,
                                                  "receiver": SVET, "seed": "t1"}))

    def test_every_sentence_of_every_route_can_be_said(self):
        """Each line with each route's values: whole, under the limit, past the house rule, no slot left."""
        d, limit = supply.load(), errands_text.load()["speech_max"]
        n = 0
        for r in d["routes"]:
            kind, chapter = "post" if "post" in r else "town", r.get("chapter")
            for cargo in r["cargo"]:
                vals = {"S": "Bartholomew", "S_town": r["from"], "R": "Svetlana", "town": r.get("post") or r["town"],
                        "cargo": d["cargo"][cargo], "a_trade": "a healer guildmistress", "level": "second",
                        "chapter": chapter, "sign": d["chapters"][chapter]["sign"] if chapter else None}
                for g in supply.GROUPS:
                    for line in d[g]:
                        if line["to"] != kind or (line.get("chapter") and not chapter) or line.get("cargo") not in (None, cargo):
                            continue
                        text = errands_text.fill(line["text"], vals, limit)
                        self.assertFalse(decency.check(text), text)
                        n += 1
        self.assertGreater(n, 150)

    def test_the_data_file_is_refused_for_each_kind_of_fault(self):
        good = supply.load()
        self.assertTrue(supply.check(good))

        def bad(change):
            d = copy.deepcopy(good)
            change(d)
            with self.assertRaises(errands_text.Refused):
                supply.check(d)
        bad(lambda d: d.update(supply_version=True))
        bad(lambda d: d["ask"][0].update(text="Take this for 5 days."))
        bad(lambda d: d["ask"][0].update(text="There is gold in it."))
        bad(lambda d: d["thanks"][0].update(text="Thank {R}."))
        bad(lambda d: d["ask"][4].update(text="Down to the {level} level."))
        bad(lambda d: d["ask"][0].update(text="From the {chapter} Chapter."))
        bad(lambda d: d["ask"][1].update(key=d["ask"][0]["key"]))
        bad(lambda d: d["routes"][0].update(cargo=["nothing"]))
        bad(lambda d: d["routes"][0].update(town="Yew"))
        bad(lambda d: d["routes"][1].update(id=d["routes"][0]["id"]))
        bad(lambda d: d["cargo"].update(bread="gold"))
        bad(lambda d: d.update(yes=[r for r in d["yes"] if r["to"] == "town"]))

    def test_readiness_says_supply_apart_from_boxes(self):
        r = errands.readiness(TABLES, errands_text.load(), "h", "h")
        self.assertEqual((r["box"], r["supply"]), (1, 1))
        with tempfile.TemporaryDirectory() as t:
            was, supply.PATH = supply.PATH, os.path.join(t, "none.json")
            try:
                supply.load.__defaults__ = (supply.PATH,)
                self.assertEqual(errands.readiness(TABLES, errands_text.load(), "h", "h")["supply"], 0)
                self.assertIsNone(ask(HEALER))
            finally:
                supply.PATH = was
                supply.load.__defaults__ = (was,)
        self.assertEqual(supply.ready(), 1)

    def test_a_finished_run_is_accepted_and_an_unknown_route_is_still_set_aside(self):
        """Codex "Dungeon Healers 3" F01: the live brain of 2026-12-17 set the first of these aside, for good."""
        with tempfile.TemporaryDirectory() as t:
            led = memory.Ledger(os.path.join(t, "m.db"))
            acked, rejected = led.ingest([event("supply", 1), event("post", 2)])
            self.assertEqual((sorted(acked), rejected), (["1-1", "1-2"], []))
            self.assertEqual(led.errand_set_aside(["1-1", "1-2"]), ["1-2"])
            self.assertEqual([x["route"] for x in led.errands_done(char_id=CHAR)], ["supply"])



class StrictData(unittest.TestCase):
    """Codex Dungeon Healers 5 (H5-N01)."""

    def test_a_route_list_given_as_a_bare_string_is_refused(self):
        import copy
        d = copy.deepcopy(supply.load())
        d["routes"][0]["trades"] = "healer"
        with self.assertRaises(errands_text.Refused):
            supply.check(d)

    def test_a_cargo_name_with_a_trailing_newline_is_refused(self):
        import copy
        d = copy.deepcopy(supply.load())
        key = next(iter(d["cargo"]))
        d["cargo"][key] += "\n"
        with self.assertRaises(errands_text.Refused):
            supply.check(d)

if __name__ == "__main__":
    unittest.main()
