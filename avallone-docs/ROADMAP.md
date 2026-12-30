# Avallónë — roadmap

From one talking innkeeper to a world that runs itself. Each phase ends in something a player can walk up
to and judge, and the later, bigger phases each get their own go/no-go decision once the earlier ones prove
fun.

**Key:** ✅ live on the shard · 🔧 built, in testing · ⏸️ built, shelved · 📐 designed, not built · 💡 planned idea

```mermaid
flowchart LR
    P0["0 · Harness ✅"] --> P1["1 · First talking NPC ✅"] --> P2["2 · Personas & lore ✅"] --> P3["3 · A companion ✅"]
    P3 --> P4["4 · Memory that lasts ✅"] --> P5["5 · Named NPCs & rumours<br/>(mostly ✅, rest paused)"]
    P5 --> P6["6 · Daily life (started)"] --> P7["7 · Enemies 💡"] --> P8["8 · Quests 💡"]
    P8 --> P9["9 · Economy 💡"] --> P10["10 · Society 💡"] --> P11["11 · Settlements 💡"]
```

---

## Done

### Phase 0 — The harness ✅
The plumbing, before anyone says a word: the gateway, priority queue, deadlines, circuit breaker, kill
switch, stable AI identities, and metrics.
*Done when:* the shard played normally with the model machine unplugged, and nobody could tell.

### Phase 1 — The first talking NPC ✅
**Mirabel**, innkeeper of the Blue Boar in Britain. Short memory, structured replies, stale replies thrown
away, and no actions that change the world.
*Done when:* a natural five-minute conversation, and sensible fallbacks with the model switched off.

### Phase 2 — Personas and lore ✅
Personalities as data files the brain reloads without a restart. Lore comes in from an approved, canon-only
source. Admin commands came too (`[ai status`, `[ai on|off`…).

### Phase 3 — A permanent companion ✅
A dedicated companion type (the stock hireling deletes itself when unpaid, so it was unsuitable), with
deterministic trust, follow / wait / go home, its own horse, and healing its owner.

### Townsfolk talk ✅
Every shopkeeper and townsperson answers through one shared townsperson persona, with real shop words left to
the game.

### Phase 4 — Memory that lasts, and a personality that grows ✅

| Step | Delivers | |
|---|---|---|
| 4a1 | Restore-safe event ledger (epochs, outbox, acknowledgements) | ✅ |
| 4a2 | Memory in conversation (episode recall, restart-safe history) | ✅ |
| 4b | Tiered secrets for the first companion | ✅ |
| 4c1 | Turning points and personality traits | ✅ |
| 4c2 | Reflection and beliefs, first in shadow mode, then live | ✅ |
| 4d | Soak: deliberate failure tests in the brain and in game, plus fixes | ✅ |
| 4e | Companion gear, and typo-tolerant names for every NPC | ✅ |

Along the way: **answering without the name** (a short conversation window plus a real game-command
list; replaced in Phase 5 by the conversation lock) ✅, and **NPCs answer only what is meant for them** ✅.

### The wanderer prototype ✅
One sellsword who travels, hunts, sells, banks and rests on his own, with route planning: the first step
toward NPCs who "do their own thing".

## In progress

### Phase 6 — Daily life (started December 2026)

| Step | Delivers | |
|---|---|---|
| Residents | Sixteen ordinary people who are not shopkeepers, in two towns, each with a written character, a stored life and a few lines said in passing | ✅ |
| Routines, first slice | Two residents keep a morning timetable at a dock: the walk along the roads, tasks, a rest, and a greeting when they meet | ✅ |
| Talk between townsfolk | Two townsfolk trade a few model-written lines about everyday things; a player's conversation comes first | ✅ |
| Town chatter | In every town the people of 42 trades do small acts, call out and open talk with a neighbour; stop to watch and something more happens; about one line in eight touches the lore of the land | ✅ |
| Strolling | Ordinary townsfolk walk a few tiles from their place and stand a while | ✅ |

Live, and so far played by one player. Still to come: afternoons and evenings, routines for the other residents,
and fuller towns.

### Phase 5 — Named NPCs and rumours (paused December 2026)

Paused so that daily life could start. The steps still marked 📐 or 💡 below are parked, not dropped.

| Step | Delivers | |
|---|---|---|
| 5a | Deed feed, played-time clock, the rumour network | ✅ |
| 5b | Townsfolk and the innkeeper tell the live rumours | ✅ |
| 5c-1 | Shared layer for named NPCs; durable memory for the innkeeper | ✅ |
| 5c-2 · 2a-0 | A decency rule for every NPC | ✅ |
| 5c-2 · 2a | Structured memory cards | ✅ |
| 5c-2 · shop fix | Buying and selling lines that name nobody stay with the game | ✅ |
| 5c-2 · 2b | Relationship dials, gifts and likes, **the two moons**, companions travel on Recall | ✅ |
| 5c-2 · guard | Money talk kept out of what NPCs remember, so a claimed debt can't be built up over visits (replaced an always-on "no money promises" line) | ✅ |
| 5c-2 · 2c | **NPC mood** (one per NPC per day), an automatic shop hint, reflection v2 | ✅ |
| 5c-2 · step B | A **nature** for every townsperson, a **conversation lock** (who you are talking to), a repeat catcher | ✅ |
| 5c-2 · stage A1 | NPCs notice the companions and pets travelling with you, and now and then speak to or about them | ✅ |
| 5c-2 · stage A2 | Your companion and an NPC trade a few lines (a shared two-speaker engine, later reused for villagers talking to each other) | ✅ |
| 5c-2 · stage A3 | NPCs remember who they have talked with (step 1: that they met; step 2: which broad subjects, so they vary what they talk about) | ✅ |
| 5c-2 · promise guard | A stronger guard that spots a claimed promise and rewrites a reply that gives in | ⏸️ |
| 5c-2 · 2d | **The rumour step:** a player can correct a story about themselves; serious stories no longer drift; real stories open with one plain sentence; made-up gossip travels as stories; the companion adds a line after gossip; weather follows the game's rain and snow; speech colours ("how sure the teller is" was dropped) | ✅ |
| 5c-2 · 2e | **Who heard what:** NPCs stop volunteering stories you have heard, and rarely repeat them when asked; big deeds travel further; a town's **reputation** of a player; **a past for every townsperson**; gossip habits; ask about yourself; "Name, any news?" beside the crier; "bank" only near a banker; **the NPC decides whether to tell** | ✅ |
| 5c-2 · townsfolk 1 | **The place keeps the person:** an identity lock for every resident townsperson (same name, looks and memory after a respawn or a restore); the shard tells the brain who lives in each town; town, kingdom and world kept apart | ✅ |
| 5c-2 · townsfolk 2 | **Townsfolk lives:** a stored age, household and kin for every resident, the facts written by code and never made up by the model; relatives in the same town name each other; a personality that holds from visit to visit; **knowing their town** (direction and rough distance to the nearest bank, healer, inn, smith and more) | ✅ |
| 5c-2 · errands 1 | **Errands:** a townsperson who knows you a little asks a favour: carry word to a relative, ask after kin in another town and bring the answer back, or an introduction. Every errand sentence and the pay are written by code; a small fixed sum in gold, and standing with both townsfolk; an errand log (`[Errands`). Live, and so far only lightly play-tested | ✅ |
| 5c-2 · errands 2 | **Goods orders:** a townsperson with a trade asks for an exact amount of the goods their trade uses (ingots, boards, cloth, leather, bottles, blank scrolls, reagents), sized to the character's skill; the player is handed an empty commodity deed and brings it back filled within six hours of play. Pays more than a vendor charges, now and then with an item, and a supplier's gift of the player's choice every fifth order. A plain "sure" or "I can do that" now accepts a job that has been described. Live, and so far played by one player | ✅ |
| 5c-2 · errands 3 | **Locked boxes:** a townsperson hands over a locked box to carry to someone in another town. It cannot be opened, picked or used as storage; dropping it on its receiver pays a sum in gold fixed at the offer. An ordinary item that can be insured or lost; the box is removed when its errand lapses or is set aside. In the same build, no errand of any kind sends its carrier into a town that most characters cannot enter. Live, and so far played by one player | ✅ |
| 5c-2 · trade 1 | **Trade and rank:** townsfolk can tell a character's trade and rank from the skills they have learned, say a short word about it on a share of first greetings, and may flavour the opening line before an errand ask. Live, and so far played by one player | ✅ |
| 5c-2 · posts 1 | **Healers at a post:** a town healer on each level of one dungeon, who knows the level, the town they come from and what shares the place with them; one of them a fixed named person. Live, and so far played by one player | ✅ |
| 5c-2 · posts 2 | **Healers at a post join the world:** a stored life of their own, one cousin in their home town who can speak of them, late news from the town that supplies them, and small talk that fits the place. Also five approved hint lines for goods orders in place of one. Live, and so far played by one player | ✅ |
| 5c-2 · posts 3 | **Supply runs:** a sealed crate of named goods from Moonglow's healers and traders to a healer at the post in the dungeon (better pay the deeper the level), or between traders on six town routes; four healers' chapters sign the crate. In the same build: follower slots that grow with taming skill, a yes with a slipped key still agrees, and a banker in Cove. Live, and so far played by one player | ✅ |
| 5c-2 · trade 2 | Townsfolk who know what a character has accomplished | 💡 |
| 5c-2 · errands 4 | A lock on the box that a skilled character may pick, and something worth finding inside; a shop that improves as it is supplied; carrying real news to a town it has not reached; a need that travels as gossip | 💡 |
| 5c-2 · next | Lives for townsfolk who settle in a town later (so far only those present at the first build have one) | 💡 |
| 5c-2 · rest | More named characters in town, with their own placement file | 📐 |
| 5c-3 | Six new named NPCs | 📐 |
| 5d | A storyline that moves on its own over months of played time, surfacing as rumours | 📐 |
| 5e | Soak test, and the "done" test | 💡 |

*Phase 5 is done when* something a player did in the morning is mentioned, second-hand, by an innkeeper in
another town that evening, and the named NPCs feel like people who know you.

**Also queued for companions:** secrets that surface at a fitting moment instead of only when asked ·
companions as pack mules · jewellery and magic gear, one property at a time · sound-alike name matching
(logged only today).

**Model work:** the brain moved to a newer home model machine, and after a trial of its own, to the larger
Gemma 4 26B model (November 2026). Mood went live on it.

## Coming next

### Phase 6 — Daily life, the rest 💡
Full NPC schedules (sleep, work, tavern, temple) for many more people, driven by cheap deterministic code, with
the model adding colour. The first pieces are live (see In progress above).

### Phase 7 — Enemies with personality 💡
Brigand leaders, orc captains and liches who taunt, bargain, threaten, parley and surrender, aware of who
they are fighting. A high-level tactical advisor (flee, call allies, focus the healer) on top of the stock
combat AI. Later: named villains who remember their defeats and come back.
Built after daily life on purpose: camps that keep watches and enemies who talk among themselves reuse its schedules
and its talk between characters.

### Phase 8 — Quests from templates 💡
The model writes the story and the dialogue. The server picks the template (fetch, slay, escort,
deliver), the target and the reward from validated tables. No made-up rewards. Quest givers remember who
helped them.

## Further out (each its own go/no-go)

### Phase 9 — Economy 💡
Prices that follow supply and demand the server tracks, and craftspeople producing over time.

### Phase 10 — Society 💡
Factions and towns with relationships, plus NPC friendships, rivalries and feuds. The goal is **a couple of
hundred NPCs visibly living their lives**: most of them cheap and scripted, with the model reserved for the
ones a player is actually talking to.

### Phase 11 — Settlements 💡
Settlers who move and build: the server picks a valid plot (no blocking roads, nowhere near players' houses,
a cap per region), places a house from an approved template, and the NPC moves in. A slow "world
director" schedules festivals, raids and disasters.
*Done when:* a player comes back after a week away to find things changed that nobody scripted, and that
make sense.

## Ideas being weighed

- Should background townsfolk answer at all when spoken to, or stay part of the scenery?
- Background decisions could move to a second, CPU-only model machine once there are many wanderers.
- A meaning-level moderation check, on top of the word list.
- Embedding search for memory, but only if the full-text recall visibly misses things.
- Talking guards.
