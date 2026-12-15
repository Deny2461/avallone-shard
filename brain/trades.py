"""Profession and expertise, build 1. Design: wiki Projects/Avallone-Profession-Expertise-Design.md section 6.1.
Pure derivation, no model call, nothing stored:

- the shard sends the character's own learned skill values (never the bonus from worn items) for skills of 50.0 and up;
- trades.json maps a skill to a trade word; a skill that only supports another is simply not in the map, so it can never
  be named as a trade;
- at most two trades: the highest mapped skill at or over the floor, and a second at or over the second floor; a trade
  marked "alone" (healer: fighters carry Healing) is named only when the character has no other trade;
- the rank word is the game's own ladder (apprentice ... grandmaster ... legendary);
- code writes the one sentence of fact; the model may remark on it in its own words but never decides the trade or rank;
- a townsperson brings it up on a share of first lines only, more often when its own work is kin to the trade, and not
  again to the same character within the cooldown (held in memory: a restart forgets it, which is harmless).

Errand openings (design 6.8): the shard already says one short fixed line before an errand ask. opening() offers a
trade-flavoured alternate from the "openings" list - code fills the slots, nothing is drawn but the wording, by the
ticket - and the shard says it in place of the plain line only if it passes the shard's own check. The ask, its proof,
the yes and the pay are untouched.

It changes what a townsperson may remark on - never prices, goods, services, errands or pay."""
import hashlib
import json
import os
import random
import re
import threading
import time

CONFIG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "trades.json")
MAX_SKILL = 1200
KINDS = ("word", "ask_after", "introduce", "goods", "box")
SLOT = re.compile(r"\{[^{}]*\}")
SLOTS = ("{trade}", "{a_trade}", "{town}")
OPENING_MAX = 200
_lock = threading.Lock()
_state = {"cfg": None, "mtime": None}
_said = {}   # (npc, character) -> time.monotonic() of the last remark
RNG = random.Random()


def check(c):
    """The shape of trades.json. Raises ValueError with the reason: a bad file must stop the feature, not half-work."""
    if not isinstance(c, dict):
        raise ValueError("trades.json: not an object")
    for key in ("floor", "second_floor", "max_trades", "cooldown_minutes"):
        if not isinstance(c.get(key), int) or isinstance(c.get(key), bool) or c[key] < 0:
            raise ValueError(f"trades.json: {key} must be a whole number of 0 or more")
    if not c["floor"] <= c["second_floor"] <= MAX_SKILL or not 1 <= c["max_trades"] <= 2:
        raise ValueError("trades.json: floor <= second_floor <= 1200 and max_trades 1 or 2")
    for key in ("greet_share", "kin_share"):
        v = c.get(key)
        if isinstance(v, bool) or not isinstance(v, (int, float)) or not 0 <= v <= 1:
            raise ValueError(f"trades.json: {key} must be between 0 and 1")
    ranks = c.get("ranks")
    if not isinstance(ranks, list) or not ranks:
        raise ValueError("trades.json: ranks missing")
    last = MAX_SKILL + 1
    for row in ranks:
        if (not isinstance(row, list) or len(row) != 2 or not isinstance(row[0], int) or isinstance(row[0], bool)
                or not _word(row[1]) or not row[0] < last):
            raise ValueError("trades.json: ranks must be [value, word] rows, highest first")
        last = row[0]
    if last > c["floor"]:
        raise ValueError("trades.json: the lowest rank must start at or below the floor")
    trades = c.get("trades")
    if not isinstance(trades, dict) or not trades:
        raise ValueError("trades.json: trades missing")
    for skill, t in trades.items():
        if (not isinstance(t, dict) or not _word(t.get("word")) or not _word(t.get("group"))
                or ("word_f" in t and not _word(t["word_f"])) or ("alone" in t and not isinstance(t["alone"], bool))):
            raise ValueError(f"trades.json: trade {skill} needs a word and a group (and \"alone\", if given, true or false)")
    kin = c.get("kin")
    if not isinstance(kin, dict):
        raise ValueError("trades.json: kin missing")
    for skill, words in kin.items():
        if skill not in trades or not isinstance(words, list) or not all(_word(w) for w in words):
            raise ValueError(f"trades.json: kin {skill} must list words for a mapped skill")
    if not isinstance(c.get("remark"), str) or not c["remark"].strip():
        raise ValueError("trades.json: remark missing")
    share = c.get("opening_share", 0)
    if isinstance(share, bool) or not isinstance(share, (int, float)) or not 0 <= share <= 1:
        raise ValueError("trades.json: opening_share must be between 0 and 1")
    openings = c.get("openings", {})
    if not isinstance(openings, dict) or any(k not in KINDS for k in openings):
        raise ValueError("trades.json: openings must be keyed by " + ", ".join(KINDS))
    for kind, rows in openings.items():
        if not isinstance(rows, list):
            raise ValueError(f"trades.json: openings.{kind} must be a list")
        for r in rows:
            text = r.get("text") if isinstance(r, dict) else None
            if (not isinstance(text, str) or any(x not in SLOTS for x in SLOT.findall(text))
                    or not sayable(SLOT.sub("x", text)) or set(r) - {"text", "groups", "skills", "min_respect"}):
                raise ValueError(f"trades.json: openings.{kind}: a row needs a plain text with only the known slots")
            if "{town}" in text and kind == "goods":
                raise ValueError(f"trades.json: openings.{kind}: a goods order goes nowhere - no {{town}}")
            if not all(_word(g) for g in r.get("groups", [])) or not isinstance(r.get("groups", []), list):
                raise ValueError(f"trades.json: openings.{kind}: groups must be words")
            if not isinstance(r.get("skills", []), list) or any(k not in trades for k in r.get("skills", [])):
                raise ValueError(f"trades.json: openings.{kind}: skills must be mapped skills")
            m = r.get("min_respect", 0)
            if isinstance(m, bool) or not isinstance(m, int) or not -100 <= m <= 100:
                raise ValueError(f"trades.json: openings.{kind}: min_respect must be a whole number from -100 to 100")
    return c


def sayable(text, limit=OPENING_MAX):
    """The shard's own test of a line it will say (Errands.Sayable), with a shorter cap: no digit, no brace, no control
    character."""
    return (isinstance(text, str) and 1 <= len(text) <= limit
            and not any(ch.isdigit() or ch < " " or ch in "{}" for ch in text))


def _unit(*parts):
    """A stable 0..1 from the parts (SHA-256, never Python's hash())."""
    h = hashlib.sha256("|".join(("avallone-trades",) + tuple(str(p) for p in parts)).encode("utf-8")).digest()
    return int.from_bytes(h[:8], "big") / 2.0 ** 64


def _word(w):
    return isinstance(w, str) and 0 < len(w.strip()) <= 40 and w == w.strip() and all(ch.isalpha() or ch in " -'" for ch in w)


def cfg():
    with _lock:
        m = os.path.getmtime(CONFIG)
        if _state["mtime"] != m:
            with open(CONFIG, encoding="utf-8") as fh:
                c = check(json.load(fh))
            _state["cfg"], _state["mtime"] = c, m
        return _state["cfg"]


def rank(value, c=None):
    """The rank word for a skill value in tenths, or None below the lowest rank."""
    for edge, word in (c or cfg())["ranks"]:
        if value >= edge:
            return word
    return None


def describe(ask, c=None):
    """The character's trades, best first: [{skill, word, group, rank, value}], at most max_trades. `ask` is the
    request's trade block {"skills": {name: tenths}, "female": bool}; anything malformed gives []."""
    c = c or cfg()
    if not isinstance(ask, dict) or not isinstance(ask.get("skills"), dict):
        return []
    female = ask.get("female") is True
    found = []
    for order, (skill, t) in enumerate(c["trades"].items()):
        v = ask["skills"].get(skill)
        if isinstance(v, bool) or not isinstance(v, (int, float)) or v != v:
            continue
        v = int(max(0, min(MAX_SKILL, v)))
        if v >= c["floor"] and rank(v, c):
            found.append((-v, order, {"skill": skill, "word": t.get("word_f") if female and t.get("word_f") else t["word"],
                                      "group": t["group"], "rank": rank(v, c), "value": v}))
    found.sort(key=lambda x: x[:2])
    if any(not c["trades"][x[2]["skill"]].get("alone") for x in found):   # "alone": only when there is no other trade
        found = [x for x in found if not c["trades"][x[2]["skill"]].get("alone")]
    out = [x[2] for x in found[:c["max_trades"]]]
    return out[:1] + [t for t in out[1:] if t["value"] >= c["second_floor"]]


def phrase(t):
    """"a grandmaster mage" / "an adept scribe"."""
    return ("an " if t["rank"][0] in "aeiou" else "a ") + t["rank"] + " " + t["word"]


def is_kin(t, npc_trade, c=None):
    """Whether the townsperson's own work touches this trade (a word listed under the skill in "kin" appears in its role, as a whole word)."""
    words = (c or cfg())["kin"].get(t["skill"], [])
    role = " ".join(str(npc_trade or "").lower().split())
    return bool(role) and any(re.search(r"(?<![a-z])" + re.escape(w.lower()) + r"(?![a-z])", role) for w in words)


def order_for(found, npc_trade, c=None):
    """The trades this townsperson would speak of, the one kin to its own work first; with a kin trade, only that one."""
    kin = [t for t in found if is_kin(t, npc_trade, c)]
    return kin[:1] if kin else list(found)


def sentence(found):
    """The one sentence of fact, written by code."""
    if not found:
        return ""
    return "The person you are talking to is " + " and ".join(phrase(t) for t in found) + "."


def may_remark(npc, character, found, npc_trade, first_line, rng=None, now=None, c=None):
    """Whether this reply may carry the trade remark; marks the cooldown when it does. First lines only.
    The cooldown is on attempts, not on confirmed speech: a reply that fails later still uses it up."""
    c = c or cfg()
    if not found or not first_line or not npc or not character:
        return False
    now = time.monotonic() if now is None else now
    key, cool = (str(npc), str(character)), c["cooldown_minutes"] * 60
    with _lock:
        last = _said.get(key)
        if last is not None and now - last < cool:
            return False
        share = c["kin_share"] if any(is_kin(t, npc_trade, c) for t in found) else c["greet_share"]
        if (rng or RNG).random() >= share:
            return False
        if len(_said) > 5000:   # past 5,000 entries, drop what has cooled. Not a hard cap: entries still cooling stay (Codex Profession 2, note 1)
            for k in [k for k, t0 in _said.items() if now - t0 >= cool]:
                del _said[k]
        _said[key] = now
        return True


def cue(found, npc_trade, female=None, c=None):
    """The prompt block for a reply that carries the remark: the fact, whether the character is a man or a woman when
    the shard said so (a first trial, 2026-12-10: left untold, townsfolk guessed "a man of your skill"), then the fixed
    instruction."""
    c = c or cfg()
    chosen = order_for(found, npc_trade, c)
    if not chosen:
        return ""
    sex = " They are a woman." if female is True else " They are a man." if female is False else ""
    return sentence(chosen) + sex + " " + c["remark"]


def opening(kind, found, respect, seed, town=None, away=False, c=None):
    """A trade-flavoured opening line for an errand ask of this kind, or None (= the plain approved line is said).
    `found` = describe(); the FIRST trade is the one spoken of. `respect` = the dial value (-100..100) or None.
    `seed` = the ask's ticket: the same ticket always gives the same line. `town` + `away` = where the errand goes,
    when that is another town; a row that names the town is used only then."""
    c = c or cfg()
    rows = (c.get("openings") or {}).get(kind) or []
    if not found or not rows or not isinstance(seed, str) or not seed:
        return None
    if _unit(seed, "share") >= c.get("opening_share", 0):
        return None
    t = found[0]
    town = town if away and _word(town) else None
    if isinstance(respect, bool) or not isinstance(respect, (int, float)) or respect != respect:
        respect = None

    def fits(r):
        return (("groups" not in r or t["group"] in r["groups"]) and ("skills" not in r or t["skill"] in r["skills"])
                and ("min_respect" not in r or (respect is not None and respect >= r["min_respect"]))
                and ("{town}" not in r["text"] or town is not None))

    ok = [r for r in rows if fits(r)]
    if not ok:
        return None
    r = ok[min(len(ok) - 1, int(_unit(seed, "row") * len(ok)))]
    a_trade = ("an " if t["word"][0] in "aeiou" else "a ") + t["word"]
    text = r["text"].replace("{a_trade}", a_trade).replace("{trade}", t["word"]).replace("{town}", town or "")
    return text if sayable(text) else None
