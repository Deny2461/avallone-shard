"""Phase 6 step 1, stage 2 (2026-12): a LIFE for each of the sixteen residents, who came after their towns were built.

The town builder (people_store.py) builds a town once, so a person who joins later has no age, no kin and nothing to
say about themselves beyond their note. This module gives each resident listed in resident_lives.json a small life of
their own: an age, the years in their town, single or widowed, and family of three kinds (the owner, chat, 2026-12-26):
  - EMBODIED: about a third of them ARE an off-stage relative that townsfolk elsewhere already speak of. They keep that
    relative's name, sex and age (the shard's spawner list names them so), and their real family is the townsfolk who
    speak of them: each knows the other (the owner side is kin_line_for_owner). The off-stage record is NOT changed,
    so what those townsfolk already say stays true.
  - RESERVED: a relative set aside for a future NPC - "healer" (a future dungeon healer; until then they are away
    training as one, true now and true later) or "open" (anyone later). The tag is stored so a later build can find it.
  - Nothing else: no spouse at home (nobody lives with them), no invented kin in another town.

Rules that matter more than the wording (the same as post_life.py):
  - Written ONCE. A row is never changed or rebuilt, whatever a file or this code says later. INSERT OR IGNORE.
  - Tables of its own (people_resident, people_resident_embodied). No town table, off-stage record, tie, household,
    background or errand table is written; people_person and people_tie are not touched, so the errand audits that
    re-read them at every start see exactly what they saw before.
  - A resident who already has a town life, a post life or a stored past is LEFT ALONE.
  - Everything is checked before anything is written; one transaction under the memory writer's lock, and only once
    the session epoch is reconciled (as the town builder requires).
  - The way back is the switch off ("resident_lives"). The rows stay.
"""
import hashlib
import json
import re
import os
from datetime import datetime, timezone

import people_store

HERE = os.path.dirname(os.path.abspath(__file__))
RULES_VERSION = "resident-1"
RETRY = ("not-reconciled", "error")
DATA = "resident_lives.json"
MARITAL = (("single", 65), ("widowed", 35))   # from 25 (the owner, chat, 2026-12-26: widowed under forty in a fantasy world is not outrageous)
WIDOW_MIN = 25
WORD = {("sibling", "man"): "brother", ("sibling", "woman"): "sister", ("parent", "man"): "father",
        ("parent", "woman"): "mother", ("child", "man"): "son", ("child", "woman"): "daughter",
        ("cousin", "man"): "cousin", ("cousin", "woman"): "cousin"}
INVERSE = {"sibling": "sibling", "parent": "child", "child": "parent"}   # owner's word for the relative -> the relative's for the owner
PRONOUN = {"man": ("he", "him"), "woman": ("she", "her")}
HEALER_LINE = "left to train as a healer and is well spoken of; no word has reached you lately of where {p} is"
OPEN_FATES = ("sails on a trading vessel and writes whenever it makes harbour", "is on the road with a company of actors",
              "left to be apprenticed and never came back", "rides post with messages between the towns",
              "keeps house for a wealthy family far off", "herds stock to far markets and is rarely seen")
ADULT = 18


def ensure_tables(db):
    db.execute("""CREATE TABLE IF NOT EXISTS people_resident (
                    person_id TEXT PRIMARY KEY, key TEXT NOT NULL UNIQUE, map TEXT NOT NULL, town TEXT NOT NULL,
                    record TEXT NOT NULL, rules_version TEXT NOT NULL, built_utc TEXT NOT NULL)""")
    db.execute("""CREATE TABLE IF NOT EXISTS people_resident_embodied (
                    off_id TEXT PRIMARY KEY, person_id TEXT NOT NULL UNIQUE, rules_version TEXT NOT NULL,
                    built_utc TEXT NOT NULL)""")


def _unit(*parts):
    return int(hashlib.sha256("|".join(str(p) for p in parts).encode("utf-8")).hexdigest()[:12], 16)


def _weighted(rows, *seed):
    total = sum(w for _, w in rows)
    at = _unit(*seed) % total
    for key, w in rows:
        if at < w:
            return key
        at -= w
    return rows[-1][0]


def _raw(name):
    with open(os.path.join(HERE, name), "rb") as f:
        raw = f.read()
    return json.loads(raw.decode("utf-8")), hashlib.sha256(raw).hexdigest()[:16]


def load_list():
    """The residents to give lives, from resident_lives.json: [{key, map, town, name, sex, age_min, age_max,
    embodies (off id or null), reserved: [{"for": "healer"|"open"}]}]. Anything not plain leaves that entry out."""
    doc, h = _raw(DATA)
    out = []
    for e in doc.get("residents") or []:
        if problem(e) is None:
            out.append(e)
    return out, h


def problem(e):
    import townroster
    if not isinstance(e, dict):
        return "not an object"
    for k in ("key", "map", "town", "name"):
        if not isinstance(e.get(k), str) or not townroster.PLAIN.match(e[k].replace("-", " ")):
            return k
    if e.get("sex") not in ("man", "woman"):
        return "sex"
    emb = e.get("embodies")
    if emb is not None and not (isinstance(emb, str) and emb.startswith("o-") and 3 < len(emb) <= 66):
        return "embodies"
    # Codex Residents 2 N01: an embodied entry pins the off-stage fate it was checked against (a work fate must fit the
    # resident's trade - checked by hand when the six were chosen, 2026-12-26). A record that changed is refused.
    if emb is not None and not (isinstance(e.get("fate"), str) and re.fullmatch(r"F\d{3}", e["fate"])):
        return "fate"
    if emb is None and not (type(e.get("age_min")) is int and type(e.get("age_max")) is int
                            and ADULT <= e["age_min"] <= e["age_max"] <= 90):
        return "ages"
    res = e.get("reserved") or []
    if not isinstance(res, list) or len(res) > 2 or any(not isinstance(r, dict) or r.get("for") not in ("healer", "open")
                                                       for r in res):
        return "reserved"
    return None


def _find(held, e):
    """The one roster resident who is this entry: kind resident, in that town, with exactly that name. None if there is
    no such person or more than one (a name shared in a town is never guessed between)."""
    hits = [p for p in held.people(e["map"], e["town"]) if p.get("kind") == "resident" and p.get("name") == e["name"]]
    return hits[0] if len(hits) == 1 else None


def _off(db, off_id):
    row = db.execute("SELECT record FROM people_offstage WHERE off_id = ?", (off_id,)).fetchone()
    return json.loads(row[0]) if row else None


def generate(pid, e, held, names, off=None, owners=()):
    """The record for one resident: a pure function of the id, the entry, the off-stage record and its owners, and
    the name lists. `owners` = [(owner_id, owner's word for the relative)]."""
    town = e["town"]
    used = {w for p in held.people(e["map"], town) for w in people_store.name_words([p.get("name")])}
    used |= people_store.name_words([e["name"]])
    if off is not None:
        age = off["age"]
    else:
        age = e["age_min"] + _unit(pid, "age") % (e["age_max"] - e["age_min"] + 1)
    years = 1 + _unit(pid, "years") % max(1, min(30, age - ADULT))
    # Which relation each reserved relative has, fixed first: a future healer is of working age, so an older resident's
    # is a child and a younger one's a sibling or cousin (dev reading 2026-12-26: a 74-year-old's "sibling" healer).
    rels = []
    for i, r in enumerate(e.get("reserved") or []):
        if r["for"] == "healer":
            choice = ["child"] if age >= 55 else ["sibling", "cousin"]
        else:
            choice = [k for k in ("sibling", "child", "parent", "cousin")
                      if not (k == "child" and age < 40) and not (k == "parent" and age > 50)]
        rels.append(choice[_unit(pid, "rel", i) % len(choice)])
    if off is not None:
        marital = None     # an embodied relative's marriage is left unsaid: the townsfolk's records may say otherwise
    elif "child" in rels:
        marital = "widowed"
    else:
        marital = _weighted(MARITAL, pid, "marital") if age >= WIDOW_MIN else "single"
    rec = {"key": e["key"], "sex": e["sex"], "age": age, "years_town": years, "marital": marital, "kin": [],
           "embodies": e.get("embodies")}
    for oid, owner_word in owners:
        o = held.where(oid)
        rec["kin"].append({"rel": INVERSE[owner_word], "real": oid, "town": o[1] if o else None})

    def name(sex, slot):
        pool = [n for n in names[sex] if n.lower() not in used]
        got = pool[_unit(pid, "name", slot) % len(pool)]
        used.add(got.lower())
        return got

    for i, r in enumerate(e.get("reserved") or []):
        rel = rels[i]
        sex = ("man", "woman")[_unit(pid, "sex", i) % 2]
        kin = {"rel": rel, "sex": sex, "name": name(sex, i), "reserved_for": r["for"]}
        if r["for"] == "open":
            kin["fate"] = OPEN_FATES[_unit(pid, "fate", i) % len(OPEN_FATES)]
        rec["kin"].append(kin)
    return rec


def audit(rec, off=None, owners=()):
    """Faults of a record, as short strings; [] = sound. Checked before any row is written, and again on every read."""
    bad = []
    if type(rec.get("age")) is not int or not ADULT <= rec["age"] <= 95:
        bad.append("age")
    elif type(rec.get("years_town")) is not int or not 1 <= rec["years_town"] <= max(1, rec["age"] - ADULT):
        bad.append("years")
    if not (rec.get("marital") in [m for m, _ in MARITAL] or (rec.get("marital") is None and rec.get("embodies"))):
        bad.append("marital")
    if rec.get("marital") == "widowed" and rec.get("age", 0) < WIDOW_MIN:
        bad.append("widowed too young")
    if rec.get("marital") == "single" and any(k.get("rel") == "child" and not k.get("real") for k in rec.get("kin") or []):
        bad.append("a child but never married")
    if any(k.get("reserved_for") == "healer" and (k.get("rel") == "parent" or (k.get("rel") == "child") != (rec.get("age", 0) >= 55))
           for k in rec.get("kin") or []):
        bad.append("a healer of the wrong age")
    if rec.get("sex") not in ("man", "woman"):
        bad.append("sex")
    kin = rec.get("kin") or []
    if len(kin) > 6:
        bad.append("kin count")
    gen = [k for k in kin if not k.get("real")]
    if len({k.get("name", "").lower() for k in gen}) != len(gen):
        bad.append("a repeated name")
    for k in kin:
        if k.get("real"):
            if k.get("rel") not in INVERSE.values() or not isinstance(k["real"], str):
                bad.append("real kin shape")
        elif (k.get("rel"), k.get("sex")) not in WORD or k.get("reserved_for") not in ("healer", "open") \
                or not _plain(k.get("name")) or (k["reserved_for"] == "open" and k.get("fate") not in OPEN_FATES):
            bad.append("reserved kin shape")
    if off is not None:   # at build only: the embodied relative's own record must allow this body
        if not off.get("alive") or off.get("married_here") or off.get("place") != "town" \
                or off.get("age") != rec["age"] or off.get("sex") != rec["sex"]:
            bad.append("the off-stage record does not fit")
        if not owners or any(w not in INVERSE for _, w in owners):
            bad.append("owners")
    return bad


def _plain(name):
    import townroster
    return isinstance(name, str) and bool(townroster.PLAIN.match(name))


def build_all(ledger, held, epoch, log=None, now=None):
    """Write the life of every listed resident on the held roster who has none. {outcome: count}."""
    out = {}
    if held is None:
        return out
    try:
        entries, list_hash = load_list()
    except Exception as ex:
        if log:
            log(event="resident_life", op="build_all", outcome="error", error=f"list: {type(ex).__name__}: {ex}")
        return {"error": 1}
    if not entries:
        return out
    if epoch is None:
        return {"not-reconciled": len(entries)}
    names, names_hash = _raw("people_names.json")
    stamp = (now or datetime.now(timezone.utc)).strftime("%Y-%m-%dT%H:%M:%SZ")
    with ledger.lock:
        db = ledger.db
        db.execute("BEGIN IMMEDIATE")
        try:
            ensure_tables(db)
            if not ledger.reconciled(epoch):
                db.execute("ROLLBACK")
                return {"not-reconciled": len(entries)}
            for e in sorted(entries, key=lambda x: x["key"]):
                r = _build_one(db, held, e, names, names_hash, list_hash, epoch, stamp, log)
                out[r] = out.get(r, 0) + 1
            db.execute("COMMIT")
        except Exception:
            db.in_transaction and db.execute("ROLLBACK")
            raise
    if log:
        log(event="resident_life", op="build_all", epoch=epoch, roster=held.hash[:12], **out)
    return out


def _build_one(db, held, e, names, names_hash, list_hash, epoch, stamp, log):
    p = _find(held, e)
    if p is None:
        return "not-on-roster"
    pid = str(p["id"]).lower()[:36]
    if p.get("sex") != e["sex"]:
        return "sex-differs"
    if db.execute("SELECT 1 FROM people_resident WHERE person_id = ? OR key = ?", (pid, e["key"])).fetchone():
        return "already"
    if (db.execute("SELECT 1 FROM people_person WHERE person_id = ?", (pid,)).fetchone()
            or db.execute("SELECT 1 FROM npc_backgrounds WHERE npc_id = ?", (pid,)).fetchone()
            or _has_post(db, pid)):
        return "has-another-life"
    off, owners = None, []
    if e.get("embodies"):
        off = _off(db, e["embodies"])
        if off is None:
            return "off-stage-missing"
        if off.get("place_town") != e["town"] or off.get("name") != e["name"] or off.get("fate") != e.get("fate"):
            return "off-stage-does-not-fit"
        if db.execute("SELECT 1 FROM people_resident_embodied WHERE off_id = ?", (e["embodies"],)).fetchone():
            return "off-stage-already-embodied"
        owners = [(a, rel) for a, rel in db.execute("SELECT a, rel FROM people_tie WHERE b = ? ORDER BY a, rel",
                                                    (e["embodies"],))]
        # Codex Residents 2 N01: each facet has its own copy of a town, so a family on another facet that HAS this town
        # speaks of a relative in THEIR copy - never this resident. Every family must be on this map, or on one with no
        # town of this name, and on this turn's roster.
        for a, _rel in owners:
            w = held.where(a)
            if w is None:
                return "owner-not-on-roster"
            if w[0] != e["map"] and (w[0], e["town"]) in held.towns:
                return "owner-on-other-facet"
    rec = generate(pid, e, held, names, off, owners)
    faults = audit(rec, off, owners)
    if faults:
        if log:
            log(event="resident_life", op="build", outcome="audit-failed", npc=pid, first=faults[0])
        return "audit-failed"
    rec["provenance"] = {"names": names_hash, "list": list_hash, "shard_epoch": epoch, "roster": held.hash[:12]}
    db.execute("INSERT OR IGNORE INTO people_resident (person_id, key, map, town, record, rules_version, built_utc) "
               "VALUES (?, ?, ?, ?, ?, ?, ?)", (pid, e["key"], e["map"], e["town"], json.dumps(rec, sort_keys=True),
                                                RULES_VERSION, stamp))
    if off is not None:
        db.execute("INSERT OR IGNORE INTO people_resident_embodied (off_id, person_id, rules_version, built_utc) "
                   "VALUES (?, ?, ?, ?)", (e["embodies"], pid, RULES_VERSION, stamp))
    return "built"


def _has_post(db, pid):
    try:
        return db.execute("SELECT 1 FROM people_post WHERE person_id = ?", (pid,)).fetchone() is not None
    except Exception:
        return False   # no post table yet: no post life


def get(ledger, pid):
    """The stored life of a resident: {"map", "town", "record"} or None (absent, another rules version, or unsound)."""
    try:
        row = ledger.rdb.execute("SELECT map, town, record, rules_version FROM people_resident WHERE person_id = ?",
                                 (str(pid or "").lower()[:36],)).fetchone()
    except Exception:
        return None
    if row is None or row[3] != RULES_VERSION:
        return None
    try:
        rec = json.loads(row[2])
    except ValueError:
        return None
    return None if audit(rec) else {"map": row[0], "town": row[1], "record": rec}


def _years(n):
    return "a year" if n == 1 else f"{n} years"


def lines(life, held, avoid=()):
    """The sentences added to a resident's persona from its stored life. A real relative not on this turn's roster is
    left out (nothing is said about someone the game cannot place); a reserved relative whose name must not be used
    this turn is left out with the sentence that named them."""
    rec, town = life["record"], life["town"]
    # The sex is said outright (the owner's tour 2026-12-26: Tate, a woman, spoke of having no wife).
    out = [f"You are a {rec['sex']}, {rec['age']} years old, and have lived in {town} for {_years(rec['years_town'])}."]
    if rec["marital"] == "single":
        out.append("You have never married.")
    elif rec["marital"] == "widowed":
        out.append("You were married once; you are widowed now.")
    hidden = people_store.name_words(avoid)
    for k in rec.get("kin") or []:
        if k.get("real"):
            # Codex Residents 2 N02, decided: the avoid list is not applied to a REAL relative. That list keeps an
            # invented off-stage name from colliding with a real one on this turn; a real relative IS a real person,
            # placed on the roster, and naming them is true.
            o = held.where(k["real"]) if held is not None else None
            if o is None or not o[2].get("name"):
                continue
            person = o[2]
            word = WORD.get((k["rel"], person.get("sex")))
            if word is None:
                continue
            role = person.get("role") or ""
            he = PRONOUN.get(person.get("sex"), ("they", "them"))[0]
            out.append(f"Your {word} {person['name']} lives in {o[1]}" + (f", where {he} is the {role}." if role else "."))
        else:
            if k["name"].lower() in hidden:
                continue
            word = WORD[(k["rel"], k["sex"])]
            he = PRONOUN[k["sex"]][0]
            if k["reserved_for"] == "healer":
                out.append(f"Your {word} {k['name']} " + HEALER_LINE.format(p=he) + ".")
            else:
                out.append(f"Your {word} {k['name']} lives far from {town} and {k['fate']}.")
    out.append("These are settled facts about you. Speak of them in your own words when it fits, and never change them "
               "or add family you were not given.")
    return " ".join(out)


def kin_line_for_owner(ledger, held, owner_id):
    """For a townsperson who already speaks of an off-stage relative that is now one of the residents: one sentence
    saying where that relative is now known (Codex Residents 1: each must know the other). "" when there is none, or
    when the resident is not on this turn's roster."""
    oid = str(owner_id or "").lower()[:36]
    if held is None or not oid:
        return ""
    try:
        rows = ledger.rdb.execute(
            "SELECT e.off_id, e.person_id, t.rel FROM people_resident_embodied e JOIN people_tie t ON t.b = e.off_id "
            "WHERE t.a = ? AND e.rules_version = ? ORDER BY e.off_id", (oid, RULES_VERSION)).fetchall()
    except Exception:
        return ""
    out = []
    for off_id, pid, rel in rows:
        r = held.where(pid)
        if r is None or not r[2].get("name"):
            continue
        person = r[2]
        word = WORD.get((rel, person.get("sex")))
        if word is None:
            continue
        role = person.get("role") or ""
        he = PRONOUN.get(person.get("sex"), ("they", "them"))[0]
        out.append(f"Your {word} {person['name']} lives in {r[1]}" + (f", where {he} is the {role}." if role else "."))
    return " ".join(out)
