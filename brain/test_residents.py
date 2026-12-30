import unittest

import residents


class Describe(unittest.TestCase):
    def test_plain_note(self):
        self.assertEqual(residents.describe({"note": "You fish from Cove."}), "You fish from Cove.")

    def test_refused_whole(self):
        for raw in (None, "x", [], {}, {"note": ""}, {"note": 5}, {"note": "ok", "extra": 1},
                    {"note": "Bad <tag>"}, {"note": "x" * 801}, {"note": "\nnewline"}):
            self.assertIsNone(residents.describe(raw), raw)

    def test_block(self):
        self.assertEqual(residents.block("You fish."), "Who you are: You fish.")


if __name__ == "__main__":
    unittest.main()
