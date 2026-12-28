# Server test plan: 100 players on the 4 km world

**Status:** stages 1 to 3 passed, 27 December 2026. Stage 4 passes for the cases that count, with parts still to run.
Stage 5 has not been started.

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

### Two players over a network

**Works, 27 December 2026.** A server program and separate copies of the game, joined by Unity Transport.
The server decides every dig and every step. Players send keys and clicks and are sent what the ground
now is, never the rules or the ore map. All runs were on one PC.

| Scripted runs of 25 to 40 s | Same PC | 50 ms each way, 3% of messages lost |
| --- | --- | --- |
| Ground checks that differed from the server | 0 | 0 |
| Click to answer, typical | 22 to 33 ms | 133 to 144 ms |
| Click to answer, 95 in 100 under | 22 to 44 ms | 300 to 345 ms |
| Received by each player | about 3 KB/s | about 3 KB/s |

- **Shovels now show at once**, and the server corrects them if it disagrees. On the poor connection 1
  guess in 230 was wrong, all of them with two people working one patch. The pickaxe still waits, and so
  does a shovel within about 6 m of dug ground, where a tunnel or a rim may have a say.
- Someone joining after about 125 digs was sent 20 KB and matched at once.
- Players pass through each other. Digging sends about 400 bytes an action.

**To try it:** in Unity, Terraform > Multiplayer > 1. Build, then 2. Start Server and Two Players.
By command line: `-server` or `-connect ADDRESS`, both with `-world gaia4k`. See `NetMode.cs`.

Not built: sending each player only the ground near them; hiding tunnels a player cannot see;
showing a pickaxe swing before the server answers. Undo and the ore view are off online. `O` still jumps to the next
vein, as a testing aid that a real server must not offer.

### Stage 3: save, restart, and change the map

**Passed, 27 December 2026**, on one PC, with the server build.

| Test | Limit | Result |
| --- | --- | --- |
| Killed without warning, 20 times, 60 bots digging, 4,989 digs | Nothing confirmed is lost | Nothing lost: ground and packs matched what players had been told, every time |
| Next start after each kill | Identical | Identical, checked by a separate program that reads the save its own way |
| 5 million actions: load to ready | 60 s | About 55 s, 43 s of it working out which ore shows on walls |
| The same: memory | 4 GB | 2.9 GB. The save is 450 MB |
| Slowest save, 100 players, 60 s runs | 5 ms | 3.2 ms; 0.06 ms on average |
| Hills and paint changed everywhere, under mines too | See below | Dug ground, blocks and packs unchanged; 20 places listed |

- **The old world:** 400 places, 3 actions in 5 shovelling and 2 in 5 mining. 13 million columns of dug ground.
- **The old world was made at full speed**, about 4,000 actions a second. Saves there passed 5 ms about 30 times in
  500,000 actions, nearly all of them memory clean-up. The limit is judged on the server with players.
- **Not tested:** moved trees (they are not saved ground), pulling the power, and a full disk.
- **An old world is too big to join.** Everyone joining is still sent all dug ground. That was about 50 KB
  each after 2,000 digs. For the 5 million action world it would probably be hundreds of megabytes (not measured). Sending only what is near is
  needed before a long-lived server, and stage 5 depends on it.

To repeat: `-server -worldSave FOLDER`, bots with `-loadLedger FILE`, and `-oldWorld 5000000 -worldSave FOLDER`.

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

**The cases that count pass, 27 December 2026.** 100 connections from a separate bot program, 60 s each,
server build, one PC. Joining late and
reconnecting are below. Not yet run: cheating in numbers, and bots on a second computer. See what is left below the table.

| Run | Server update avg / 99 in 100 / worst | Clicks: typical / 95 in 100 | Received per player | Differences |
| --- | --- | --- | --- | --- |
| Mines and group, worst of seeds 1 to 3 | 5.1 / 9.3 / 12.6 ms | 34 / 50 ms | 4 KB/s, busiest 9.5 | 0 |
| 94 shovelling within 20 m (stress) | 5.6 / 8.8 / 10.0 ms | 17 / 34 ms | 31 KB/s, busiest 32.4 | 0 |
| Mines and group, 50 ms each way, 3% lost | 4.1 / 7.3 / 8.5 ms | 150 / 250 ms | 4 KB/s, busiest 8.5 | 0 |

- Data is what the game sends, before network headers. Those add roughly 1 to 2 KB/s for each player.
- The poor connection misses the 200 ms limit at 95 in 100, though that limit was set for a clean 100 ms
  round trip. The bots count the server's answer; on screen, most shovels no longer wait for it.
- Players within 60 m are sent 30 times a second, to 250 m ten times, and beyond that not at all.
- Dug ground still goes to everyone. At 3 KB/s or less for the whole server it is not yet worth narrowing
  for traffic, but hiding tunnels from cheaters needs it.
- **Found and fixed:** shovels at opposite ends of the map in the same update made every player redraw all
  the ground between them, stalling their game for up to seconds. Two players side by side never showed it.

**Joining late, 27 December 2026.** Up to 80 players dig, then 20 more join in the same moment beside a mine.
Later those 20 leave in mid-stride and join again, all at once, several times over.

| Run | Joins | Ready within | Sent to each | Differences | Slowest server update |
| --- | --- | --- | --- | --- | --- |
| 100 players, good connection | 80 of 80 | 0.7 s | 43 KB | 0 | 26.0 ms |
| 100 players, 50 ms each way, 3% lost | 80 of 80 | 0.8 s | 39 KB | 0 | 24.8 ms |
| 60 players, 50 ms each way, 3% lost | 120 of 120 | 1.1 s | 27 KB | 0 | 16.2 ms |

- A real, drawn copy of the game joined a busy world late, matched at every check and dug at once.
- A game killed without warning could join again straight away. Its old figure stood there until the server
  gave up on it, about 10 s. Whoever rejoins is a new player with an empty pack.
- **Twenty joining at once costs an update of up to about 26 ms**, over the 16 ms limit. Telling them
  everything in one update is why; spreading them over a few updates would fix it if it ever shows.
- **Found and fixed, all from someone leaving just as someone else connects:** the server kept a ghost of the
  one who left; people turned away took up places, so a full server could stay full; and the server could
  ignore all of the newcomer's movement for as long as the last session had lasted. The last is in Unity
  Transport 6.7.0, which clears a reused slot and then gives it the old player's last packet. The server now
  hangs up on anyone who connects in such a moment and their game calls again half a second later. With
  that switched off, 20 players froze in each of two runs; with it on, none in 280 joins.

### Playing with friends

A built game opens on a start screen: host, join, or play alone. The host's game starts a server beside it
that closes when they leave. A public server will not start without a password; the password itself is never
sent, five wrong ones from an address in a minute shut it out for the rest of that minute, and at most 16
people who are not playing may be connected. Nothing else is encrypted. See `StartScreen.cs`, `JoinCheck.cs`.

Run it: server with `-server -netTest -players 100`, bots with `-connect 127.0.0.1 -netSwarm`. `-netTest`
lets bots choose where they stand, so never use it on a real server. See `NetSwarm.cs`.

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
limit we are measuring. It ships with Unity 6000.7 and is now in the project. Choosing it here does not commit the game to it.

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
