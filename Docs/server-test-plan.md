# Server test plan: 100 players on the 4 km world

**Status:** stages 1 and 2 passed, 27 December 2026. Stages 3 to 5 have not been started.

**The question:** can this ground, dug by 100 players on one dedicated server, stay fast, identical
for everyone, and safe on disk? The answer decides the engine and the ground design before a game is
built on them.

Numbers marked *(tune)* are proposed limits. Change them before a stage runs, never after seeing its
result. The rules being tested are in [terrain-spec.md](terrain-spec.md).

## The cases that count

Decided 27 December 2026. A hundred players digging within sight of each other is very unlikely, so it
is a **stress test**: worth knowing, but failing it alone changes nothing. The cases a stage must pass:

| Case | What happens |
| --- | --- |
| **Neighbouring mines** (biggest risk) | 3 mines within 100 m of each other, 2 players mining in each |
| **Group terraforming** (second) | 20 players shovelling together within 12 m of one spot |
| Everyone else | The rest of the 100 spread across the map, mostly walking, a shovel now and then |

All three run at once, with the group near the mines, so passing covers them separately too.

## 1. What this decides

| If the test shows | We decide |
| --- | --- |
| Every stage passes | Commit to Unity and to this ground design |
| Our digging rules, storage or save format are the limit | Fix them and rerun. Unreal would have the same problem, so this is not an engine result |
| Unity's collision, player movement or networking is the limit, and one focused attempt does not fix it | Run the failing stage in Unreal, where the digging rules are already ported |
| Only the 100-player stress test fails | Nothing changes. Note where the limit is |

## 2. Where we stand

Measured 27 December 2026 with a Windows dedicated server build of the current code (Unity
6000.7.1f1, `gaia4k`), on the development PC (Ryzen 9 7845HX, 32 GB). Simulated players acted inside the server, with no
network, saving or player bodies. Together, 100 of them made about 60 actions a second: a shovel
action every 2 to 3 seconds each, and an 11-swing tunnel about once a minute.

| Measure | 30 spread out | 100 spread out | 100 within 20 m |
| --- | --- | --- | --- |
| Digging work per update, average | 0.28 ms | 0.77 ms | 1.19 ms |
| Digging work per update, 99 in 100 under | 1.9 ms | 3.1 ms | 4.5 ms |
| Shovel action, average | 0.26 ms | 0.21 ms | 0.54 ms |
| Pickaxe swing, average | 0.83 ms | 0.71 ms | 0.73 ms |

- An update has 33 ms at 30 a second, so average digging used under 4% of it.
- The server was ready about 5 s after launch and used about 1.6 GB.
- **The most digging work in any one update was 23.5 ms.** Separately, one update in the 30-player run
  took 51 ms overall. Neither cause is known. Stage 1 finds them.
- About 30% of shovel actions hit ground already level, and about 15% of swings found nothing in
  reach. Real players waste fewer clicks, so later stages must report successful actions.
- These runs lasted about a minute. They say nothing about long uptime.

The load tool, `ServerLoad.cs`, predated the shovel and counted most successful shovel actions as
refused. The outcomes above were recounted from its messages. Stage 1 repaired it.

## 3. What had to change first

Found by reading the code. Each would have spoiled the test or a real server. **All six are done**; see
the stage 1 result.

| Today | Needed |
| --- | --- |
| Actions are made by moving a camera and clicking | One server action that takes a player, tool and target, and needs no camera |
| One undo list for the whole world, kept forever | Remove undo from the server, or keep a short list per player |
| Which ore a vein holds depends on the ground's current height there, the world's highest and lowest points, and its paint | Save those inputs once per world. Otherwise a restart after digging, or a map update, could turn iron into silver |
| Nothing records which plots differ from the original map | Track changed plots, so saves and joins send only differences |
| Baked worlds have a format version but no identity | Give each map an ID and version, so a save knows which map it belongs to |
| Rules use shared temporary state | Keep all ground changes on one thread for now, and make that explicit |

## 4. Stages

Cheapest and most likely to stop us first. A failed stage stops the plan until section 1 is applied.

### Stage 1: one clean action path

Make the changes in section 3 and repair the load tool. No networking.

**Passes when**
- Existing tests pass, and digging results match those from before the change.
- Digging takes under 2 ms average and 6 ms for 99 in 100 updates, with 100 players crowded *(tune)*.
- No update spends over 16 ms on digging, or the cause of each one that does is known.

**Result: passed.** Same PC and build type as section 2, on uncommitted work based on `a8aed25`. The
crowded case ran for five minutes with three seeds, because its cost grows as one spot fills with mines.
Seeds 2 and 3 ran side by side.

| 100 players | Average | 99 in 100 under | Most in one update |
| --- | --- | --- | --- |
| Limit | 2 ms | 6 ms | 16 ms |
| Within 20 m, 5 minutes, worst of 3 seeds | 1.40 ms | 5.1 ms | 11.9 ms |
| The same, last minute only | 1.56 ms | 5.9 ms | 8.7 ms |
| Spread out, 1 minute | 0.74 ms | 2.6 ms | 12.2 ms |

- **The crowded margin is thin.** By the fifth minute it was just inside the limit and still creeping up.
  Stage 5 has to show whether it levels off.
- The cost is rebuilding mine walls, about three quarters of the crowded work. Servers now build walls
  for collision only, and look each column up once. If more is needed, spread rebuilds over updates.
- The largest updates came in the first two seconds after launch, the first time each piece of code ran.
  A real server should warm up before letting players in.
- The 23.5 ms and 51 ms updates in the baseline did not come back. Their cause was never identified.
- Every finished tunnel had a floor where the rules say it should be, 1,461 across the three seeds.
- About 15 to 17% of crowded requests were refused, nearly all of them shovelling at the edge of a mine.

What was built: `DigServer` (checks reach, line of sight and pace, answers repeats once, moves the
material), `ServerGround` (collision once per update), a saved ore map (`-worldSave FOLDER`), a map
fingerprint, changed-plot tracking and a one-step undo list for servers.

Not tried: starting a saved world on a changed map. It should log a warning and keep its veins.

### Stage 2: 100 player bodies

100 server-controlled bodies walk, jump, enter mines and dig, in the cases that count and then in the
stress test. Still no networking. **This is the largest unmeasured cost**, and it depends on Unity rather than our rules.

**Passes when**
- The whole update takes under 16 ms for 99 in 100, leaving half for the rest of the game *(tune)*.
- Nobody falls through ground, including ground dug beside them a moment earlier.

**Result: passed.** Same PC and build type as section 2, on uncommitted work based on `b2b54ed`. Runs were
five minutes each, up to four at once on the one PC, which can only make them slower. Times are the whole
update, everything Unity does included, except waiting for the next one and the test's own checks.

| 100 bodies | Average | 99 in 100 under | Most in one update |
| --- | --- | --- | --- |
| Limit | | 16 ms | |
| The cases that count, worst of seeds 1, 2, 3 and 5 | 1.5 ms | 2.6 ms | 8.5 ms |
| Stress: 94 shovelling within 20 m, 6 mining nearby | 1.7 ms | 2.9 ms | 4.4 ms |

- **All 100 bodies together cost about 0.8 ms an update.** This was the largest unknown.
- **Nobody fell through the ground**, and no standing body was found without ground under it. Each run
  mined 450 to 510 m of ramps and galleries, with 14 to 18 walks out to the surface and most of them back.
  Taking away one brick and one terrain tile on purpose was noticed within a second.
- **The first 5 seconds are left out.** The worst update there was 18 to 21 ms, over the limit, as code ran
  for the first time. As in stage 1, a server should warm up before letting players in.
- **Two people cannot pass in a 1 m wide tunnel.** Miners walking out met their partner coming in and
  stopped. In the two runs that logged it, all 9 cases were another body; miners alone in a mine never
  got stuck. Players need to pass through each other, or squeeze by, or mines must be wider.

What was built: `PlayerBody`, the movement steps shared by the player's own controller and the server, and
`ServerPlay`, this test (`-terraformPlay NAME`).

Not covered: other players' bodies being sent anywhere, animation, combat, buildings, and terrain or
mines loading in and out as players travel. Bots know where they are going; people will find odder spots.

### Stage 3: save, restart, and change the map

The smallest real version of section 8 of the spec: a log of confirmed changes plus snapshots.

1. **Kill test:** stop the server without warning at 20 random moments during heavy digging.
2. **Old world:** replay 5 million actions *(tune)* to stand in for months of play. At about 0.2 ms
   each for the rules alone, that should take under half an hour, if speed holds as the world fills.
3. **Map update:** edit hills, paint and trees in the original map, bake it, and load the old save.
   Include an edit under an existing mine.

**Passes when**
- No confirmed action is lost, and ground, ore and inventory are identical after every restart.
- The old world loads in under 60 s and uses under 4 GB *(tune)*.
- Saving never adds more than 5 ms to an update *(tune)*.
- After a map update, untouched ground shows the new map and dug ground keeps its shape. Clashes are
  listed for a person to review, never resolved silently.

### Stage 4: 100 connections

Real network connections from bot programs that are separate from the server. Each bot keeps its own
picture of the ground it has been sent and compares it with the server's.

| Case | What happens |
| --- | --- |
| Spread out | Sites across the map |
| Neighbouring mines and group terraforming | As in the cases that count, with the group beside the mines |
| Stress | All 100 within 20 m. Reported, not required |
| Moving | Players run across the map, loading new ground as they go |
| Joining late | 20 players join the old world together, beside its largest mine |
| Poor connection | 150 ms delay each way, 3% of messages lost, some reconnecting |
| Cheating | Bots ask for actions out of reach, too fast, or repeated |

**Passes when**
- Not one difference between any bot's ground and the server's, once messages settle.
- Not one unit of material created or lost.
- With 100 ms round-trip delay, 95 in 100 clicks change the player's ground within 200 ms *(tune)*.
- A late joiner can play within 30 s on a 20 Mbit/s connection *(tune)*.
- Each player receives under 50 KB/s on average, movement included *(tune)*.
- Every cheating request is refused, and no bot is sent ore or tunnels it could not see.

Digging should be a small part of the traffic. If 100 crowded players each receive the other 99
positions 20 times a second at about 16 bytes, that alone is about 32 KB/s each. Mine changes will be
larger than the spec's 12-byte shovel message, because they include wall shapes and exposed ore.

### Stage 5: a long run

Stages 2 to 4 together for 8 hours, with players joining and leaving. Reserve 8 ms of every update
for a stand-in for combat, animals and buildings *(tune)*.

**Passes when**
- Fewer than 1 in 10,000 updates run over 33 ms *(tune)*.
- Memory stops growing once the world stops changing.
- It passes on a machine like the one we would rent, not only on the development PC.

After that, have real people play on it. Bots cannot say whether delay feels acceptable.

## 5. How to measure fairly

- Use a dedicated server build, never the editor.
- Run bots on a second computer for final timings. Bots on the server's PC are fine for checking
  correctness.
- Record typical, 99-in-100 and worst times. An average hides stutters.
- Repeat each timed case three times with different seeds, and report the worst.
- Keep results, settings and the commit they came from in `Docs/Scale`.

## 6. Networking choice

Keep ground messages in our own format, separate from any networking library. Whichever library we
use later for characters and items then does not affect the ground or its saves.

For stage 4, start with Unity's low-level Transport package. It is the least code between us and the
limit we are measuring. It is not installed yet, and choosing it here does not commit the game to it.

## 7. Not tested

- Combat, buildings, animals, inventory screens and voice, beyond the reserved time in stage 5.
- More than 100 players, larger maps, or several servers joined together.
- Graphics and frame rate on players' computers.
- Mine supports and collapse. These are not designed yet and could be costly, because one removal can
  affect a wide area. Repeat stages 1 and 4 when they exist.

## 8. Decisions needed

Before stage 4:

1. What kind of machine and monthly budget should a server fit?
2. Will players be able to host their own servers? That affects cheating, hardware and Linux support.

Any time: should players block each other in tunnels? (Stage 2 result.)
