# Terraform Terrain Multiplayer

A dedicated server for Terraform Terrain, and joining one. Everyone digs the same ground, and the server decides
every dig. Players never receive the ore map.

## Add it

Unity does not fetch a git package's own git dependencies, so add both, at the same version:

```
https://github.com/YOU/YOUR-REPO.git?path=/Packages/com.terraform.terrain#0.1.0
https://github.com/YOU/YOUR-REPO.git?path=/Packages/com.terraform.terrain.multiplayer#0.1.0
```

Nothing goes in the scene. The package attaches itself to Diggable Terrain when the game is started as a server or
joins one:

| Started with | What happens |
|---|---|
| `-batchmode -nographics -server -worldSave FOLDER` | A server for this computer only, keeping its world in FOLDER |
| the same with `-public` | Others can join. It needs a password, in the environment variable `TERRAFORM_PASSWORD` |
| `-connect ADDRESS -name NAME` | Joins |

From a menu, use `NetMode.Join` or `NetMode.Host`, then load the scene. The workshop's `StartScreen` does both.

## The connections on a server

They are the same three, and they run **on the server**:

- `PackFor(number)` is asked once for each player who joins, so give each a store of their own.
- `work.Player` in `MayWork` and `GroundChanged` is that player's number.
- On a player's own machine `GroundChanged` gives only the area, and may report the same ground twice. Use it for looks,
  and decide what falls down on the server.
- Shovels show on the player's screen before the server answers, so `MayWork` is asked there too, with player number 0.
  Return null if that copy cannot tell. A shovel the server then refuses is put back.

## What it does not do

- It carries the ground, simple walking, and what each player holds. Your buildings, animals and items need networking
  of their own, so choose multiplayer at the start of a game.
- It uses the simple player, because the server has to be able to walk it. A game's own player body is not supported on
  a server yet.
- Players are sent all the dug ground when they join, however far away it is.
