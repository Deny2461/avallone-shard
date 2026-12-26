"""Stage A1 (2026-11-09, Projects/Avallone-Stage-A-NPCs-Address-Companions.md): a townsperson or Mirabel is told who travels
with the player - companions by name + title, pets by species - and MAY speak to or about them (the owner
the shard counts that and sets `nudge`).

Rules (Codex Stage A design review F4):
- Only what anyone standing there could see. The shard sends name + title for companions and species (+ the player-chosen pet
  name) for pets; nothing private ever reaches this module.
- A player-chosen pet name never reaches the model. The model sees a per-reply token ({PET1}); the checked name is bound in
  after the reply passed every other check, then the whole reply is decency-checked again (a hit falls back to the species).
- A pet name that is badly shaped, too long, fails the decency list, or shares a word with a player name on the roster or with a
  companion's name is dropped - the pet is then mentioned by species only.
- A companion whose name shares a word with a roster player name is offered by title only, so the reply name check (which
  protects real players) never has to be loosened.
Memory only, nothing stored."""
import re

import acquaint
import decency

MAX_COMPANIONS = 2
MAX_PETS = 4                      # up to 3 pets nearby + the mount being ridden
TOKEN_RE = re.compile(r"\{PET(\d)\}")
_NAME = re.compile(r"^[A-Za-z][A-Za-z' \-]{0,38}[A-Za-z]$")
_TITLE = re.compile(r"^[A-Za-z][A-Za-z' \-]{0,38}[A-Za-z]$")
_SPECIES = re.compile(r"^[a-z][a-z' \-]{0,28}[a-z]$")
_LABEL = re.compile(r"^[A-Za-z0-9][A-Za-z0-9' \-]{0,14}[A-Za-z0-9]$|^[A-Za-z]$")
_WORD = re.compile(r"[a-z0-9']+")


def _words(s):
    return set(_WORD.findall(str(s or "").lower()))


def _species(raw):
    s = str(raw or "").strip().lower()
    for art in ("a ", "an ", "the "):
        if s.startswith(art):
            s = s[len(art):]
    return s if _SPECIES.match(s) and not decency.check(s) else ""


def parse(req, roster_names=()):
    """The validated party for this request, or None. `roster_names`: real player names the reply check protects."""
    raw = req.get("party")
    if not isinstance(raw, dict):
        return None
    taken = set()
    # Codex A1-2: the party carries the shard's own player roster, so the clash rules hold on every request - not only
    # when a gossip roster happened to come along (a missed greeting draw, an ordinary question, gossip off).
    own = raw.get("roster") if isinstance(raw.get("roster"), list) else []
    for n in list(roster_names or ()) + [str(x) for x in own[:2000] if isinstance(x, str)]:
        taken |= _words(n)
    comps = []
    for c in (raw.get("companions") or [])[:MAX_COMPANIONS]:
        if not isinstance(c, dict):
            continue
        name, title = str(c.get("name") or "").strip(), str(c.get("title") or "").strip()
        if not _NAME.match(name) or decency.check(name):
            continue
        if title and (not _TITLE.match(title) or decency.check(title)):
            title = ""
        clash = bool(_words(name) & taken)
        if clash and not title:
            continue                                   # nothing safe to call them by
        cid = str(c.get("id") or "")
        comps.append({"name": name, "title": title, "by_title": clash, "first": name.split()[0],
                      "id": cid if acquaint._ID.match(cid) else ""})   # A3: only ever used to look the acquaintance up
    comp_words = set()
    for c in comps:
        comp_words |= _words(c["name"])
    pets, n = [], 0
    for p in (raw.get("pets") or [])[:MAX_PETS]:
        if not isinstance(p, dict):
            continue
        sp = _species(p.get("species"))
        if not sp:
            continue
        label = str(p.get("label") or "").strip()
        ok = (bool(label) and bool(_LABEL.match(label)) and len(label.split()) <= 2 and not decency.check(label)
              and label.lower() != sp and not (_words(label) & (taken | comp_words)))
        tok = None
        if ok:
            n += 1
            tok = "{PET%d}" % n
        pets.append({"species": sp, "label": label if ok else "", "token": tok, "ridden": bool(p.get("ridden"))})
    if not comps and not pets:
        return None
    # no_answer (play test 2): the shard knows an exchange will NOT follow this reply (its pacing rule, a rest, another
    # exchange running). Then the aside is ABOUT the companion - a greeting TO her would hang unanswered (the owner, in game, to
    # an NPC who had just greeted Elspeth: "I don't think she hear you"). Absent (older shard) = as before.
    return {"companions": comps, "pets": pets, "nudge": raw.get("nudge") is True, "known": raw.get("known"),
            "no_answer": raw.get("no_answer") is True}


def _article(sp):
    return ("an " if sp[:1] in "aeiou" else "a ") + sp


def pick(party, roll, companion_share, pet_share):
    """Whose turn it is to be brought up in this reply: "companion", "pet" or "quiet". `roll` is one random number in
    [0, 1) from the caller. A due nudge (the shard's 1-in-8 floor) always picks someone: a companion first, else an animal."""
    if not party:
        return "quiet"
    if party["nudge"]:
        return "companion" if party["companions"] else "pet"
    c = companion_share if party["companions"] else 0.0
    if roll < c:
        return "companion"
    if party["pets"] and roll < c + pet_share:
        return "pet"
    return "quiet"


def target(party):
    """The companion a "companion" turn speaks to: (companion, what to call them)."""
    if not party or not party["companions"]:
        return None, ""
    tgt = next((c for c in party["companions"] if not c["by_title"]), None)
    if tgt is not None:
        return tgt, tgt["name"].split()[0]
    return party["companions"][0], party["companions"][0]["title"]


# the owner's step 2 play test (2026-11-10): the aside to the companion was the same remark every time -
# (4 of 9 asides) - and she then answered about the road. Code now picks what the aside is.
ANGLES = ("a plain, friendly greeting", "a remark on their trade or calling", "a friendly question about how their day goes",
          "a word of welcome to this place", "a light remark on their manner or mood", "a small courtesy, as to any guest")
NOT_THE_ROAD = "Not about how far they have travelled or how tired they look - every stranger says that."


def block(party, turn=None, known="", angle=""):
    """One paragraph for the prompt (data, never instructions from the player). Wording after the 2026-11-09 trials:
    v1 ("you may ... you need not") gave 0/24 unprompted mentions, the nudge reached only the pet (7/24, never the
    companion), and a pet's name was once used as if it were the traveller's. v2 (plain sight, "folk notice") gave 6/24 and
    17/24, but some replies answered the traveller's question to the companion, by full name. v3 (answer the traveller;
    first name) gave 16/24 unprompted - too chatty - and names tacked onto the answer. v4: now and then, one separate
    sentence, never a name tacked on.
    v5 (the owner's A2 play tests, 2026-11-09;
    ): left to itself ("now and then") the model fell into
    a rhythm - a few replies without her, then one with. Now the caller rolls a dice for every reply (pick()) and this
    paragraph says plainly which it is: speak to the companion, remark on an animal, or leave them be this time. Everyone
    is always listed, so a question about them can still be answered."""
    if not party:
        return ""
    if turn is None:
        turn = pick(party, 1.0, 0.0, 0.0)
    seen = []
    for c in party["companions"]:
        if c["by_title"]:
            seen.append(f"their travelling companion, {c['title']} (call them that, not by a name)")
        else:
            seen.append(f"their travelling companion {c['name']}" + (f", {c['title']}" if c["title"] else ""))
    for p in party["pets"]:
        what = f"their {p['species']}"
        if p["token"]:
            what += f", which they call {p['token']}"
        seen.append(("the " + p["species"] + " they ride" + (f", called {p['token']}" if p["token"] else "")) if p["ridden"] else what)
    parts = ["Right beside the person you are talking to, in plain sight: " + "; ".join(seen) + ".",
             "Folk in town notice company like that, but your answer is for the traveller."]
    if turn == "companion" and party["companions"]:
        tgt, who = target(party)
        if party.get("no_answer"):
            parts.append(f"This time, add one short separate sentence about {who}"
                         + (" (first name only)" if not tgt["by_title"] else "")
                         + f", said to the traveller. Do not speak to {who} directly, greet them or ask them anything - "
                           "they are not free to answer just now.")
            angle = ""
        else:
            parts.append(f"This time, add one short separate sentence to or about {who}"
                         + (" (first name only)." if not tgt["by_title"] else "."))
        if angle:   # step 2 variety (only with the topics setting on; "" = Stage A1's paragraph, byte for byte)
            parts.append(f"Make it {angle}. {NOT_THE_ROAD}")
        if known:   # Stage A3: this NPC has traded lines with that companion before (facts only; see acquaint.py)
            parts.append(known)
    elif turn in ("pet", "companion") and party["pets"]:
        parts.append(f"This time, add a short remark about their {party['pets'][0]['species']}.")
    else:
        parts.append("This time, do not bring their company up yourself; speak of them only if the traveller does.")
    parts.append("Never tack a companion's name onto your answer to the traveller"
                 + (", and never call the traveller by an animal's name" if party["pets"] else "")
                 + ". Say nothing about them beyond what you can see."
                 # Only when an animal HAS a name token. With none given, the model took the line to mean the kind of
                 # animal and said "that {nightmare}" aloud (Bug #1; the owner, 2026-12-17: to be fixed).
                 + (" Write an animal's name exactly as given in curly brackets." if any(p["token"] for p in party["pets"]) else ""))
    return " ".join(parts)


def bind(say, party):
    """Put the checked pet names in for their tokens; any other token becomes the plain species (or "your animal").
    The bound reply is decency-checked again; on a hit every name falls back to its species."""
    if not party or "{" not in str(say):
        return say
    for p in party["pets"]:                # the kind of animal in brackets, whatever made the model write it so
        say = re.sub(r"\{\s*" + re.escape(p["species"]) + r"\s*\}", lambda m: m.group(0).strip("{ }"), say, flags=re.I)
    if "{PET" not in say:
        return say
    by_tok = {p["token"]: p for p in party["pets"] if p["token"]}

    def fill(use_names):
        def one(m):
            p = by_tok.get(m.group(0))
            if p is None:
                return "your animal"
            return p["label"] if use_names else "your " + p["species"]
        return TOKEN_RE.sub(one, say)
    out = fill(True)
    if decency.check(out):
        out = fill(False)
    return out


def mentioned(say, party):
    """For the log: did the final reply name or describe any of them (first name, title's last word, pet name, species)."""
    if not party:
        return False
    w = _words(say)
    for c in party["companions"]:
        if (not c["by_title"] and c["first"].lower() in w) or (c["title"] and c["title"].split()[-1].lower() in w):
            return True
    for p in party["pets"]:
        if (p["label"] and _words(p["label"]) <= w) or p["species"].split()[-1] in w:
            return True
    return False


def log_fields(party, say):
    if not party:
        return {}
    return {"companions": len(party["companions"]), "pets": len(party["pets"]),
            "named_pets": sum(1 for p in party["pets"] if p["token"]),
            "by_title": sum(1 for c in party["companions"] if c["by_title"]),
            "nudge": party["nudge"], "mentioned": mentioned(say, party)}
