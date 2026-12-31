# Terraform Terrain

Ground you can shovel and mine, with ore veins and saved worlds. It works alone; multiplayer is a separate
package, `com.terraform.terrain.multiplayer`.

It needs Unity 6000.7 or later and the Universal Render Pipeline. Either of Unity's input systems will do.

## Start a new game

1. **Make a Unity project** from a URP template.
2. **Add this package.** In Package Manager choose **+ > Install package from git URL**:

   ```
   https://github.com/YOU/YOUR-REPO.git?path=/Packages/com.terraform.terrain#0.1.0
   ```

   The part after `#` is the version tag, so the game keeps that version until you change it.
3. **Bake the map.** Open a scene holding a Unity Terrain (Gaia, Unity's own tools, or a heightmap made from a
   Blender model). Choose **Terraform > Add Player Spawn** and put it where players start. If the map is not
   1024 m across, add a **Diggable Terrain** component to an empty object in that scene and set World Metres,
   which must be a power of two such as 512, 2048 or 4096. Then choose **Terraform > Bake World From Open
   Scene**. The result goes in `Assets/Resources/Worlds`, under the scene's name.
4. **Make the game's scene.** On an empty object add **Diggable Terrain** and type the baked name in **Baked
   World**. Press Play: there is a simple player. the mouse digs
   and drops, **F** flattens the cell under the crosshair, **2** levels an area (**R** locks it) and **1** goes back to the shovel, **M** switches to the pickaxe and back.
5. **Connect your game**, as below.

## Connect your game

Put this on any other object in the scene. `Awake` is early enough: Diggable Terrain builds after everything else.

```csharp
using UnityEngine;
using Terraform.Core;
using Terraform.Play;
using Terraform.Save;
using Terraform.Simulation;

public class MyGame : MonoBehaviour
{
    public DiggableTerrain Ground;
    public Transform Player;           // leave empty for the simple player
    public MyInventory Bags;           // implements IMaterialStore

    void Awake()
    {
        Ground.WorldFolder = Worlds.Folder("My first world");   // leave out, and nothing is saved
        Ground.OwnPlayer = Player;
        Ground.PackFor = player => Bags;
        Ground.MayWork = work => Claims.Covers(work.Area) ? "This land is claimed" : null;
        Ground.GroundChanged += work => Buildings.CheckSupport(work.Area);
    }

    void Start()
    {
        if (Player != null && !Ground.PlayerRestored) Ground.PlacePlayer(Ground.JoinAt, Ground.JoinYaw);
    }
}
```

| Connection | What it is for | Good to know |
|---|---|---|
| **Inventory**: `PackFor` | Where dug material goes and dropped material comes from | `Add` and `Remove` cannot refuse. For full bags, say no in `MayWork`. Its contents are saved with the world. |
| **Permission**: `MayWork` | Claims, protected buildings, worn-out tools | Return null to allow, or the reason to show. Asked before anything moves, often several times for one levelling click, so keep it quick. |
| **Something changed**: `GroundChanged` | Buildings, trees and crops reacting | Comes once the new ground is drawn and can be stood on. |

If the inventory changes without digging, such as through crafting, call `Ground.NotePlayer()` so it is saved.

### Your own player

- Put its collider on the **Ignore Raycast** layer, or the tool aims at the player.
- It needs a camera, on itself or tagged MainCamera: the tool digs where that camera looks.
- Choose the tool with `Ground.Tool.SetJob(...)` and dig with `Ground.Tool.Click(-1)`. For the shovel, `+1` drops
  material instead.
- Move it with `Ground.PlacePlayer`, not `transform.position`, which a CharacterController undoes.

The coloured grid round the aim is `Ground.ShowMarkers`; the ore view for testing is `Ground.ShowHeatmap`.

### Digging without a player

For an animal or a landslide, call `Ground.World.Shovel(...)` or `Ground.World.Mine(...)`, then pass the
result to `Ground.Tool.Show(...)` so it is redrawn.

### A menu first

Untick **Build On Awake**, set `WorldFolder` once the player has chosen, and call `Ground.Build()`. To play a
different world, load the scene again. Set `DiggableTerrain.CannotOpenWorld` to show the reason when a world is
damaged or already open; without it the reason only goes to the log, and there is no ground.

## Ore and saving

- A saved world lays its ore **once**, from a random seed of its own, and reads it from its file ever after.
- Every change is saved in the frame it is made. Where the player stands is saved at least every five seconds.
- A damaged world is never repaired by guessing. It is refused, and its files are left alone.
- Bake the map before players start saving. A world belongs to the map it was made on.
- **Terraform > Saved Worlds** shows the folder.

## Not here yet

- Your own ores, soils and dig sizes; they are fixed for now.
- Time: erosion and mines collapsing.
- The menu, readout and times of day of the workshop project. `Assets/Scripts/Demo` there is an example to copy from.

## Releasing a version

1. In the workshop project, run every test in **Window > General > Test Runner**. `OldSaveTests` opens a world saved by
   version 0.1, and must keep passing: players will have worlds like it.
2. If the save format changed, keep a save from the new version as well, beside the old one.
3. Change `version` in both `package.json` files, and the version the multiplayer package asks for.
4. Merge to `main`, then tag it with the same number and push the tag.
