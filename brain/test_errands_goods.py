"""Errands build 2 (goods orders), the brain side: the sentences of an order, the readiness flag, and the completion
record with no receiver. No model, no database, no network."""
import unittest

import errands
import errands_text
import memory

TABLES = {"cousin": {"fingerprint": "a"}, "contact": {"fingerprint": "b"}}
NPC = "11111111-2222-3333-4444-555555555555"
CHAR = "99999999-2222-3333-4444-555555555555"


class Held:
    def where(self, pid):
        return ("Felucca", "Britain", {"kind": "resident", "name": "Sam", "role": "blacksmith", "sex": "man"}) \
            if pid == NPC else None


def world(lists=None):
    return errands.World(None, Held(), TABLES, lists or errands_text.load())


def event(**facts):
    base = {"v": 2, "errand": 7, "kind": "goods", "route": "order", "sender_id": NPC, "sender_map": "Felucca",
            "sender_town": "Britain", "played": 10, "memory": 10, "day": "2026-11-25", "good": "IronIngot", "amount": 50}
    base.update(facts)
    return {"schema": memory.SCHEMA_VERSION, "npc_id": NPC, "char_id": CHAR, "at_utc": "2026-11-25T18:00:00Z",
            "facts": base}


class GoodsOrders(unittest.TestCase):
    def test_the_lists_hold_the_goods_lines_and_pass_every_rule(self):
        d = errands_text.load()
        self.assertEqual(d["lists_version"], 2)          # the message lists are untouched: open errands keep their digest
        for name in errands_text.GOODS_GROUPS:
            self.assertTrue(d["goods"][name])
        self.assertEqual(errands.readiness(TABLES, d, "h", "h")["goods"], 1)
        self.assertEqual(errands.readiness(TABLES, {k: v for k, v in d.items() if k != "goods"}, "h", "h")["goods"], 0)

    def test_an_ask_carries_every_sentence_the_order_will_say(self):
        p = errands.prove(world(), {"step": "ask", "kind": "goods", "sender": NPC, "goods": "iron ingots", "seed": "t1"})
        self.assertEqual((p["kind"], p["route"], p["sender"], p["good"], p["sender_town"]),
                         ("goods", "order", NPC, "iron ingots", "Britain"))
        for name in ("ask", "no", "yes", "wait", "wrong", "thanks", "bonus", "prize", "fifth"):
            line = p[name + "_line"]
            self.assertFalse(errands_text.DIGIT.search(line) or errands_text.COIN.search(line), line)
        self.assertIn("iron ingots", p["ask_line"])
        self.assertIn("the iron ingots", p["wait_line"])
        yes = errands.prove(world(), {"step": "accept", "kind": "goods", "sender": NPC, "goods": "iron ingots", "seed": "t1"})
        self.assertEqual(yes["digest"], p["digest"])     # the same order, proved again at the yes
        self.assertNotIn("ask_line", yes)
        self.assertEqual(yes["thanks_line"], p["thanks_line"])

    def test_a_good_that_is_not_plain_words_or_an_unknown_asker_gets_nothing(self):
        for good in ("500 gold", "Iron Ingots", "x", "iron{S}", "", None, 5, "a" * 40):
            self.assertIsNone(errands.prove(world(), {"step": "ask", "kind": "goods", "sender": NPC, "goods": good,
                                                      "seed": "t1"}), good)
        self.assertIsNone(errands.prove(world(), {"step": "ask", "kind": "goods", "sender": "nobody", "goods": "boards",
                                                  "seed": "t1"}))
        self.assertIsNone(errands.prove(world(), {"step": "deliver", "kind": "goods", "sender": NPC, "goods": "boards",
                                                  "seed": "t1"}))
        self.assertIsNone(errands.prove(world(), {"step": "ask", "kind": "goods", "sender": NPC, "goods": "boards"}))
        d = {k: v for k, v in errands_text.load().items() if k != "goods"}
        self.assertIsNone(errands.prove(world(d), {"step": "ask", "kind": "goods", "sender": NPC, "goods": "boards",
                                                   "seed": "t1"}))

    def test_a_goods_line_with_a_sum_or_a_strange_slot_is_refused(self):
        import copy
        for text in ("Bring me {good} and I will pay you.", "Bring me 50 {good}.", "Bring {R} some {good}."):
            d = copy.deepcopy(errands_text.load())
            d["goods"]["ask"][0]["text"] = text
            with self.assertRaises(errands_text.Refused):
                errands_text.check_lists(d)

    def test_the_completion_record_has_no_receiver_and_is_checked_whole(self):
        memory.check_errand(event())
        for bad in ({"amount": 0}, {"amount": 70000}, {"good": "iron ingots"}, {"sender_id": CHAR}, {"route": "kin"},
                    {"kind": "word"}, {"day": "today"}, {"receiver_id": NPC}, {"played": -1}, {"amount": True}):
            with self.assertRaises(ValueError, msg=bad):
                memory.check_errand(event(**bad))
        missing = event()
        del missing["facts"]["good"]
        with self.assertRaises(ValueError):
            memory.check_errand(missing)


if __name__ == "__main__":
    unittest.main()
