"""Dungeon healers, piece 2 (2026-12): a LIFE for a person at a post, and one COUSIN in a town.

A person at a post (a level of a dungeon) is on no town list, so the town builder (people_store.py) never sees them
and they would have no age, no kin and nobody to speak of. This module gives each one a small life of their own shape:
an age, the years they have kept the post, that they were born in their home town and sleep at their post, whether
they are single, widowed or married with the spouse back home, and up to two named relatives who live in that town.
A person whose past the owner has fixed (the list of posts says so) gets an age and the years only: nothing here may
add to a fixed past.

Rules that matter more than the wording:
  - Written ONCE. A row is never changed or rebuilt, whatever a file or this code says later: what has been told to a
    player stays told. The primary key and INSERT OR IGNORE make a second writer harmless.
  - Two tables of their own, people_post and people_post_cousin. No town table is read for writing, none is written,
    and the pinned cousin and contact tables (errands_people.py) are not touched.
  - The way back is the switch off. The rows stay (Codex Dungeon Healers 3, must-fix 2): deleting a told life and
    building another later would change what players were told.
  - The memory database's version number is not changed: an older brain opens the database and ignores both tables.
"""
import hashlib
import json
import os
from datetime import datetime, timezone

import errands_people
import people_store

HERE = os.path.dirname(os.path.abspath(__file__))
RULES_VERSION = "post-1"
AGE_MIN, AGE_MAX = 27, 64
START_MIN = 20                     # nobody took a post before this age
YEARS_MAX = 25
MARITAL = (("single", 45), ("widowed", 20), ("married", 35))
KIN = (("sibling", 40), ("parent", 30), ("child", 30))
CHILD_MIN_AGE = 44                 # a grown child back home needs a parent at least this old
PARENT_MAX_AGE = 50                # a living parent back home: the person is at most this old
ORDINAL = ("", "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth")
WORD = {("spouse", "man"): "husband", ("spouse", "woman"): "wife", ("sibling", "man"): "brother",
        ("sibling", "woman"): "sister", ("parent", "man"): "father", ("parent", "woman"): "mother",
        ("child", "man"): "son", ("child", "woman"): "daughter"}
RETRY = ("not-reconciled", "error")


def ensure_tables(db):
    db.execute("""CREATE TABLE IF NOT EXISTS people_post (
                    person_id TEXT PRIMARY KEY, map TEXT NOT NULL, place TEXT NOT NULL, level INTEGER NOT NULL,
                    home TEXT NOT NULL, record TEXT NOT NULL, rules_version TEXT NOT NULL, built_utc TEXT NOT NULL)""")
    db.execute("""CREATE TABLE IF NOT EXISTS people_post_cousin (
                    post_id TEXT PRIMARY KEY, cousin_id TEXT NOT NULL UNIQUE, map TEXT NOT NULL, town TEXT NOT NULL,
                    rules_version TEXT NOT NULL, built_utc TEXT NOT NULL)""")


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


def _names():
    with open(os.path.join(HERE, "people_names.json"), "rb") as f:
        raw = f.read()
    d = json.loads(raw.decode("utf-8"))
    return d, hashlib.sha256(raw).hexdigest()[:16]


def _code():
    with open(os.path.abspath(__file__), "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()[:16]


def generate(pid, person, names, taken=()):
    """The record for one person at a post: a pure function of the id, the listed facts and the name lists.
    `taken` = first names (lower case) a relative may not have: the person's own, and whoever else is at the post."""
    age = AGE_MIN + _unit(pid, "age") % (AGE_MAX - AGE_MIN + 1)
    years = 1 + _unit(pid, "years") % min(YEARS_MAX, age - START_MIN)
    rec = {"age": age, "years_post": years, "fixed": bool(person.get("fixed")), "marital": None, "kin": []}
    if rec["fixed"]:
        return rec
    rec["marital"] = _weighted(MARITAL, pid, "marital")
    used = {str(t).lower() for t in taken} | {str(person.get("name") or "").lower()}

    def name(sex, slot):
        pool = [n for n in names[sex] if n.lower() not in used]
        got = pool[_unit(pid, "name", slot) % len(pool)]
        used.add(got.lower())
        return got

    def sex_of(slot):
        return ("man", "woman")[_unit(pid, "sex", slot) % 2]

    if rec["marital"] == "married":
        s = "woman" if person.get("sex") == "man" else "man"
        rec["kin"].append({"rel": "spouse", "sex": s, "name": name(s, "spouse")})
    allowed = [(k, w) for k, w in KIN
               if not (k == "child" and (age < CHILD_MIN_AGE or rec["marital"] == "single"))
               and not (k == "parent" and age > PARENT_MAX_AGE)]
    if len(rec["kin"]) < 2 and allowed:
        k = _weighted(allowed, pid, "kin")
        s = sex_of("kin")
        rec["kin"].append({"rel": k, "sex": s, "name": name(s, "kin")})
    return rec


def audit(rec):
    """Faults of a generated record, as short strings; [] = sound. Checked before any row is written."""
    bad = []
    if type(rec.get("age")) is not int or not AGE_MIN <= rec["age"] <= AGE_MAX:
        bad.append("age")
    elif type(rec.get("years_post")) is not int or not 1 <= rec["years_post"] <= rec["age"] - START_MIN:
        bad.append("years")
    if rec.get("fixed") and (rec.get("marital") is not None or rec.get("kin")):
        bad.append("a fixed past with generated family")
    if not rec.get("fixed") and rec.get("marital") not in [m for m, _ in MARITAL]:
        bad.append("marital")
    kin = rec.get("kin") or []
    if len(kin) > 2 or len({k["name"].lower() for k in kin}) != len(kin):
        bad.append("kin count or a repeated name")
    for k in kin:
        if (k.get("rel"), k.get("sex")) not in WORD or not _plain(k.get("name")):
            bad.append("kin shape")
    if sum(k["rel"] == "spouse" for k in kin) != (1 if rec.get("marital") == "married" else 0):
        bad.append("spouse and marital state disagree")
    return bad


def _plain(name):
    import townroster
    return isinstance(name, str) and bool(townroster.PLAIN.match(name))


def build_all(ledger, held, epoch, log=None, now=None):
    """Write the life of every person on the held list of posts who has none. {outcome: count}. One transaction under
    the memory writer's lock; nothing is written unless the session `epoch` is reconciled (as the town builder
    requires). A person who already has a town life or a stored town past is LEFT ALONE: a post life beside either
    could contradict what was told."""
    out = {}
    if held is None or not held.post_by_id:
        return out
    if epoch is None:
        return {"not-reconciled": len(held.post_by_id)}
    names, names_hash = _names()
    code = _code()
    stamp = (now or datetime.now(timezone.utc)).strftime("%Y-%m-%dT%H:%M:%SZ")
    with ledger.lock:
        db = ledger.db
        db.execute("BEGIN IMMEDIATE")
        try:
            ensure_tables(db)
            if not ledger.reconciled(epoch):
                db.execute("ROLLBACK")
                return {"not-reconciled": len(held.post_by_id)}
            for pid in sorted(held.post_by_id):
                map_, place, person = held.post_by_id[pid]
                if db.execute("SELECT 1 FROM people_post WHERE person_id = ?", (pid,)).fetchone():
                    r = "already"
                elif (db.execute("SELECT 1 FROM people_person WHERE person_id = ?", (pid,)).fetchone()
                      or db.execute("SELECT 1 FROM npc_backgrounds WHERE npc_id = ?", (pid,)).fetchone()):
                    r = "has-a-town-life"
                else:
                    others = [p["name"] for p in held.posts.get((map_, place), ()) if p["id"] != pid]
                    rec = generate(pid, person, names, taken=others)
                    faults = audit(rec)
                    if faults:
                        r = "audit-failed"
                        if log:
                            log(event="post_life", op="build", outcome=r, npc=pid, first=faults[0])
                    else:
                        rec["provenance"] = {"names": names_hash, "code": code, "shard_epoch": epoch, "roster": held.hash[:12]}
                        db.execute("INSERT OR IGNORE INTO people_post (person_id, map, place, level, home, record, "
                                   "rules_version, built_utc) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
                                   (pid, map_, place, person["level"], person["home"], json.dumps(rec, sort_keys=True),
                                    RULES_VERSION, stamp))
                        r = "built"
                out[r] = out.get(r, 0) + 1
            db.execute("COMMIT")
        except Exception:
            db.in_transaction and db.execute("ROLLBACK")
            raise
    if log:
        log(event="post_life", op="build_all", epoch=epoch, roster=held.hash[:12], **out)
    return out


def get(ledger, pid):
    """The stored life of a person at a post: {"map", "place", "level", "home", "record"} or None."""
    try:
        row = ledger.rdb.execute("SELECT map, place, level, home, record, rules_version FROM people_post WHERE person_id = ?",
                                 (str(pid or "").lower(),)).fetchone()
    except Exception:
        return None
    if row is None or row[5] != RULES_VERSION:
        return None
    try:
        rec = json.loads(row[4])
    except ValueError:
        return None
    return None if audit(rec) else {"map": row[0], "place": row[1], "level": row[2], "home": row[3], "record": rec}


def _years(n):
    return "a year" if n == 1 else f"{n} years"


def lines(life, avoid=()):
    """The sentences added to the post block from a stored life. A relative whose name must not be used this turn is
    left out, with the sentence that named them."""
    rec = life["record"]
    out = [f"You are {rec['age']} years old and have kept this post for {_years(rec['years_post'])}. You sleep at your post."]
    if rec.get("fixed"):
        return " ".join(out)
    home = life["home"]
    out.append(f"You were born in {home} and your people are there still.")
    hidden = people_store.name_words(avoid)
    kin = [k for k in rec.get("kin") or [] if k["name"].lower() not in hidden]
    if rec["marital"] == "single":
        out.append("You have never married.")
    elif rec["marital"] == "widowed":
        out.append("You were married once; you are widowed now.")
    for k in kin:
        word = WORD[(k["rel"], k["sex"])]
        if k["rel"] == "spouse":
            out.append(f"You are married: your {word} {k['name']} keeps your home in {home}, and you see each other when you can.")
        else:
            out.append(f"Your {word} {k['name']} lives in {home}.")
    if rec["marital"] == "married" and not any(k["rel"] == "spouse" for k in kin):
        out.append(f"You are married; your home is kept in {home}.")
    out.append("These are settled facts about you. Speak of them in your own words when it fits, and never change them "
               "or add family you were not given.")
    return " ".join(out)


# ---- one cousin in a town ---------------------------------------------------------------------------------

def where_words(level, place):
    return f"the {ORDINAL[level]} level of {place}" if 1 <= level < len(ORDINAL) else f"level {level} of {place}"


def pick_cousin(ledger, held, pid):
    """(cousin id, town) for a person at a post, or (None, reason). The operator's deliberate pick, by a fixed rule: a
    resident of the person's HOME town on the same map, with a resolved stored life, within the cousin age gap, in no
    cousin pair of either kind already, and whose stored past does not itself speak of a cousin. The lowest seeded
    draw among those who fit."""
    at = held.post_of(pid) if held is not None else None
    life = get(ledger, pid)
    if at is None or life is None:
        return None, "no post or no stored life"
    map_, _, person = at
    town = life["home"]
    db = ledger.rdb
    try:     # unsure = no cousin: if the town lives or either cousin table cannot be read, nobody is picked
        people = errands_people._people(db)
        paired = {x for row in db.execute("SELECT a, b FROM people_cousin").fetchall() for x in row}
        paired |= {r[0] for r in db.execute("SELECT cousin_id FROM people_post_cousin").fetchall()}
    except Exception:
        return None, "the town lives or a cousin table could not be read"
    fit = []
    for p in held.people(map_, town):
        rec = people.get(p["id"])
        if (p.get("kind") != "resident" or not errands_people._resolved(rec) or not errands_people._age_ok(rec)
                or p["id"] in paired or errands_people._past_names_a_cousin(rec)
                or abs(rec["age"] - life["record"]["age"]) > errands_people.AGE_GAP
                or (rec.get("map"), rec.get("town")) != (map_, town)
                or p["name"].lower() == person["name"].lower()):
            continue
        fit.append(p["id"])
    if not fit:
        return None, "nobody in the home town fits"
    return min(fit, key=lambda c: _unit(pid, "cousin", c)), town


def add_cousin(ledger, held, pid, epoch, confirmed=None, now=None, log=None):
    """Write the one cousin of a person at a post. {"outcome": "added" | "already" | "none", ...}. Insert-once: a
    second call, or two at once, change nothing.

    Codex Dungeon Healers 4, F01: this is a write that is never taken back, so it holds to the life builder's rule.
    Everything happens in ONE transaction under the memory writer's lock, and nothing is written unless, inside it,
    the session `epoch` is reconciled and `confirmed()` (the caller's check that `held` is still the town list
    confirmed for that session) is true. N01: nor before the town cousin table has been drawn - that draw does not
    look at this table, so it must come first."""
    pid = str(pid or "").lower()
    stamp = (now or datetime.now(timezone.utc)).strftime("%Y-%m-%dT%H:%M:%SZ")
    if held is None:
        return {"outcome": "none", "reason": "no town list held"}
    with ledger.lock:
        db = ledger.db
        db.execute("BEGIN IMMEDIATE")
        try:
            ensure_tables(db)
            why = None
            if epoch is None or not ledger.reconciled(epoch):
                why = "the session is not reconciled"
            elif confirmed is not None and not confirmed():
                why = "the town list is not confirmed for this session"
            else:
                try:
                    drawn = db.execute("SELECT 1 FROM people_extra WHERE name = 'cousin'").fetchone()
                except Exception:
                    drawn = None
                if not drawn:
                    why = "the town cousin table is not drawn yet"
            if why:
                db.execute("ROLLBACK")
                return {"outcome": "none", "reason": why}
            have = db.execute("SELECT cousin_id, town FROM people_post_cousin WHERE post_id = ?", (pid,)).fetchone()
            if have:
                db.execute("COMMIT")
                return {"outcome": "already", "cousin": have[0], "town": have[1]}
            cousin, town = pick_cousin(ledger, held, pid)     # reads only; nobody else can write while we hold the lock
            if cousin is None:
                db.execute("ROLLBACK")
                return {"outcome": "none", "reason": town}
            db.execute("INSERT OR IGNORE INTO people_post_cousin (post_id, cousin_id, map, town, rules_version, built_utc) "
                       "VALUES (?, ?, ?, ?, ?, ?)", (pid, cousin, held.post_of(pid)[0], town, RULES_VERSION, stamp))
            row = db.execute("SELECT cousin_id, town FROM people_post_cousin WHERE post_id = ?", (pid,)).fetchone()
            db.execute("COMMIT")
        except Exception:
            db.in_transaction and db.execute("ROLLBACK")
            raise
    if row is None:
        return {"outcome": "none", "reason": "the pick was taken; run it again"}
    out = {"outcome": "added" if row[0] == cousin else "already", "cousin": row[0], "town": row[1]}
    if log:
        log(event="post_life", op="cousin", npc=pid, **out)
    return out


def cousin_line_for_post(ledger, held, pid):
    """For the person at the post: the sentence naming their cousin in town, or "". Name, trade and town are read
    from the town list usable for THIS turn; if the cousin is not on it where the row says, nothing is said."""
    if held is None or held.post_of(str(pid or "").lower()) is None:     # Codex H4-N02: the speaker must be listed too
        return ""
    try:
        row = ledger.rdb.execute("SELECT cousin_id, map, town FROM people_post_cousin WHERE post_id = ?",
                                 (str(pid or "").lower(),)).fetchone()
    except Exception:
        return ""
    at = held.where(row[0]) if row else None
    if at is None or (at[0], at[1]) != (row[1], row[2]) or at[2].get("kind") != "resident":
        return ""
    p = at[2]
    return f"You have a cousin in {at[1]}: {p['name']}, who works there as {_a(p['role'])}."


def cousin_line_for_town(ledger, held, pid):
    """For the cousin in town: the sentence naming their cousin at the post, or "". Said only while the person at the
    post is on the list of posts usable for this turn, at the place the life was built for."""
    if held is None:
        return ""
    try:
        row = ledger.rdb.execute("SELECT post_id FROM people_post_cousin WHERE cousin_id = ?",
                                 (str(pid or "").lower(),)).fetchone()
    except Exception:
        return ""
    at = held.post_of(row[0]) if row else None
    life = get(ledger, row[0]) if at else None
    me = held.where(pid)
    if at is None or life is None or me is None or (at[0], at[1]) != (life["map"], life["place"]):
        return ""
    p = at[2]
    return (f"You have a cousin, {p['name']}, who keeps the {p['role']}'s post on {where_words(p['level'], at[1])}. "
            "You do not see each other often. Speak of it only when family or that place comes up.")


# ---- news from home ---------------------------------------------------------------------------------------

def news_town(held, pid, resolve):
    """The town whose news a person at a post hears - the town the post is supplied from - or None. Only for a person
    on the list of posts usable for THIS turn, and only a town the rumour settings know (`resolve`). The person's own
    place is not changed by this: it is a second, separate answer, used for news and nothing else."""
    at = held.post_of(pid) if held is not None else None
    return resolve(at[2]["supply"]) if at else None


def news_frame(town):
    return (f"About any news or gossip above: none of it happened here and none of it reached you in a town. It is word "
            f"from {town}, which comes down to you late, with the supplies. Tell it as something you heard from {town} "
            "at second hand, and say plainly that your news is old by the time it gets to you.")


def _a(role):
    role = str(role or "").strip().lower()
    return ("an " if role[:1] in "aeiou" else "a ") + role
