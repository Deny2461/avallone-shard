"""Phase 6 step 1, stage 2: the stored lives of the residents (resident_life.py).
What must never happen: a town table, off-stage record or tie changed; a life written twice or rewritten; a resident
made to be an off-stage relative whose record does not fit; a life beside another life; a write before the session is
reconciled; a relative named who is not there this turn. Run: python3 -m unittest test_resident_life"""
import hashlib
import json
import os
import tempfile
import unittest

import backgrounds
import memory
import people_store
import resident_life
import townroster


def pid(i):
    return f"{i:08d}-2222-4222-8222-222222222222"


def person(i, name, role, sex, kind="resident"):
    return {"id": pid(i), "name": name, "role": role, "sex": sex, "kind": kind, "home": None}


def held_of(towns):
    content = json.dumps({"towns": towns}, separators=(",", ":"))
    h = hashlib.sha256(content.encode()).hexdigest()
    t, by, p, pby = townroster.parse_all(content, h)
    return townroster.Held(h, 1, 1, t, by, "x", content, p, pby)


OWNER = person(1, "Julius", "furtrader", "man")
TOWNS = [{"map": "Trammel", "town": "Cove", "people": [person(10, "Tate", "fisher", "woman"),
                                                      person(11, "Garran", "woodcutter", "man"),
                                                      person(12, "Mara", "banker", "woman", kind="placed")]},
         {"map": "Trammel", "town": "Bucs", "people": [OWNER, person(2, "Hob", "thief", "man")]}]
OFF = "o-aaaaaaaaaaaaaaaa"
OFF_REC = {"id": OFF, "sex": "woman", "alive": True, "age": 42, "name": "Tate", "fate": "F036", "place": "town",
           "place_town": "Cove", "married_here": False}
LIST = {"residents": [
    {"key": "cove-resident-tate", "map": "Trammel", "town": "Cove", "name": "Tate", "sex": "woman", "embodies": OFF,
     "fate": "F036"},
    {"key": "cove-resident-garran", "map": "Trammel", "town": "Cove", "name": "Garran", "sex": "man", "age_min": 30,
     "age_max": 55, "reserved": [{"for": "healer"}, {"for": "open"}]}]}


class Base(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.led = memory.Ledger(os.path.join(self.dir.name, "m.db"))
        assert self.led.reconcile(1, 0, 0)[0] in ("ok", "fresh")
        people_store.ensure_tables(self.led)
        backgrounds.ensure_table(self.led)
        with self.led.lock:
            resident_life.ensure_tables(self.led.db)
        self.held = held_of(TOWNS)
        self.write_list(LIST)
        self.store(OWNER, "Trammel", "Bucs")
        self.off(OFF_REC)
        self.led.db.execute("INSERT INTO people_tie (a, rel, b) VALUES (?, 'sibling', ?)", (OWNER["id"], OFF))

    def tearDown(self):
        resident_life.DATA = "resident_lives.json"
        self.led.db.close()
        self.led.rdb.close()
        self.dir.cleanup()

    def write_list(self, doc):
        path = os.path.join(self.dir.name, "lives.json")
        with open(path, "w") as f:
            json.dump(doc, f)
        resident_life.DATA = path   # an absolute path: os.path.join(HERE, path) is the path itself

    def store(self, p, map_, town):
        rec = {"id": p["id"], "map": map_, "town": town, "status": "resolved", "age": 40, "sex": p["sex"], "role": p["role"]}
        self.led.db.execute("INSERT OR REPLACE INTO people_person (person_id, map, town, status, record, built_utc) "
                            "VALUES (?, ?, ?, 'resolved', ?, 'x')", (p["id"], map_, town, json.dumps(rec)))

    def off(self, rec):
        self.led.db.execute("INSERT OR REPLACE INTO people_offstage (off_id, record) VALUES (?, ?)", (rec["id"], json.dumps(rec)))

    def rows(self, table):
        return [tuple(r) for r in self.led.db.execute(f"SELECT * FROM {table} ORDER BY 1").fetchall()]

    def town_tables(self):
        return {t: self.rows(t) for t in ("people_person", "people_offstage", "people_tie", "people_household",
                                          "people_town", "npc_backgrounds")}


class Lives(Base):
    def test_each_listed_resident_gets_one_life_and_nothing_else_is_written(self):
        before = self.town_tables()
        self.assertEqual(resident_life.build_all(self.led, self.held, 1), {"built": 2})
        self.assertEqual(self.town_tables(), before)
        first = self.rows("people_resident")
        self.assertEqual(len(first), 2)
        self.assertEqual(self.rows("people_resident_embodied"), [(OFF, pid(10), resident_life.RULES_VERSION, first[0][6])])
        # a second pass, even with a changed list, changes nothing
        changed = json.loads(json.dumps(LIST))
        changed["residents"][1]["age_min"] = changed["residents"][1]["age_max"] = 50
        self.write_list(changed)
        self.assertEqual(resident_life.build_all(self.led, self.held, 1), {"already": 2})
        self.assertEqual(self.rows("people_resident"), first)

    def test_nothing_is_written_before_the_session_is_reconciled(self):
        self.assertEqual(resident_life.build_all(self.led, self.held, 99), {"not-reconciled": 2})
        self.assertEqual(resident_life.build_all(self.led, self.held, None), {"not-reconciled": 2})
        self.assertEqual(self.rows("people_resident"), [])

    def test_a_resident_with_another_life_or_a_stored_past_is_left_alone(self):
        backgrounds.assign(self.led, pid(11), "Cove", "woodcutter", "")
        self.assertEqual(resident_life.build_all(self.led, self.held, 1), {"built": 1, "has-another-life": 1})
        self.assertIsNone(resident_life.get(self.led, pid(11)))

    def test_no_guessing_between_two_people_of_one_name_or_with_the_wrong_sex(self):
        towns = json.loads(json.dumps(TOWNS))
        towns[0]["people"].append(person(13, "Garran", "farmer", "man"))
        towns[0]["people"][0]["sex"] = "man"
        out = resident_life.build_all(self.led, held_of(towns), 1)
        self.assertEqual(out, {"not-on-roster": 1, "sex-differs": 1})
        self.assertEqual(self.rows("people_resident"), [])


class Embodied(Base):
    def test_the_off_stage_record_must_fit_the_body(self):
        for change in ({"alive": False}, {"married_here": True}, {"place": "far"}, {"place_town": "Vesper"}, {"fate": "F031"},
                       {"age": 12}, {"name": "Tara"}, {"sex": "man"}):
            with self.subTest(change=change):
                self.off(dict(OFF_REC, **change))
                self.led.db.execute("DELETE FROM people_resident")
                self.led.db.execute("DELETE FROM people_resident_embodied")
                resident_life.build_all(self.led, self.held, 1)
                self.assertIsNone(resident_life.get(self.led, pid(10)))
                self.assertEqual(self.rows("people_resident_embodied"), [])

    def test_a_missing_off_stage_record_or_one_without_family_is_refused(self):
        self.led.db.execute("DELETE FROM people_tie")
        self.assertEqual(resident_life.build_all(self.led, self.held, 1), {"audit-failed": 1, "built": 1})
        self.assertIsNone(resident_life.get(self.led, pid(10)))
        self.led.db.execute("DELETE FROM people_offstage")
        self.led.db.execute("DELETE FROM people_resident")
        self.assertEqual(resident_life.build_all(self.led, self.held, 1)["off-stage-missing"], 1)

    def test_a_family_on_another_facet_with_its_own_copy_of_the_town_is_refused(self):
        towns = json.loads(json.dumps(TOWNS))
        towns[1]["map"] = "Felucca"                                  # the owner's town on Felucca...
        towns.append({"map": "Felucca", "town": "Cove", "people": [person(30, "Bo", "farmer", "man")]})   # ... which has a Cove
        self.assertEqual(resident_life.build_all(self.led, held_of(towns), 1), {"owner-on-other-facet": 1, "built": 1})
        self.assertIsNone(resident_life.get(self.led, pid(10)))
        towns.pop()                                                  # Felucca without a Cove: the family can only mean ours
        self.assertEqual(resident_life.build_all(self.led, held_of(towns), 1), {"built": 1, "already": 1})
        self.assertIsNotNone(resident_life.get(self.led, pid(10)))

    def test_a_family_not_on_the_roster_is_refused(self):
        self.assertEqual(resident_life.build_all(self.led, held_of([TOWNS[0]]), 1), {"owner-not-on-roster": 1, "built": 1})

    def test_each_knows_the_other(self):
        resident_life.build_all(self.led, self.held, 1)
        life = resident_life.get(self.led, pid(10))
        self.assertEqual(life["record"]["age"], 42)
        self.assertIsNone(life["record"]["marital"])   # unsaid: the townsfolk's own records may say otherwise
        text = resident_life.lines(life, self.held)
        self.assertIn("You are a woman, 42 years old, and have lived in Cove for", text)
        self.assertIn("Your brother Julius lives in Bucs, where he is the furtrader.", text)
        self.assertEqual(resident_life.kin_line_for_owner(self.led, self.held, OWNER["id"]),
                         "Your sister Tate lives in Cove, where she is the fisher.")
        self.assertEqual(resident_life.kin_line_for_owner(self.led, self.held, pid(2)), "")

    def test_someone_not_on_this_turns_roster_is_not_spoken_of(self):
        resident_life.build_all(self.led, self.held, 1)
        away = held_of([TOWNS[0]])   # the owner's town is not in this turn's roster
        self.assertNotIn("Julius", resident_life.lines(resident_life.get(self.led, pid(10)), away))
        gone = held_of([TOWNS[1]])   # the resident is not on it
        self.assertEqual(resident_life.kin_line_for_owner(self.led, gone, OWNER["id"]), "")


class Reserved(Base):
    def test_reserved_relatives_are_tagged_and_said_plainly(self):
        resident_life.build_all(self.led, self.held, 1)
        life = resident_life.get(self.led, pid(11))
        kin = life["record"]["kin"]
        self.assertEqual([k["reserved_for"] for k in kin], ["healer", "open"])
        age = life["record"]["age"]
        self.assertEqual(kin[0]["rel"] == "child", age >= 55)   # a future healer is of working age
        self.assertNotEqual(kin[0]["rel"], "parent")
        if any(k["rel"] == "child" for k in kin):
            self.assertEqual(life["record"]["marital"], "widowed")
        self.assertIn(kin[1]["fate"], resident_life.OPEN_FATES)
        town_words = people_store.name_words([p["name"] for p in TOWNS[0]["people"]])
        self.assertFalse({k["name"].lower() for k in kin} & town_words)
        text = resident_life.lines(life, self.held)
        self.assertIn("left to train as a healer and is well spoken of", text)
        self.assertIn(f"lives far from Cove and {kin[1]['fate']}.", text)
        hidden = resident_life.lines(life, self.held, avoid=[kin[0]["name"]])
        self.assertNotIn(kin[0]["name"], hidden)

    def test_healer_relations_follow_the_residents_age(self):
        for lo, hi in ((19, 24), (30, 39), (45, 54), (55, 60), (70, 80)):
            doc = json.loads(json.dumps(LIST))
            doc["residents"] = [dict(doc["residents"][1], age_min=lo, age_max=hi)]
            self.write_list(doc)
            self.led.db.execute("DELETE FROM people_resident")
            self.assertEqual(resident_life.build_all(self.led, self.held, 1), {"built": 1})
            rec = resident_life.get(self.led, pid(11))["record"]
            healer = rec["kin"][0]
            self.assertEqual(healer["rel"] == "child", rec["age"] >= 55, (lo, hi, rec))

    def test_an_unsound_or_other_version_row_is_never_used(self):
        resident_life.build_all(self.led, self.held, 1)
        self.led.db.execute("UPDATE people_resident SET rules_version = 'resident-0' WHERE person_id = ?", (pid(11),))
        self.assertIsNone(resident_life.get(self.led, pid(11)))
        row = json.loads(self.led.db.execute("SELECT record FROM people_resident WHERE person_id = ?", (pid(10),)).fetchone()[0])
        row["marital"] = "married"
        self.led.db.execute("UPDATE people_resident SET record = ? WHERE person_id = ?", (json.dumps(row), pid(10)))
        self.assertIsNone(resident_life.get(self.led, pid(10)))


class ShippedList(unittest.TestCase):
    def test_the_shipped_list_is_sound(self):
        resident_life.DATA = "resident_lives.json"
        entries, _ = resident_life.load_list()
        with open(os.path.join(resident_life.HERE, "resident_lives.json")) as f:
            raw = json.load(f)["residents"]
        self.assertEqual(len(entries), 16)
        self.assertEqual(len(raw), 16)
        self.assertEqual(sum(1 for e in entries if e.get("embodies")), 0)
        self.assertEqual(len({e["key"] for e in entries}), 16)


if __name__ == "__main__":
    unittest.main()
