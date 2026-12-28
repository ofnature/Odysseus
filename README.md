# Odysseus

**Runs the Main Scenario unattended — and remembers where it stopped.**

<img src="images/icon.png" width="128" align="right" alt="Odysseus icon">

A Dalamud plugin for FFXIV that walks the Main Scenario quest by quest: travels to the right zone,
talks to the right NPC, makes the dialogue choices, fights what needs fighting, and hands solo
instances to BossMod Reborn and dungeons to [Theseus](https://github.com/ofnature/Theseus).

Progress is never kept in a file. It is read back out of the game's own quest state — quest id,
sequence, and the six server-side quest variables — so a crash, a logout or a plugin reload resumes
exactly where it stopped. That subsystem is called **the Wake**: the trail a ship leaves behind.

Beyond the story it also runs the recurring things that sit alongside it — allied society dailies,
custom deliveries, aether currents for flight, and any quest chain you point it at.

> **Status: 0.1.0, first cut.** Everything documented here is built and unit-tested (243 tests).
> In-game verification is in progress and the plugin is hidden in the repo listing until it is done.
> Treat it as something to watch rather than something to rely on.

---

## Installing

Add the third-party repository to Dalamud:

```
https://raw.githubusercontent.com/ofnature/Daedalus/main/repo.json
```

Odysseus appears in the installer once it is unhidden. Until then, clone and build:

```bash
dotnet build Odysseus.sln -c Release
```

### What it needs

| Plugin | Why | If missing |
|---|---|---|
| **vnavmesh** | walking and flying | movement stops; the step says so |
| **Lifestream** | teleports and aethernet hops | travel steps fail with the aetheryte named |
| **Charon** | the Esc press that skips a cutscene (TextAdvance is not needed for anything) | cutscenes play in full |
| **BossMod Reborn** or **Minerva** | solo instanced duties — whichever Settings names | stops at the entrance and waits for you |
| **Theseus** | full dungeons inside a quest | stops at the entrance and waits for you |
| **Artisan** | crafting for custom deliveries and crafting leves | the delivery or leve run stops and says what to craft |
| **Demeter** | gathering for quests, custom deliveries and Miner/Botanist/Fisher leves (and the gather lists) | hands to GatherBuddy Reborn instead |
| **GatherBuddy Reborn** | gathering when Demeter is not there, or switched off in Settings | the delivery stops and says where to find it |
| **Daedalus** | combat, and the fleet dashboard relay | fights are yours; no fleet view |

Every one of them fails open. A missing plugin degrades the feature that needs it and says so in
the window — it never throws inside a run loop.

---

## The windows

`/odysseus` or `/od` opens the main window. Each panel below has its own subcommand.

### Main — `/od`

The run itself: what quest, what step, and the controls. Compact mode strips it to the top three
lines for a corner of the screen.

```
┌─ Odysseus ───────────────────────────────── ≡ ▾ ✕ ─┐
│  ● Step            HW MSQ · 41 of 138 · 3h 12m     │
│                                                     │
│  QUEST ─────────────────────────────────────────    │
│  Mogwin's Trial · sequence 1                        │
│  Interact · Moghome (2 of 3) · vars 16 16 0 0 0 32  │
│                                                     │
│  THE WAKE ──────────────────────────────────────    │
│  Resumed at step 2 from game state after reload     │
│                                                     │
│  [ ▶ Start ] [ ⏸ Pause after step ] [ ⏭ Skip ]      │
│  [ ■ Stop  ]                       [ ↻ Retry ]      │
└─────────────────────────────────────────────────────┘
```

### Journal — `/od journal`

Every quest line the game knows, grouped the way the journal groups it. **Chronicles of a New Era**
is opened first — that is where trial, raid and hard-mode unlocks live.

Queue takes a quest *and everything it needs first*. Queueing the last quest of a line is enough;
the chain is resolved backwards for you.

```
┌─ Odysseus Journal ─────────────────────────────────────────────┐
│ [Search quests and categories    ] ☑ Hide completed ☑ Only w/  │
│                                                       paths     │
│ ▼ Chronicles of a New Era  (48)                                 │
│    ▼ Alexander  (12)                                            │
│       [+ Queue]  Alexander's Heart      #3000 · Lv 60           │
│       [+ Queue]  Heart of the Creator   #3001 · Lv 70 · 5 in    │
│                                                        chain    │
│    ▶ The Warring Triad  (6)                                     │
│    ▶ Return to Ivalice  (9)                                     │
│ ▶ Sidequests  (1330)                                            │
│ ▶ Class & Job Quests  (841)                                     │
└─────────────────────────────────────────────────────────────────┘
```

### Flight — `/od flight`

Aether currents, zone by zone. Flying needs every current in a zone, and they come from two places:
quests (mostly *side* quests, which is why running the MSQ alone leaves zones grounded) and objects
lying in the world.

**Queue** puts the quest-granted ones on the priority list. **Collect** walks to the loose ones and
attunes them — in the zone you are standing in only. Positions come from the converted paths, so a
current no path ever visited is counted and shown but not guessed at.

```
┌─ Odysseus Flight ──────────────────────────────────────────────┐
│  ( Flying in 31/48 zones )   ☑ Hide finished                    │
│                                                                 │
│  Zone                        Currents  Missing        Actions   │
│  (here) The Sea of Clouds       9/15   3 quest · 3    [Queue 3] │
│                                        ground        [Collect 3]│
│  Coerthas Western Highlands    12/15   0 quest · 3    [Collect 3]│
│  The Churning Mists            15/15   flying                   │
└─────────────────────────────────────────────────────────────────┘
```

### Deliveries — `/od deliveries`

Custom deliveries: this week's bonus routes, the shared allowance, and the scrip position.

The scrip table is the point of the window. **A turn-in that would push a scrip past its cap is
refused** with the numbers, rather than quietly wasting the overflow.

```
┌─ Odysseus Deliveries ──────────────────────────────────────────────┐
│ (Unlocked 9/12) (9/12 deliveries left) (Artisan ready)              │
│ (Demeter ready)      ☑ Test run — one delivery   Craft as [CUL ▾]   │
│                                                                     │
│ Client            Bonus  Deliveries  Satisfaction  Actions          │
│ [0] Zhloe Aliapoh ☐☐☐    3 / 6      rank 5        [Craft turn-in]  │
│                                                    [Gather] [Fish]  │
│ [5] Ehll Tou      ☐☑☐    0 / 6      rank 3·0/780  [Craft turn-in]  │
│ [6] Charlemend    —      —          —             [🔒 Unlock]       │
│                                                    5 quests · Lv 70 │
│                                                                     │
│ SCRIPS                                                              │
│ Currency                 Current   Cap   Max gain  Overcap          │
│ [2] Purple Crafters'       2,563  4,000     1,920      483          │
│ [6] Orange Crafters'       3,595  4,000     1,512    1,107          │
│                                                                     │
│ ▼ Spending                                                          │
│   ☐ Spend scrips automatically when a turn-in would overcap         │
│     ☑ Crafters' scrips: master recipe books I don't know (12 left)  │
│     ☑ Gatherers' scrips: regional folklore I don't know (5 left)    │
│     ☑ Command Materia — 100   [keep 20]  ×                          │
│     [Add an item…▾]      Keep in reserve [500]                      │
│   [🛒 Spend]  2 purchase(s) for 900 Purple Crafters' Scrip.         │
└─────────────────────────────────────────────────────────────────────┘
```

### Leves — `/od leves`

Leves, for levelling crafters and gatherers. Tick the classes, set a target level and how many
allowances to keep back, and **Start** takes them in order: it picks the leve that pays the most
experience per allowance at the class's level, has every item made first, takes the leve from its
levemete, and hands the items to the client — repeating until the next level, then picking again.
**Test run — one leve** does a single leve end to end. With **Keep going at the target level** ticked,
classes already there (max level included) go on doing leves once nothing is left to level, choosing
the one that pays the most gil per allowance.

Miner and Botanist leves are gathered by Demeter (0.1.25 or later) at the leve's own nodes: the run
takes the leve, initiates it where it starts, waits for the game to complete it and takes the lift back
to the levemete. Fisher leves are taken first, then Demeter catches the fish and the run hands them
in. The sheets do not say which levemete gives out a crafting leve, so Odysseus tries the
likeliest and remembers what each levemete's list showed. **Stop after this leve** finishes the leve in
hand and then stops.

**Buy materials with** has a tick each for company seals, scrips and bicolor gemstones, all off to begin
with. A crafting material that can be had no other way is bought with the ones ticked, once the leve is
taken. Gemstones only go on a monster drop Orion cannot hunt now. A leve that needs one that is not
ticked is skipped, and chat and the class's line in the window say which it was. This needs Demeter and
Orion loaded.

The run stops, with the reason in the window, when materials run out, when the allowances are down
to the number kept back, or when the only leves left are behind a levemete that is not unlocked.

The levemete table lists every levemete with an **Unlock** button that queues its quest chain, and
**Unlock all A Realm Reborn** queues every one the character can take. Each of those quests has the
character complete one battle leve. Odysseus runs the kill, escort, hunt and search leves on the
character's highest combat class, with Daedalus fighting; for the others the run holds there — do the
leve, press **Skip**, and it carries on to the hand-in.

Battle leves other than the unlock quests' own are not run.

### Allied Societies — `/od tribes`

The twenty societies, their rank, today's allowance, and a run button per society. Locked ones get
an **Unlock** button that queues the whole prerequisite chain.

### Others

| Command | Window |
|---|---|
| `/od config` | settings (below) |
| `/od fleet` | read-only dashboard of every character publishing over Daedalus's relay |
| `/od paths` | path browser, recorder and step editor |
| `/od log` | the run log — every step, why it stopped |
| `/od debug` | live quest state: accepted quests, sequences, the six variables |
| `/od stop` | stop whatever is running |

---

## Options

`/od config`

### Running

| Option | Default | What it does |
|---|---|---|
| **Enable Odysseus** | off | the master switch; nothing moves until this is on |
| **Continue into the next MSQ quest** | on | off = finish the current quest and stop |
| **Stop at level** | 0 (off) | park before a level cap or a duty sync level |
| **Cutscenes** | Skip | Skip them, Watch them (the roleplay choice — Esc and Yes skip one yourself), or Leave it to Charon (its own toggle decides). During runs Charon (`Charon.Cutscene.Set`, a lease renewed every 30 s) follows it, and TextAdvance too if it is installed |
| **Quest windows outside runs too** | off | With no run going: Accept on a quest offer, the reward chosen by the rules, Complete — for questing by hand. The settings line says what it last did |
| **Quest target indicators** | off | A marker over everything showing a quest icon and a line from you to each; hidden in cutscenes and loading screens, never takes a click |
| **Pick quest rewards** | on | Odysseus chooses by your rule order (role gear coffer, HQ gear, vendor value, gil, gear for your job — the first that matches, else the first reward) and presses Complete |
| **Skip optional side-quest pick-ups** | off | leave the side quests a story path collects on the way, and the walk to them — unless the story or the priority list needs one |
| **Preferred Grand Company** | — | which company the story joins when it asks |

### The Wake (resume)

| Option | Default | What it does |
|---|---|---|
| **Enable resume** | on | pick a half-finished quest back up from game state |
| **Confirm before resuming** | off | ask first instead of continuing straight away |

### Handoffs

| Option | Default | What it does |
|---|---|---|
| **Hand solo duties to the duty AI** | on | off = stop at the entrance. A lost duty is not retried — there are no quest-battle modules, so it would only lose again — and the run stays put until you win it; it never walks off. Duties the path data marks as not runnable unattended wait at the entrance without going in |
| **Duty AI** | BossMod Reborn | or Minerva, claimed for the fight and handed back after |
| **Hand dungeons to Theseus** | on | off = stop at the entrance. 8-player trials always stop |

### Priority list

| Option | Default | What it does |
|---|---|---|
| **Keep the list across sessions** | on | off = it lasts until the client closes |
| **Drop completed quests automatically** | on | prune entries the game says are done |

### Deliveries

| Option | Default | What it does |
|---|---|---|
| **Craft as** | current job | which crafter makes delivery items — Artisan switches you to it |
| **Spend scrips automatically** | off | only when a turn-in would otherwise overcap: goes to the exchange, buys what is ticked with the scrips that are full, then carries on delivering |
| **Crafters' scrips: master recipe books I don't know** | on | cheapest first, one copy each; never one you know or have in the bags. They are not read for you |
| **Gatherers' scrips: regional folklore I don't know** | on | the same for folklore; the tomes from before Dawntrail are bought in Old Sharlayan, the Crystarium, Foundation or Kugane |
| **Keep in reserve** | 500 | scrips spending will not touch |

### Display

| Option | Default | What it does |
|---|---|---|
| **Theme** | Day | Day (light blue) or Dusk |
| **Compact mode** | off | strip the main window to three lines |
| **Publish fleet status** | on | share progress with the fleet dashboard |

---

## For other plugins

| Gate | Returns | Meaning |
|---|---|---|
| `Odysseus.IsBusy` | `bool` | A run or job of ours is driving the character — a quest, an allied society day, a delivery, collecting currents, attuning, spending scrips, fetching from the chest — or will start without anyone asking: a society queued behind the one running. False with Odysseus switched off. |
| `Odysseus.RequestStopAfterRun()` | `bool` | Finish the step in hand and stop at the first point between steps where the character is free: out of any duty, out of combat (the fight is waited out), no dialogue, cutscene or menu up. Nothing after it starts — no next step, quest, daily, current or queued society — and nothing resumes by itself; Start picks up from the game's state. A step parked on you (a note, a duty to run by hand, a lost solo duty) is stopped where it waits. A delivery, scrip spending or a chest fetch already going is finished first. True when busy and stopping (asking again is not a toggle); false, with nothing changed, when idle. Spent once `IsBusy` reads false, or by a fresh start. For a plugin about to move the character (Argus): ask, then wait for `IsBusy` to read false. |
| `Odysseus.Quest.CanRun(uint questId)` | `bool` | Odysseus could run this quest now: not done, a path recorded or workable from the journal data, and nothing it needs first left undone. Busy is not "cannot". Takes the row id (70179) or Odysseus's own (4643). |
| `Odysseus.Quest.Start(uint questId)` | `bool` | Run that one quest, as Start does, with Stop after armed: it ends at the quest's completion and never rolls on. False when switched off, busy, or `CanRun` would say no — the reason is in the log and the status. |
| `Odysseus.Quest.Stop()` | — | Stops a quest that came through the gate. A run you started yourself is left alone. |
| `Odysseus.Quest.IsRunning` | `bool` | True only for a quest that came through the gate. |
| `Odysseus.Quest.GetStatusJson()` | `string` | `{schema, state, questId, sequence, step, status, reason}` — state is Idle, Refused, Running, Done, Faulted or Stopped. |
| `Odysseus.Assist.Lease(string caller, int seconds)` | `bool` | Lend Odysseus's dialogue handling to the caller while no run of ours is going: the Talk box is advanced, and a Request window is filled from the bags and handed over (plus the yes/no Hand Over raises) — only when the bags can cover it, never anything it did not ask for. Seconds are capped at 300; renew before they run out, or the lease lapses on its own. 0 releases that caller's lease. Cutscenes are left alone, and so are Odysseus's own settings: a lease is an explicit ask. False only for an empty caller. |
| `Odysseus.Assist.IsActive()` | `bool` | Any caller's lease is live. |

Odysseus also **reports** to Charon (0.1.80+), which hands the line to Styx for Discord: one post when a
whole run ends — a story run ("Reached level 50 — stopping as configured (12 quests, 3:20)"), one
society's dailies, a custom delivery run, or the work list — never one per quest or per daily, and a
fault always says why. Stops you make by hand, a quest another plugin asked for through
`Odysseus.Quest.Start`, and stops another plugin asked for are not posted. Without Charon nothing is sent.
With Debug mode on, Settings → Debug has **Send a test report**, which sends a line marked TEST the same way.

Gates are extend-only: a published gate never changes its signature or meaning. The one exception
is the `Odysseus.Gather.*` gates, which moved with the gatherer to **Demeter** as `Demeter.Gather.*`,
same shapes — see Demeter's README.

---

## Quest data

Odysseus runs from its own path format, and the quest paths come with it: there is nothing to
import. The library (`Assets/paths.pak`) is converted from an AGPL-licensed
[Questionable](https://github.com/PunishXIV/Questionable), and ships under AGPL-3.0 with credit and
terms in [`NOTICE.md`](NOTICE.md). Paths you record or edit yourself are used on top of it.

Converting is a developer's job. **Import** and **Export as one file** are in Debug builds only:
import the bundle, export the library, commit it, and the next release carries it. The converter's
source is in this repository (`Services/Paths/QuestionableImporter.cs`).

### Quests with no path

About a thousand quests in the journal have never been recorded by anyone. For those, Odysseus
works a path out of the game's own journal data — where the quest giver stands, where each
objective points, and who takes the quest back. It walks, talks and interacts and carries nothing
else: a quest wanting an emote, an item, a duty or a dialogue answer stops and says so, and a
derived path is never written to your library. Settings has the switch; the quest line says
*(derived path)* while one is in use.

Questionable's own bundle is not in this repository or the download, only the converted library
described in `NOTICE.md`. Paths recorded with Odysseus's own recorder are ours and ship freely.

---

## Building

```bash
dotnet build Odysseus.sln -c Debug     # what you run in-game while testing
dotnet build Odysseus.sln -c Release   # what ships
dotnet test Odysseus.Tests/Odysseus.Tests.csproj
```

Both configurations must build with zero warnings before a change is done. `Dalamud.NET.Sdk` 15.0.0,
API level 15, .NET 10.

---

## The suite

Odysseus is one of several plugins that share the Daedalus relay:

| | |
|---|---|
| [Daedalus](https://github.com/ofnature/Daedalus) | combat rotations, and the relay everything else publishes to |
| [Theseus](https://github.com/ofnature/Theseus) | dungeons |
| [Charon](https://github.com/ofnature/Charon) | collections |
| [Caduceus](https://github.com/ofnature/Caduceus) | manual mouseover healing |
| [SealBreaker](https://github.com/ofnature/SealBreaker) | FATEs |

---

## Licence

**GNU Affero General Public License v3.0** — see [COPYING](COPYING).

Odysseus was LGPL-3.0 until 2026-08-21. It is AGPL now because the quest paths it runs are converted
from [Questionable](https://github.com/PunishXIV/Questionable), which is AGPL-3.0, and a licence that
carries less than its sources cannot honour them. Everything Odysseus draws on and the terms it
draws on them under are listed in [NOTICE.md](NOTICE.md).
