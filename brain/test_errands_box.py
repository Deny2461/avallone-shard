"""Errands build 3 (the locked box), the brain side: who a box may go to, its sentences, the readiness flag and the
completion record. No model, no database, no network."""
import unittest
from unittest import mock

import errands
import errands_text
import memory

TABLES = {"cousin": {"fingerprint": "a"}, "contact": {"fingerprint": "b"}}
SENDER = "11111111-2222-3333-4444-555555555555"
COUSIN = "22222222-2222-3333-4444-555555555555"
NEIGHBOUR = "33333333-2222-3333-4444-555555555555"
MAGE = "44444444-2222-3333-4444-555555555555"
CHAR = "99999999-2222-3333-4444-555555555555"
PEOPLE = {
    SENDER: ("Felucca", "Britain", {"kind": "resident", "name": "Sam", "role": "blacksmith", "sex": "man"}),
    COUSIN: ("Felucca", "Minoc", {"kind": "resident", "name": "Ansel", "role": "tinker", "sex": "man"}),
    NEIGHBOUR: ("Felucca", "Britain", {"kind": "resident", "name": "Wren", "role": "baker", "sex": "woman"}),
    MAGE: ("Felucca", "Wind", {"kind": "resident", "name": "Richard", "role": "innkeeper", "sex": "man"}),
}


class Held:
    def where(self, pid):
        return PEOPLE.get(pid)


def world(lists=None):
    return errands.World(None, Held(), TABLES, lists or errands_text.load())


def facts_for(w, kind, route, sender, receiver, about_id=None):
    """Stands in for the route rules: the cousin pair is true, and so (wrongly, for the test) is a same-town pair."""
    if kind != "word" or route != "cousin" or receiver not in (COUSIN, NEIGHBOUR, MAGE):
        return None
    a, b = sorted((sender, receiver))
    return {"rel": "cousin", "edge": ["cousin", a, b], "about": None, "band": "far"}


def cands(w, sender, intro_offered=False, intro_blocked=()):
    return [("word", "kin", NEIGHBOUR, None), ("ask_after", "kin", NEIGHBOUR, None),
            ("word", "cousin", COUSIN, None), ("ask_after", "cousin", COUSIN, None)]


def event(**facts):
    base = {"v": 1, "errand": 7, "kind": "box", "route": "cousin", "sender_id": SENDER, "sender_map": "Felucca",
            "sender_town": "Britain", "receiver_id": COUSIN, "receiver_map": "Felucca", "receiver_town": "Minoc",
            "played": 10, "memory": 10, "day": "2026-12-07", "head_start": False}
    base.update(facts)
    return {"schema": memory.SCHEMA_VERSION, "npc_id": SENDER, "char_id": CHAR, "at_utc": "2026-12-07T18:00:00Z",
            "facts": base}


@mock.patch.object(errands, "route_facts", facts_for)
@mock.patch.object(errands, "candidates", cands)
class LockedBox(unittest.TestCase):
    def test_the_lists_hold_the_box_lines_and_pass_every_rule(self):
        d = errands_text.load()
        self.assertEqual(d["lists_version"], 2)          # the message lists are untouched: open errands keep their digest
        self.assertEqual(d["goods"]["goods_version"], 1)  # and so are the goods lines
        for name in errands_text.BOX_GROUPS:
            self.assertTrue(d["box"][name])
        self.assertEqual(errands.readiness(TABLES, d, "h", "h")["box"], 1)
        self.assertEqual(errands.readiness(TABLES, {k: v for k, v in d.items() if k != "box"}, "h", "h")["box"], 0)

    def test_a_box_goes_only_to_someone_in_another_town(self):
        self.assertEqual(errands.box_candidates(world(), SENDER), [("cousin", COUSIN, None)])

    def test_a_box_never_goes_to_a_town_the_carrier_may_be_unable_to_enter(self):
        both = lambda w, sender, intro_offered=False, intro_blocked=(): [("word", "cousin", MAGE, None),
                                                                         ("word", "cousin", COUSIN, None)]
        only = lambda w, sender, intro_offered=False, intro_blocked=(): [("word", "cousin", MAGE, None)]
        with mock.patch.object(errands, "candidates", both):
            self.assertEqual(errands.box_candidates(world(), SENDER), [("cousin", COUSIN, None)])
        with mock.patch.object(errands, "candidates", only):
            self.assertEqual(errands.box_candidates(world(), SENDER), [])
            self.assertIsNone(errands.prove(world(), {"step": "ask", "kind": "box", "sender": SENDER, "seed": "t1"}))
        # and a yes that names such a receiver is refused too (the route rules alone would allow it)
        ask = {"kind": "box", "route": "cousin", "sender": SENDER, "seed": "t1"}
        self.assertIsNone(errands.prove(world(), dict(ask, step="accept", receiver=MAGE)))
        self.assertIsNotNone(errands.prove(world(), dict(ask, step="accept", receiver=COUSIN)))   # positive control

    def test_the_ask_picks_the_receiver_and_writes_every_sentence(self):
        p = errands.prove(world(), {"step": "ask", "kind": "box", "sender": SENDER, "seed": "t1"})
        self.assertEqual((p["kind"], p["route"], p["receiver"], p["band"]), ("box", "cousin", COUSIN, "far"))
        self.assertEqual((p["receiver_map"], p["receiver_town"], p["sender_town"]), ("Felucca", "Minoc", "Britain"))
        self.assertIsNone(p["line_key"])
        self.assertEqual(len(p["digest"]), 64)
        self.assertIn("Ansel", p["ask_line"])
        self.assertIn("Minoc", p["ask_line"])
        self.assertIn("Ansel", p["yes_line"])
        self.assertIn("Ansel", p["wait_line"])
        self.assertIn("Sam", p["thanks_line"])
        self.assertTrue(p["no_line"])

    def test_the_yes_proves_the_same_box_again_with_the_same_digest(self):
        ask = errands.prove(world(), {"step": "ask", "kind": "box", "sender": SENDER, "seed": "t1"})
        yes = errands.prove(world(), {"step": "accept", "kind": "box", "route": "cousin", "sender": SENDER,
                                      "receiver": COUSIN, "about": None, "line_key": None, "seed": "t1"})
        self.assertEqual(yes["digest"], ask["digest"])
        self.assertEqual((yes["yes_line"], yes["wait_line"], yes["thanks_line"]),
                         (ask["yes_line"], ask["wait_line"], ask["thanks_line"]))
        self.assertNotIn("ask_line", yes)

    def test_no_box_without_a_receiver_a_seed_a_section_or_another_town(self):
        ok = {"step": "ask", "kind": "box", "sender": SENDER, "seed": "t1"}
        self.assertIsNone(errands.prove(world(), dict(ok, seed="")))
        self.assertIsNone(errands.prove(world({k: v for k, v in errands_text.load().items() if k != "box"}), ok))
        self.assertIsNone(errands.prove(world(), dict(ok, step="deliver")))
        # a named receiver in the sender's own town is refused even when the route itself would hold
        self.assertIsNone(errands.prove(world(), dict(ok, step="accept", route="cousin", receiver=NEIGHBOUR)))
        self.assertIsNone(errands.prove(world(), dict(ok, step="accept", route="kin", receiver=COUSIN)))
        with mock.patch.object(errands, "candidates", lambda *a, **k: [("word", "kin", NEIGHBOUR, None)]):
            self.assertIsNone(errands.prove(world(), ok))

    def test_a_sentence_the_final_check_refuses_means_no_box(self):
        self.assertIsNone(errands.prove(world(), {"step": "ask", "kind": "box", "sender": SENDER, "seed": "t1"},
                                        lambda text: "locked" not in text))

    def test_a_box_line_may_use_only_its_own_slots(self):
        d = errands_text.loads_strict(open(errands_text.PATH, encoding="utf-8").read())
        d["box"]["ask"][0]["text"] = "Take this to {R}. Tell {them} {msg}."
        with self.assertRaises(errands_text.Refused):
            errands_text.check_lists(d)
        d = errands_text.loads_strict(open(errands_text.PATH, encoding="utf-8").read())
        d["box"]["thanks"] = []
        with self.assertRaises(errands_text.Refused):
            errands_text.check_lists(d)

    def test_a_delivered_box_is_a_well_formed_completion(self):
        memory.check_errand(event())
        memory.check_errand(event(route="standin"))
        for bad in (event(route="kin"), event(route="contact"), event(head_start=True), event(receiver_id=SENDER)):
            with self.assertRaises(ValueError):
                memory.check_errand(bad)


if __name__ == "__main__":
    unittest.main()
