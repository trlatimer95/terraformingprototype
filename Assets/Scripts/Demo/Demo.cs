using UnityEngine;
using Terraform.Core;
using Terraform.Net;
using Terraform.Save;
using Terraform.Span;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// What this project puts around the terrain package: a start screen, a readout, a menu, times of day and
    /// the comparison keys. A game writes its own instead of this, and it is a worked example of how.
    /// </summary>
    public sealed class Demo : MonoBehaviour
    {
        public static bool ShowPanel, ShowHeights;

        /// <summary>The folder the start screen chose to keep the world in, or null to go by the command line.</summary>
        public static string SaveFolder;

        /// <summary>The connection to a server, or null when playing alone.</summary>
        public static NetClient Online { get; private set; }

        DiggableTerrain _terrain;
        SkyController _sky;
        PauseMenu _menu;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Attach()
        {
            DiggableTerrain.Preparing -= Prepare;
            DiggableTerrain.Preparing += Prepare;
            DiggableTerrain.Ready -= Begin;
            DiggableTerrain.Ready += Begin;
            DiggableTerrain.CannotOpenWorld = CannotOpen;
        }

        static void Prepare(DiggableTerrain terrain)
        {
            ShowPanel = ShowHeights = true;
            Online = null;
            if (StartScreen.Needed)
            {
                terrain.gameObject.AddComponent<StartScreen>();
                terrain.BuildOnAwake = false;
                return;
            }

            terrain.WorldFolder = SaveFolder ?? CommandLine.Text("-worldSave", null);
            // Play in the editor keeps a world of its own, as a built game does. Terraform > Saved Worlds starts another.
            if (terrain.WorldFolder == null && Application.isEditor && !Application.isBatchMode && !NetMode.On) terrain.WorldFolder = Worlds.Folder("Editor");
            WorldSave.SmallestMerge = CommandLine.Number("-saveMergeKb", (int)(WorldSave.SmallestMerge >> 10)) * 1024L;     // small, to test merging
            terrain.PlayerName = NetMode.PlayerName;
            terrain.TreeDistance = Look.TreeDistance;

            uint seed;
            if (uint.TryParse(CommandLine.Text("-oreSeed", null), out seed)) terrain.NewWorldOreSeed = seed;
            terrain.WorldMetres = CommandLine.Metres("-worldMetres", terrain.WorldMetres);
            string world = NetMode.World ?? CommandLine.Text("-world", terrain.BakedWorld);
            terrain.BakedWorld = world == "live" ? "" : world;
            terrain.NoSea = CommandLine.Text("-seaLevel", null) == "none";
            terrain.SeaLevelOverride = CommandLine.Metres("-seaLevel", terrain.SeaLevelOverride);
            terrain.SurfaceDetail = Mathf.Max(-1, CommandLine.Number("-surfaceDetail", terrain.SurfaceDetail));
            terrain.TerrainTilesPerSide = CommandLine.Number("-terrainTiles", terrain.TerrainTilesPerSide);
        }

        static void Begin(DiggableTerrain terrain)
        {
            var demo = terrain.gameObject.AddComponent<Demo>();
            demo._terrain = terrain;
            demo._sky = terrain.gameObject.AddComponent<SkyController>();
            demo._sky.Initialise(terrain.Sun, terrain.Cam);
            terrain.gameObject.AddComponent<NativeHybridHud>().Scene = terrain;
            demo._menu = terrain.gameObject.AddComponent<PauseMenu>();
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }

        static bool CannotOpen(DiggableTerrain terrain, string why)
        {
            if (StartScreen.Used) StartScreen.Back(why);
            else Application.Quit(NetMode.CannotOpen);
            return true;
        }

        void Update()
        {
            // The multiplayer package may be told that the world is ready after we are.
            if (Online == null && NetMode.Client) Online = NetClient.Of(_terrain);

            if (InputCompat.EscapePressed) _menu.Toggle();
            _terrain.Paused = _menu.IsOpen;
            if (_menu.IsOpen) return;

            if (InputCompat.ToggleGridPressed) ShowHeights = !ShowHeights;
            if (InputCompat.MarkersPressed) _terrain.ShowMarkers = !_terrain.ShowMarkers;
            if (InputCompat.PanelPressed) ShowPanel = !ShowPanel;
            if (InputCompat.SkyPressed) _sky.Next();

            if (InputCompat.SpanResolutionPressed)
            {
                string no = _terrain.NextColumnSize();
                if (no != null) _terrain.Tool.SetNote(no);
            }

            if (InputCompat.SmoothPressed)
            {
                SpanMeshBuilder.Smooth = !SpanMeshBuilder.Smooth;
                _terrain.DugGround.RebuildAll();
            }

            if (InputCompat.HeatmapPressed && Online == null) _terrain.ShowHeatmap = !_terrain.ShowHeatmap;
            if (InputCompat.HolePressed && Online == null) _terrain.Rig.NextView();
            if (InputCompat.DepositPressed)
            {
                if (Online != null) Online.AskNextVein();
                else _terrain.Tool.SetNote(_terrain.Rig.GoToNextDeposit());
            }

            // The LOD test: raising pixel error simplifies the terrain but not the ceded patches, so
            // if the seam is going to open it opens here, and only at a distance.
            TiledTerrainView view = _terrain.TerrainView;
            if (InputCompat.PixelErrorUpPressed) view.PixelError = Mathf.Min(view.PixelError + 5f, 200f);
            if (InputCompat.PixelErrorDownPressed) view.PixelError = Mathf.Max(view.PixelError - 5f, 1f);
        }
    }
}
