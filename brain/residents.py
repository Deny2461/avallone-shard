"""Phase 6 step 1 (2026-12): an ordinary resident's own note.

The shard sends {"note": "..."} for one of the sixteen residents (Townsfolk/Residents.cs, avallone.residents.notes);
the words were written by us and approved by the owner (chat, 2026-12-26). With the residents setting on, the
note goes into the persona and the catalogue's random nature is left out for that NPC, so a cheerful ratcatcher is
never also given a gloomy temper by the draw. Setting off, or a note that is not plain: exactly as before.
Nothing is stored and no model call is made here."""
import re

NOTE = re.compile(r"^[A-Za-z][A-Za-z0-9' ,.;:!?\-]{0,799}$")


def describe(raw):
    """The note, or None: anything but a dict holding one plain note is refused whole."""
    if not isinstance(raw, dict) or set(raw) != {"note"}:
        return None
    note = raw.get("note")
    if not isinstance(note, str) or not NOTE.match(note):
        return None
    return note


def block(note):
    return "Who you are: " + note
