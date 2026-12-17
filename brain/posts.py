"""Dungeon healers, piece 1 (2026-12): a townsperson at a POST - a place that is not a town, such as a level of a dungeon.

The shard sends three facts it owns (Avallone/AvalloneSpawns.cs, from Data/Avallone/spawners.json): where the post is, in
words ("the third level of Deceit"); the town the person comes from; and, for a person whose past the owner has fixed, that
past in a few plain sentences. Code writes the sentences below from them; the model never picks a level or a town.
Nothing is stored. Anything not exactly as promised costs the whole block, never the reply.
"""
import re

WHERE = re.compile(r"^[A-Za-z][A-Za-z' ]{0,79}$")
HOME = re.compile(r"^[A-Za-z][A-Za-z' \-]{0,39}$")
COMPANY = re.compile(r"^[A-Za-z][A-Za-z' ,\-]{0,159}$")
STORY = re.compile(r"^[A-Za-z][A-Za-z0-9' ,.;\-]{0,399}$")


def describe(ask):
    """The post facts of a request, checked: {"where", "home", "story", "company"} (all but where may be ""), or None."""
    if not isinstance(ask, dict):
        return None
    where, home, story = ask.get("where"), ask.get("home"), ask.get("story")
    if not isinstance(where, str) or not WHERE.fullmatch(where):
        return None
    if home is None:
        home = ""
    if story is None:
        story = ""
    if not isinstance(home, str) or not isinstance(story, str):
        return None
    if (home and not HOME.fullmatch(home)) or (story and not STORY.fullmatch(story)):
        return None
    company = ask.get("company")
    if company is None:
        company = ""
    if not isinstance(company, str) or (company and not COMPANY.fullmatch(company)):
        return None
    return {"where": where, "home": home, "story": story, "company": company}


def at_post(raw):
    """True when the request carries a valid post. Never raises."""
    try:
        return bool(describe(raw))
    except Exception:
        return False


def lines(post):
    """The block added to the persona for a person at a post. "" for nothing."""
    if not post:
        return ""
    out = [f"Your post: you live and work on {post['where']}. When you say \"here\", you mean that place and no other. "
           "It is a dungeon, not a town: there are no shops, inns, streets or houses here, only your post and whoever "
           "comes through alive or dead. There are no guards here either: never send anyone to a guard. Never say "
           "which level or which dungeon this is in any other words than those.",
           # First dev play of piece 2 (2026-12-15): asked how she was, one spoke of herbs drying in the light and
           # another of ships out at sea - town small talk, said underground.
           "You are deep underground: there is no daylight, sky, weather or sea here, and you keep no shop and no "
           "counter. When you make small talk or say how your day is, it is about this place and your work here, in "
           "your own words - a different small thing each time, never the same remark twice."]
    if post.get("company"):
        out.append(f"What shares this place with you: {post['company']}. They leave you alone, but they are deadly to anyone else who comes here. Speak of them when it fits "
                   "- a dry word about your company, or what a traveller should expect to meet here - and name no "
                   "creature that is not in that list.")
    if post["home"]:
        out.append(f"The town you come from is {post['home']}.")
    if post["story"]:
        out.append("Your own past, which is fixed - speak of it in your own words when it fits, and never change it or "
                   f"add to it: {post['story']}")
    return " ".join(out)
