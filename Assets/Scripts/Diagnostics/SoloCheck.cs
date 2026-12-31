using System.Globalization;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Play
{
    /// <summary>
    /// Plays alone by script: says what the world is, digs, and says it again, so two runs can be compared.
    /// It uses only the terrain package, so it also runs in a project that has nothing else.
    ///
    ///   -soloCheck       turn it on
    ///   -soloDig N       this many clicks, half with a shovel and half with a pickaxe
    ///   -soloPause S      seconds before starting, to join a server first
    ///   -soloStay        wait to be closed or killed at the end
    /// </summary>
    public sealed class SoloCheck : MonoBehaviour
    {
        DiggableTerrain _terrain;
        int _left, _news, _wrong, _shovelled, _mined, _refused;
        float _next;
        Vector3 _start;
        bool _begun, _moved, _said;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Attach()
        {
            if (!CommandLine.Has("-soloCheck")) return;
            DiggableTerrain.Ready -= Begin;
            DiggableTerrain.Ready += Begin;
        }

        static void Begin(DiggableTerrain terrain)
        {
            var s = terrain.gameObject.AddComponent<SoloCheck>();
            s._terrain = terrain;
            s._left = CommandLine.Number("-soloDig", 0);
            terrain.GroundChanged += s.Heard;
            terrain.HoldPlayer = true;
        }

        Transform Body { get { return _terrain.OwnPlayer != null ? _terrain.OwnPlayer : _terrain.Rig.Player.transform; } }

        void Start() { _next = Time.unscaledTime + CommandLine.Metres("-soloPause", 0.5f); }

        /// <summary>By the time it is told, the ground must be where the rules say, for anything resting on it.</summary>
        void Heard(GroundWork work)
        {
            _news++;
            if (work.Action == DigAction.Mine) return;
            Vector3 at = work.Area.center;
            float want = _terrain.World.GroundMetresAt(at.x, at.z);
            RaycastHit hit;
            if (_terrain.World.InteractionCellAt(at, out int cx, out int cz) && _terrain.World.CellDugOpen(cx, cz)) return;
            if (!Physics.Raycast(new Vector3(at.x, want + 3f, at.z), Vector3.down, out hit, 6f, Physics.DefaultRaycastLayers) || Mathf.Abs(hit.point.y - want) > 0.06f) _wrong++;
        }

        void Update()
        {
            if (Time.unscaledTime < _next) return;
            if (!_begun)
            {
                _begun = true;
                _start = Body.position;     // a game may have placed its player since
                Say("BEFORE");
                return;
            }
            if (_left > 0)
            {
                int i = _left--;
                TerrainWorld w = _terrain.World;
                string before = _terrain.Tool.Pack.ToString();
                int edits = _terrain.Tool.Edits;
                if (i % 2 == 0)
                {
                    float x = _start.x + 4f + i / 2 % 7, z = _start.z - 3f + i / 14 % 7;
                    var eye = new Vector3(x, w.GroundMetresAt(x, z) + 1.6f, z);
                    _terrain.Tool.SetJob(TerraformTool.Job.Terraform);
                    _terrain.Tool.ScriptedTerraform(eye, Vector3.down, i % 6 == 0 ? +1 : -1);
                    if (_terrain.Tool.Edits != edits) _shovelled++; else _refused++;
                }
                else
                {
                    float x = _start.x - 5.5f - i / 2 % 3, z = _start.z + 0.5f;
                    var eye = new Vector3(x, w.GroundMetresAt(x, z) + 1.6f, z);
                    RaycastHit hit;
                    if (Physics.Raycast(eye, Vector3.down, out hit, 40f)) eye = hit.point + Vector3.up * 1.5f;
                    _terrain.Tool.SetJob(TerraformTool.Job.Mine);
                    _terrain.Tool.ScriptedMine(eye, Vector3.down);
                    if (_terrain.Tool.Edits != edits) _mined++; else _refused++;
                }
                return;
            }
            if (CommandLine.Number("-soloDig", 0) > 0 && !_moved)
            {
                _moved = true;
                float x = _start.x + 1.5f, z = _start.z - 9f;
                Vector3 to = new Vector3(x, _terrain.World.GroundMetresAt(x, z) + 0.05f, z);
                _terrain.PlacePlayer(to, 123f);
                _next = Time.unscaledTime + 6f;     // long enough for a place to be saved by itself
                return;
            }
            if (_said) return;
            _said = true;
            Say("AFTER");
            Debug.LogFormat("[SOLO] shovelled {0}, mined {1}, refused {2}; told of {3} changes, {4} of them too early", _shovelled, _mined, _refused, _news, _wrong);
            if (!CommandLine.Has("-soloStay")) Application.Quit(0);
        }

        static ulong Mix(ulong h, ulong v) { return (h ^ v) * 1099511628211UL; }

        void Say(string when)
        {
            TerrainWorld w = _terrain.World;
            HybridWorld h = w.Hybrid;
            ulong ground = 14695981039346656037UL, ore = ground;
            for (int z = 0; z <= w.Grid.CellsZ; z++) for (int x = 0; x <= w.Grid.CellsX; x++) ground = Mix(ground, w.Grid.GetStored(x, z));
            for (int z = 0; z < h.Spans.ColumnsZ; z++)
                for (int x = 0; x < h.Spans.ColumnsX; x++)
                    if (h.IsMaterialised(x, z))
                        foreach (MaterialSpan s in h.Spans.Column(x, z)) ground = Mix(Mix(Mix(ground, (ulong)s.BottomMm), (ulong)s.TopMm), s.Material);
            foreach (OreField.Found d in w.Deposits) ore = Mix(Mix(Mix(ore, (ulong)(d.X * 100f)), (ulong)(d.Z * 100f)), d.Material);

            // What is in the blocks round where newcomers start, dug or not. Never round the player, who moves.
            ulong blocks = 14695981039346656037UL;
            Vector3 middle = _terrain.JoinAt;
            int cx0 = Mathf.FloorToInt(middle.x - w.Grid.Origin.x) - 64, cz0 = Mathf.FloorToInt(middle.z - w.Grid.Origin.z) - 64;
            for (int cz = cz0; cz < cz0 + 128; cz++)
                for (int cx = cx0; cx < cx0 + 128; cx++)
                    if (cx >= 0 && cz >= 0 && cx < w.Grid.CellsX && cz < w.Grid.CellsZ)
                    {
                        int top = GroundBlocks.LevelOf(SpanGrid.ToMm(w.GroundMetresAt(w.Grid.Origin.x + cx + 0.5f, w.Grid.Origin.z + cz + 0.5f)));
                        for (int level = top - 60; level < top + 4; level++) blocks = Mix(blocks, h.Blocks.At(cx, cz, level).Bits);
                    }

            var pack = new System.Text.StringBuilder();
            for (int m = 0; m < SpanMaterials.Solids; m++) pack.Append(m == 0 ? "" : ",").Append(_terrain.Tool.Pack[m]);
            Vector3 p = Body.position;
            Debug.LogFormat("[SOLO] {0} ground {1:x16} blocks {2:x16} pack {3} at {4} ore {5:x16} ({6} veins)", when, ground, blocks, pack,
                            string.Format(CultureInfo.InvariantCulture, "{0:0.0},{1:0.0},{2:0.0}", p.x, p.y, p.z), ore, w.Deposits.Count);
        }
    }
}
