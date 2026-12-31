# Terrain spec: shovels, pickaxes and what they share

**Status:** draft for review, 26 December 2026.
**Built:** section 2 (the shovel) and most of section 5 (what is in the ground; see 5.5) as
prototypes. Everything else is design, except where a section says it already exists.

Numbers marked *(tune)* are starting points. Everything else is a rule.

This replaces D1 in `decisions.md`, which kept editing grid points as the player-facing tool.
Playtesters preferred the Digger demo's surface shaping, and did not like its mining.

## 1. Principles

1. **Two systems, one set of rules.** Shovels shape the open surface. Pickaxes dig underground.
   They store ground differently, but share materials, inventory, checks, saving and networking.
2. **One interaction moves one shovel.** Never a hidden number of shovels, never a free one.
3. **Amounts are whole numbers.** Players are charged by counting units, not by measuring a mesh.
4. **The server decides.** Clients ask for an action and draw the result.
5. **Players never see grid points.** They work on patches of ground and blocks of rock.
6. **Our own game.** Rules, numbers, formats, names and art are chosen here for our own reasons.
   Do not copy values, data, text or assets from another game, or from inspecting its files.
   No third-party digging package.

## 2. Shovels: the surface

### 2.1 Plots

The surface is a grid of **plots**, each 1 x 1 m, each holding one height.

- A plot is centred on a point of the existing height grid, so existing worlds load unchanged.
- Heights are stored as whole units of 5 cm. A shovel is **two units: 0.1 m over one plot, or
  0.1 m3** *(tune)*. Treat that as a game shovel, not a real one.
- The drawn ground is a smooth blend of each plot with the eight around it (a quadratic
  B-spline). It is only a picture of the heights and is never stored.

The blend was chosen for three properties:

| Property | Why it matters |
| --- | --- |
| One shovel changes the ground's volume by exactly one shovel | The material count is always true |
| Plots at one height draw perfectly flat, except the outer ring | A level pad really is level |
| No creases or points | It reads as soil, not as a grid |

One shovel on flat ground makes a mound about 5.6 cm high and 3 m wide at its base. It looks
lower than 0.1 m because the same soil is spread wider.

**Building margin.** The outer ring of a pad blends into its surroundings. A building needs level
plots under its footprint plus one plot all round.

### 2.2 Actions

| Action | Input | Result |
| --- | --- | --- |
| Dig | Left click | The plot aimed at drops one shovel; the player gains one |
| Drop | Right click | The plot aimed at rises one shovel; the player spends one |
| Level | Left click, level tool | One shovel moves in the plot furthest from the target height |

**Levelling:**

1. Choose a square area and a target height. The height is taken from the plot aimed at.
2. Locking fixes both the area and the height, so the player can walk around the site.
3. Each click works one plot: the furthest from the target **within reach**. On a tie, dig before
   filling, then take the nearest to the crosshair.
4. If a plot cannot be moved, the next furthest is tried. If none can, the reason is shown.
5. If a plot is less than one shovel away, the click moves just the remainder, counted exactly.
   Generated ground sits on whole shovels, so this should be rare.
6. The number of clicks is always the smallest possible: total cut plus total fill.

The overlay outlines each plot and colours it: green at the target, warm above, cold below. The
readout gives plots finished and the shovels left to dig and to fill.

**Later:** save a locked area as a shared **work site**, so others can help or finish it
another day. It needs an owner, a permission list, an area and a height.

### 2.3 What refuses a shovel

| Check | Rule |
| --- | --- |
| Slope | At most 3 m between neighbouring plots *(tune)*. Ground already steeper can be improved, not worsened |
| Tunnel roof | At least 0.4 m of ground must remain over a tunnel *(tune)* |
| Mine opening | Plots touching an opening are protected: the rim only, not the area around it |
| World limits | No work in the outer two rings of plots, below the world floor or above its ceiling |
| Buildings, claims | Not built. See 4.2 |

A refusal changes nothing and always says why.

### 2.4 Not built yet

- Digging and dropping count soil but do not require carrying it.
- Every shovel is generic soil. Section 5 makes it the real material.

## 3. Pickaxes: mines

The span system in this project stays: columns of material with gaps where ground was removed.
What changes is what a swing does, what the rock holds, and how it looks.

**First, find out why playtesters disliked mining.** Look, pace, precision and lack of purpose each
lead to different work. Items 3.1 to 3.3 are the plan until we know.

### 3.1 Swings

- One swing removes a set number of units from the block aimed at. Harder material gives fewer.
- The rock face retreats as units leave, so progress is visible with every swing.
- Tool and skill change units per swing. They never change what the block contained.
- A player can stop and return. Partly worked blocks keep their remaining units.

**Decided, not started:** one swing must not clear a full cubic metre. Mining should take work, through
several swings a block or a smaller chunk each swing. It waits until there is a player model with a
swing animation. Without one, a swing that leaves the block standing looks like a missed click.

### 3.2 Tunnel shape

- Tunnels follow where the player digs, not fixed tiles.
- A minimum passage height of 2 m *(tune)* is guided, not enforced.
- Walls and roof get irregular rock surfaces instead of steps. Collision follows the same
  shape within 5 cm, so nobody snags on something they cannot see.

### 3.3 Supports and collapse

Each open stretch has a **stability** value from roof thickness, width, rock type and nearby props.

| State | What players notice |
| --- | --- |
| Stable | Nothing |
| Strained | Dust, creaking, visible cracks |
| Failing | Falling stones. A clear warning, at least 60 seconds *(tune)* |
| Collapsed | The gap fills with rubble and the surface above sinks |

- Props restore stability and wear out over time.
- Collapse **moves** material. Rubble uses more space than solid rock, so the sinkhole is smaller
  than the tunnel. The material count still balances.
- Stability is recalculated only around a change, and on a slow timer. Never for the whole world.

## 4. Where the two meet

### 4.1 Ownership

The surface owns ground heights everywhere. The underground owns only what has been dug. A mine
entrance is a hole in the surface, drawn by the underground system. Both read the same surface
function, so the edge between them lines up exactly. *(Exists.)*

### 4.2 Rules

| Situation | Rule |
| --- | --- |
| Opening a mine | Only a pickaxe breaks the surface |
| Shovelling near an entrance | Plots touching the opening are protected |
| Shovelling above a tunnel | Allowed until the roof would be too thin |
| Raising ground above a tunnel | Allowed; adds load |
| Building above a tunnel | Allowed if stability stays above *strained* with the building's load |
| Mining under a building | Refused if it would leave the building unsupported |
| Collapse under open ground | Surface plots drop and the opening may close |
| Collapse under a building | The building takes damage. It never floats |
| Closing a mine | Fill it with rubble or soil; once solid, the surface is ordinary ground again |

**Claims extend straight down** to the world floor. Without that, tunnelling under a neighbour's
wall is a griefing tool.

### 4.3 Known gap

Plots two away from an opening blend slightly across its edge, so there the drawn ground can
differ from the count by a small amount. The count is what players are charged by, and digging
then refilling a plot always returns to the same state, so nothing can be duplicated.

## 5. Materials: what is in the ground

### 5.1 Blocks

Underground is divided into **blocks** of 1 x 1 x 0.5 m *(tune)*. Each holds **20 units**, split
between materials. A block with 5 iron, 5 dirt and 10 soil is 25%, 25% and 50%.

- The parts of a full block always add up to 20. Units left over by rounding go to whichever part
  was cut shortest. A block that is only partly ground holds fewer.
- At most four materials in one block.
- A swing draws units from what is left, in an order fixed by the world seed and block position.
  The block always gives up exactly what it held, and the order cannot be re-rolled.

**Shovels and blocks.** One block of 0.5 m3 is 20 units, so one 0.1 m3 shovel is **4 units**.
Both tools fill the same inventory in the same units.

### 5.2 Veins

- A vein is a path through the rock with a rich core that fades outward: about 60% in the core,
  25% beside it and 5% at the edge *(tune)*.
- Veins branch, pinch and end. Following rising percentages leads to the core.
- Which minerals appear depends on height and rock type, as the ore field does now.

### 5.3 The heatmap

The server can work out the full contents of any block. Players learn it in three ways:

| Source | What it shows |
| --- | --- |
| Exposed rock | Ore flecks in proportion to the percentage. Always free |
| Prospecting | A rough local heatmap in bands (none, trace, some, rich). Range and accuracy grow with skill and tool |
| Sampling | Exact percentages for one exposed block |

- Prospecting errors are fixed per player and place, so repeating it does not average them away.
- Results can be kept on a personal map, and shared or sold.
- The full heatmap, and the seed behind it, **never leave the server**.

### 5.4 Storage

**Every vein is laid once, when the world is created, and saved as its ore map.** Its ore, path and
richness never change afterwards, whoever plays, however often the server restarts, and whatever
happens to the ground above. A server refuses to start on a damaged ore map rather than lay new veins.

**Playing alone does the same (built).** A new saved world picks its own random seed, lays its ore once and
writes the ore map into its folder. Opening it again reads that file. Only a world that is not saved can
use a fixed seed, for tests.

Untouched blocks are worked out from that ore map, never stored. A block is saved once its contents
change. Dropped soil keeps its material, so filling a hole with sand leaves sand.

### 5.5 What is built

| Part | State |
| --- | --- |
| Blocks, veins, exact yields, only changed blocks kept | Built (`GroundBlocks`, `OreField`) |
| Shovels taking and giving real materials, with undo | Built. Drops topsoil first, then subsoil, then rock, never ore |
| Ore flecks on dug walls | Built, in three looks per ore, at 2.5%, 15% and 40% of a block |
| Debug heatmap and exact readout | Built, on **B**. It reads server data, so it must not ship |
| Prospecting, sampling, personal maps | Not built |
| Harder rock giving fewer units a swing | Not built. One swing clears its whole bite, plus any scrap under 25 cm it would leave hanging |
| Limits on carrying | Not built. Dropping soil you lack counts as topsoil owed |

- A shovel's bowl touches up to sixteen cells and takes under a unit from most of them. The four
  units therefore come one at a time from whichever blocks hold the most for the ground they have
  left, so the total is exact and no block drifts far from its share.
- Core grades *(tune)*: coal 75%, iron 60%, copper 55%, silver 45% of the rock. Veins run no deeper
  than 14 m below the top of the rock.
- Ore looks change at block edges, so a fleck can be cut off there. Left for step 6.

## 6. One action, start to finish

Every shovel and swing takes the same path on the server. `DigServer` does this now, except for tool,
stamina, claims, inventory space, tool wear, and step 4:

1. **Request:** player, tool, position, action, and a request number.
2. **Check:** reach, line of sight, tool, stamina, pace, claims, then ground rules, then
   inventory space or stock.
3. **Apply:** ground, inventory and tool wear change together, or none do.
4. **Record:** the change is written to the region's log under its next version number.
5. **Reply:** the player gets the result or the reason. Nearby players get the change.

A repeated request number returns the first result and does nothing else.

## 7. Networking

- The world is split into **regions** of 32 x 32 m *(tune)*. A region's surface and
  underground share **one version number**, so they cannot arrive out of step.
- A shovel change is region, version, plot and new height: about 12 bytes. Sending the resulting
  height, not the action, means a client never has to repeat the server's calculation.
- A client that sees a gap in versions asks for the missing changes, or for the whole region if it
  is too far behind.
- An action on a border belongs to one region and lists the others it touched.
- The digging player sees a swing animation at once. The ground changes when the server replies.
  Predicting the ground locally is a later improvement, only if the delay is felt.
- Clients are told only about underground they could see. A hidden tunnel is not sent, because a
  modified client would show it.

## 8. Saving

| Stored | How |
| --- | --- |
| World | Ore map (built, about 2.6 MB for 4 km); base map name and fingerprint |
| Snapshot (`ground.N.snap`) | Changed plot heights, dug columns, worked blocks, and each player's pack and position |
| Log (`changes.N.log`) | One checksummed record per server update, since the snapshot |

**Built** (`Packages/com.terraform.terrain/Runtime/Simulation/Save`), and shared by the server and playing alone. One world is one
folder, holding one snapshot and one or two logs. Splitting it by region can wait until a world needs it.

- The log is written before the reply is sent. A crash of the game loses nothing a player was told happened.
  A power cut can lose about the last second, because the disk itself is only made to catch up that often.
- A log that stops part way through a record lost only a change nobody had been told about, so that end is
  cut off. Damage anywhere else stops the world from opening, and its files are left as they are.
- Only one copy of the game can have a world open.
- A player is known by their name and a secret their copy of the game keeps. Typing someone else's name
  does not get their pack. Neither does a new name or another computer.
- Snapshots are written in the background, to a new file which is then swapped in.
- Loading is snapshot plus newer log entries.
- Ground and inventory changes from one action are saved together.
- Saved files carry a format version. Changing the ore generator cannot change existing worlds,
  because they keep the veins they were made with.
- A vein's depth is measured from the top of the rock. If a map update raises or lowers ground nobody
  has dug, the veins under it move up or down with it. **Decided:** allow that. Dug ground keeps the rock
  height it was dug with.
- **A new version of the map:** ground nobody worked follows it. Worked ground keeps its shape, and so do the
  plots a mine is drawn from. Places where the two differ are listed in `map changes to check.txt`, and the
  save from before is kept in a folder beside it. A map of another size is refused.

## 9. Targets

The goal is now **100 players**. [server-test-plan.md](server-test-plan.md) sets the limits for that and
replaces this table where they differ.

Per server, 30 updates a second, 4 km world, 30 players *(tune)*:

| Measure | Target |
| --- | --- |
| Surface shovel, typical | under 1 ms |
| Mining swing, typical | under 3 ms |
| Slowest single update | under 33 ms |
| Region sent to a joining player | under 100 KB typical |
| Material created or lost in a soak test | exactly zero |

**Measured so far** (26 December 2026, Unity 6000.7.1f1, one player, development PC): the slowest
shovel click took 11 to 12 ms on the 4 km world and about 4 ms on a 256 m world. Most of the
displayed edit time is Unity Terrain updating. That is over the 1 ms target, so step 5 needs either a
cheaper server-side update or a revised target.

Mining swings on the 4 km world, digging, yields and wall drawing together, took about 1 ms, in four
measured swings. Tracking materials did not measurably slow the slowest shovel click.

## 9a. Flattening one cell (built)

**F** makes the cell under the crosshair perfectly flat, to its edges and corners, in one press.

- **No other cell changes height.** The cells around it bend to meet its edges, in the half of each nearest it.
- **Its height** is the locked level if **R** has locked one, else that of a flat cell beside it, so a pad grows level
  one press at a time, else its own.
- **It stays flat** whatever is done beside it, until it is dug or dropped on itself.
- **It costs** what the cell itself moves: nothing at its own height, since what the high side loses fills the low side.
- Two flat cells at different heights meet in a steep step along the edge they share.
- It is refused beside a mine opening, where it would thin a tunnel's roof, where the cell would stand too far above or
  below its neighbours, and where ground would rise over 1.4 m, which could bury someone.

A flat cell is a mark kept in the top bit of its stored height, so it is saved, sent and undone with it. Heights
therefore stop at 1638 m.

## 9b. Packages (built)

The ground is two Unity packages that games install. This project is the workshop where they are made.

| Where | Holds | Knows about |
| --- | --- | --- |
| `Packages/com.terraform.terrain` | Shovels, mining, ore, saving, drawing, a simple player, map baking | Nothing else here |
| `Packages/com.terraform.terrain.multiplayer` | The server, joining, keeping everyone's ground the same | Terrain |
| `Assets/Scripts` | Start screen, menus, readout, bots and stress tests | Both |

A game connects through three things on `DiggableTerrain`: `PackFor` (its inventory), `MayWork` (permission) and
`GroundChanged` (what moved). Its own materials and tools, and time, are for later. Each package's README is its guide.

## 10. Build order

| Step | Contents | Done when |
| --- | --- | --- |
| 1 | The shovel | Testers like it as much as the Digger demo |
| 2 | Material blocks, veins, debug heatmap (built, not yet playtested) | A tester can follow a vein to its core |
| 3 | Inventory and the single action path | A random soak test conserves every unit |
| 4 | Saving, including the ore map in singleplayer worlds (5.4) (built) | Killing the server mid-dig loses nothing confirmed |
| 5 | Networking | Two clients stay identical through a long dig, including a late join |
| 6 | Mine look, supports, collapse | Depends on the answer to why mining was disliked |
| 7 | Buildings, claims, work sites | The rules in 4.2 hold |

Steps 3 to 5 come before mine polish because they are the hardest to add later.

## 11. Open questions

1. What did playtesters dislike about mining?
2. Is 0.1 m the right shovel, or is it too slow for large sites?
3. Should better tools move more per click, or work faster? This spec assumes faster, so one
   click always means one shovel.
4. Should digging require space to carry soil from the start?
5. Does a building pad need a crisp edge, or is a soft one fine with a one-plot margin?
