using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Lays exported terrain tiles out in a scene of their own, ready to bake.
    ///
    /// A generator's export usually carries the TerrainData assets and not the scene that placed
    /// them. Gaia names each tile Terrain_X_Z, which is enough to put them back: tile X, Z sits at
    /// X and Z tile widths from the first. The scene is only a bake source -- it is never in the build.
    ///
    ///   Unity.exe -batchmode -quit -projectPath . -executeMethod Terraform.EditorTools.SourceScene.FromCommandLine
    ///             -terrainFolder "Assets/Gaia User Data/Sessions/NAME/Terrain Data" -scenePath Assets/Scenes/Sources/NAME.unity
    /// </summary>
    public static class SourceScene
    {
        static readonly Regex TileName = new Regex(@"Terrain_(\d+)_(\d+)");

        public static void FromCommandLine()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            bool ok = Build(Arg(args, "-terrainFolder"), Arg(args, "-scenePath"));
            EditorApplication.Exit(ok ? 0 : 1);
        }

        public static bool Build(string folder, string scenePath)
        {
            var tiles = new List<KeyValuePair<Vector2Int, TerrainData>>();
            foreach (string guid in AssetDatabase.FindAssets("t:TerrainData", new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                Match m = TileName.Match(Path.GetFileNameWithoutExtension(path));
                if (!m.Success) continue;

                var data = AssetDatabase.LoadAssetAtPath<TerrainData>(path);
                tiles.Add(new KeyValuePair<Vector2Int, TerrainData>(new Vector2Int(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value)), data));
            }

            if (tiles.Count == 0)
            {
                Debug.LogErrorFormat("[SourceScene] no Terrain_X_Z tiles under '{0}'", folder);
                return false;
            }

            int minX = tiles.Min(t => t.Key.x);
            int minZ = tiles.Min(t => t.Key.y);
            Vector3 size = tiles[0].Value.size;

            UnityEngine.SceneManagement.Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var terrains = new Dictionary<Vector2Int, Terrain>();

            foreach (var tile in tiles)
            {
                if (tile.Value.size != size)
                    Debug.LogWarningFormat("[SourceScene] tile {0} is {1}, not {2} like the first; it will not line up", tile.Key, tile.Value.size, size);

                GameObject go = Terrain.CreateTerrainGameObject(tile.Value);
                go.name = tile.Value.name;
                go.transform.position = new Vector3((tile.Key.x - minX) * size.x, 0f, (tile.Key.y - minZ) * size.z);
                terrains[tile.Key] = go.GetComponent<Terrain>();
            }

            Directory.CreateDirectory(Path.GetDirectoryName(scenePath));
            EditorSceneManager.SaveScene(scene, scenePath);

            TerrainData first = tiles[0].Value;
            Debug.LogFormat("[SourceScene] {0} tiles of {1} (heightmap {2}, alphamap {3}, {4} layers) laid out as {5} m x {6} m, saved to {7}",
                            tiles.Count, size, first.heightmapResolution, first.alphamapResolution, first.terrainLayers.Length,
                            (tiles.Max(t => t.Key.x) - minX + 1) * size.x, (tiles.Max(t => t.Key.y) - minZ + 1) * size.z, scenePath);

            float lowest = float.MaxValue, highest = float.MinValue;
            foreach (var tile in tiles)
            {
                TerrainData d = tile.Value;
                float[,] h = d.GetHeights(0, 0, d.heightmapResolution, d.heightmapResolution);
                foreach (float v in h)
                {
                    if (v < lowest) lowest = v;
                    if (v > highest) highest = v;
                }
            }
            Debug.LogFormat("[SourceScene] heights {0:0.0} m to {1:0.0} m (terrain height {2} m); layers: {3}",
                            lowest * size.y, highest * size.y, size.y,
                            string.Join(", ", first.terrainLayers.Select(l => l == null ? "null" : l.name + " <- " + (l.diffuseTexture ? l.diffuseTexture.name : "no texture"))));
            return true;
        }

        static string Arg(string[] args, string name)
        {
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
