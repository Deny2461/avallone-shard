"""Supply runs (Projects/Avallone-Bandage-Run-Design.md in the wiki; decided by the owner in chat, 2026-12-17). A
townsperson asks the traveller to carry a crate of named goods: to a healer at a post in a dungeon that their town looks
after, or along one of a few fixed routes to a tradesperson in another town.

It is a locked box errand (errands.py, build 3) with its own route name, "supply". The shard rolls for it, fixes the coin,
makes the crate and takes it back; this module picks the route and the receiver and writes the sentences, by fixed
code, from supply.json. No model is called and nothing is written. Anything unsure returns None: no run is asked or
agreed on a guess. A town receiver must stand on the list of towns NOW, a post receiver on the list of posts NOW, and
the sender's own town and trade are read afresh both times."""
import json
import os
import re

import errands_text

PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "supply.json")
ROUTE = "supply"
GROUPS = ("opening", "ask", "yes", "wait", "thanks")
SLOTS = {"opening": set(), "ask": {"R", "town", "level", "cargo", "a_trade", "chapter"}, "yes": {"R"},
         "wait": {"R", "town", "level", "cargo"}, "thanks": {"S", "S_town", "sign"}}
LEVELS = {1: "first", 2: "second", 3: "third", 4: "fourth", 5: "fifth", 6: "sixth", 7: "seventh", 8: "eighth"}
CARGO = re.compile(r"^[a-z][a-z ]{1,39}$")       # it goes into a spoken line and into the crate's name
WORD = re.compile(r"^[A-Za-z][A-Za-z '\-]{0,39}$")
LINE_FIELDS = {"key", "text", "to", "chapter", "cargo", "place"}
_cache = {"mtime": None, "data": None}


def _need(ok, why):
    if not ok:
        raise errands_text.Refused("supply: " + why)


def _names(v):
    return isinstance(v, list) and v and all(isinstance(x, str) and x.strip() == x and x for x in v)


def check(d):
    """Every rule that can be checked without a person. Raises Refused with the first fault."""
    _need(isinstance(d, dict) and type(d.get("supply_version")) is int and d["supply_version"] >= 1, "supply_version")
    chapters, cargo = d.get("chapters"), d.get("cargo")
    _need(isinstance(chapters, dict) and isinstance(cargo, dict) and cargo, "chapters or cargo")
    for name, c in chapters.items():
        _need(WORD.fullmatch(name) and isinstance(c, dict) and CARGO.fullmatch(str(c.get("sign"))), f"chapter {name}")
    for key, text in cargo.items():
        _need(isinstance(text, str) and CARGO.fullmatch(text) and not errands_text.COIN.search(text), f"cargo {key}")
    seen = set()
    for group in GROUPS:
        for r in d.get(group) or ():
            key, text = r.get("key", ""), r.get("text")
            _need(errands_text.KEY.match(key) and key not in seen and not set(r) - LINE_FIELDS, f"line {key!r}")
            seen.add(key)
            _need(isinstance(text, str) and text and text == text.strip() and all(ord(c) >= 32 for c in text)
                  and not errands_text.DIGIT.search(text) and not errands_text.COIN.search(text), f"{key}: text")
            bare, slots = errands_text.SLOT.sub("", text), set(errands_text.SLOT.findall(text))
            _need("{" not in bare and "}" not in bare and not slots - SLOTS[group], f"{key}: slot")
            _need(r.get("to") in ("town", "post") and (r["to"] == "post" or "level" not in slots), f"{key}: to")
            _need(not slots & {"chapter", "sign"} or r.get("chapter") is True, f"{key}: names a chapter")
            _need("cargo" not in r or r["cargo"] in cargo, f"{key}: cargo")
        for to in ("town", "post"):              # a plain line for each kind of run, so a pick can never come up empty
            _need(any(r["to"] == to and not set(r) & {"chapter", "cargo", "place"} for r in d.get(group) or ()),
                  f"no plain {group} line for a {to}")
    ids = set()
    for r in d.get("routes") or ():
        rid = r.get("id")
        _need(isinstance(rid, str) and rid not in ids, f"route {rid!r}")
        ids.add(rid)
        _need(all(isinstance(r.get(k), str) and WORD.fullmatch(r[k]) for k in ("map", "from")), f"{rid}: map or from")
        _need(("town" in r) != ("post" in r) and WORD.fullmatch(str(r.get("town") or r.get("post"))), f"{rid}: town or post")
        _need("town" not in r or (r["town"] != r["from"] and r.get("to")), f"{rid}: receiver")
        # Codex Dungeon Healers 5 (H5-N01): typed, non-empty lists - a bare string here would be read letter by letter.
        _need(_names(r.get("trades")) and _names(r.get("cargo")) and all(c in cargo for c in r["cargo"]), f"{rid}: trades or cargo")
        _need(r.get("chapter") is None or r["chapter"] in chapters, f"{rid}: chapter")
    _need(ids, "no routes")
    return True


def load(path=PATH):
    m = os.path.getmtime(path)
    if _cache["mtime"] != (path, m):
        with open(path, encoding="utf-8") as fh:
            data = json.load(fh)
        check(data)
        _cache["data"], _cache["mtime"] = data, (path, m)
    return _cache["data"]


def ready():
    """1 when this brain can prove a supply run - the code is here and its data file passes every rule."""
    try:
        load()
        return 1
    except Exception:
        return 0


def plies(role, trades):
    """Is this role one of the trades - the trade itself or its guild's master? A wandering healer is not a healer here."""
    role = " ".join(str(role or "").lower().split())
    return any(role == t or role.startswith(t + " guildm") for t in trades)


def _receivers(w, route, sender):
    """[(id, name, role, map, place, level or None)] who this route may end at right now, in a fixed order."""
    if "post" in route:
        people = w.held.posts.get((route["map"], route["post"]), ())
        return sorted((p["id"], p["name"], p["role"], route["map"], route["post"], p["level"]) for p in people
                      if p["supply"] == route["from"] and p["level"] in LEVELS and p["id"] != sender)
    return sorted((p["id"], p["name"], p["role"], route["map"], route["town"], None)
                  for p in w.held.people(route["map"], route["town"])
                  if p.get("kind") == "resident" and plies(p["role"], route["to"]) and p["id"] != sender)


def runs(w, d, sender, posts=True):
    """Every (route, receiver) this townsperson could send a crate along now."""
    s = w.at(sender)
    if s is None or w.held is None:
        return []
    return [(r, to) for r in d["routes"]
            if (r["map"], r["from"]) == (s[0], s[1]) and plies(s[2]["role"], r["trades"]) and (posts or "post" not in r)
            for to in _receivers(w, r, sender)
            if to[1].lower() not in w.avoid and s[2]["name"].lower() not in w.avoid]


def digest(d, route, cargo, sender, to):
    """What a supply run asserts: who sends what to whom (id, name), where, and by which route."""
    record = [errands_text.SCHEMA, "box", ROUTE, route["id"], cargo, list(sender), [to[0], to[1]], [to[3], to[4], to[5]],
              route.get("chapter"), int(d["supply_version"])]
    return errands_text.hashlib.sha256(errands_text.canonical(record)).hexdigest()


def prove(w, req, ok, pick, data_gen):
    """The proof for the ask and again for the yes. At the ask the route is picked: first whether it goes to a post or a
    town, then the receiver, so that a long list of traders in one town does not crowd out the dungeon. At the yes the
    request names the receiver, and the same seed gives the same route, cargo and sentences."""
    try:
        d = load()
    except OSError:
        return None                                        # no data file: no run, and never a failed errand call
    step, sender, seed = req.get("step"), req.get("sender"), req.get("seed")
    if step not in ("ask", "accept") or not seed or not isinstance(sender, str):
        return None
    all_runs = runs(w, d, sender, posts=req.get("supply_post") is not False)
    if step == "accept":
        all_runs = [x for x in all_runs if x[1][0] == req.get("receiver")]
    else:
        ends = sorted({x[1][3:5] for x in all_runs})
        end = pick(ends, "supply.end", seed)
        all_runs = [x for x in all_runs if x[1][3:5] == end]
        to = pick(sorted({x[1][0] for x in all_runs}), "supply.to", seed)
        all_runs = [x for x in all_runs if x[1][0] == to]
    chosen = pick(all_runs, "supply.route", seed)          # one receiver now: which route to them, if there are two
    if chosen is None:
        return None
    route, to = chosen
    s, kind = w.at(sender), "post" if "post" in route else "town"
    cargo = pick(route["cargo"], "supply.cargo", seed)
    chapter = route.get("chapter")
    vals = {"S": s[2]["name"], "S_town": s[1], "R": to[1], "town": to[4], "cargo": d["cargo"][cargo],
            "a_trade": errands_text.a_trade(to[2]), "level": LEVELS.get(to[5]),
            "chapter": chapter, "sign": d["chapters"][chapter]["sign"] if chapter else None}

    def say(group):
        rows = [r for r in d[group] if r["to"] == kind and (not r.get("chapter") or chapter)
                and r.get("cargo") in (None, cargo) and r.get("place") in (None, to[4])]
        text = errands_text.fill(pick(rows, "supply." + group, seed)["text"], vals, w.lists["speech_max"])
        if not ok(text):
            raise errands_text.Refused("final check")
        return text

    out = {"step": step, "kind": "box", "route": ROUTE, "sender": sender, "receiver": to[0], "about": None,
           "line_key": None, "line_hash": None, "lists_version": w.lists["lists_version"],
           "digest": digest(d, route, cargo, (sender, s[2]["name"]), to), "data_gen": data_gen,
           "band": "far" if kind == "post" or not w.neighbours(s[1], to[4]) else "near",
           "receiver_map": to[3], "receiver_town": to[4], "sender_map": s[0], "sender_town": s[1],
           "cargo": vals["cargo"], "sign": vals["sign"], "level": to[5]}
    if step == "ask":
        out["opening_line"] = say("opening")
        out["ask_line"] = say("ask")
        no = errands_text.fill(pick(w.lists["no"], "box.no", seed)["text"], vals, w.lists["speech_max"])
        if not ok(no):
            raise errands_text.Refused("final check")
        out["no_line"] = no
    out["yes_line"], out["wait_line"], out["thanks_line"] = say("yes"), say("wait"), say("thanks")
    return out
