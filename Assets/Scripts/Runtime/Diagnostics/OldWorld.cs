using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Save;
using Terraform.Simulation;

namespace Terraform.Play
{
    /// <summary>
    /// Makes a world that looks as if people had lived in it for years: -oldWorld 5000000 -worldSave FOLDER.
    /// Several hundred places, each with ground shovelled about and long mines under it. The rules and the
    /// save are the real ones; there are no bodies and nothing is drawn. Stage 3 of the server test.
    /// </summary>
    public sealed class OldWorld : MonoBehaviour
    {
        sealed class Place
        {
            public int X, Z;
            public int Swings;
            public readonly MaterialPack Pack = new MaterialPack();
            public ulong Key;
        }

        const int Places = 400, PerUpdate = 5;

        int _actions, _done, _refused;
        NativeHybridBootstrap _scene;
        System.Random _random;
        readonly List<Place> _places = new List<Place>();
        readonly ServerLoad.Histogram _commit = new ServerLoad.Histogram();
        System.Diagnostics.Stopwatch _watch;
        int _said, _slow;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            int actions = ServerLoad.IntArg(System.Environment.GetCommandLineArgs(), "-oldWorld", 0);
            if (actions > 0) new GameObject("OldWorld").AddComponent<OldWorld>()._actions = actions;
        }

        void Update()
        {
            if (_scene == null) _scene = FindFirstObjectByType<NativeHybridBootstrap>();
            if (_scene == null || _scene.World == null || _scene.Save == null) return;
            if (_watch == null) Begin();

            var one = new System.Diagnostics.Stopwatch();
            for (int n = 0; n < 4000 && _done < _actions; n++)
            {
                for (int i = 0; i < PerUpdate; i++, _done++) Act(_places[_random.Next(_places.Count)]);
                _scene.World.Hybrid.ClearDirty();
                int gc = System.GC.CollectionCount(0);
                one.Restart();
                _scene.Save.Commit();
                double ms = one.Elapsed.TotalMilliseconds;
                _commit.Add(ms);
                if (ms > 5 && _slow++ < 60)
                    Debug.LogFormat("[OLD] slow save at {0:N0}: {1:0.0} ms, gathering {2:0.0}, writing {3:0.0}, {4:N0} KB, disk busy {5}, collections {6}", _done, ms,
                                    _scene.Save.LastGatherMs, _scene.Save.LastWriteMs, _scene.Save.LastBytes >> 10, _scene.Save.LastSyncing, System.GC.CollectionCount(0) - gc);
            }
            if (_done / 500000 > _said || _done >= _actions)
            {
                _said = _done / 500000;
                HybridWorld h = _scene.World.Hybrid;
                Debug.LogFormat("[OLD] {0:N0} actions in {1:0} s, {2:N0} refused | {3:N0} plots, {4:N0} columns, {5:N0} blocks | saving avg {6:0.000} p99 {7:0.00} max {8:0.0} ms, {9} over 5 ms, {10:N0} MB written, {11} merges | {12:0} MB",
                                _done, _watch.Elapsed.TotalSeconds, _refused, _scene.Grid.ChangedVertices, h.MaterialisedColumns, h.Blocks.ChangedBlocks,
                                _commit.Average, _commit.Percentile(0.99f), _commit.Max, _commit.Over(5), _scene.Save.BytesWritten >> 20, _scene.Save.Merges, ServerLoad.WorkingSetMb());
                _commit.Clear();
                if (_scene.Save.Trouble != null) Debug.LogError("[OLD] " + _scene.Save.Trouble);
            }
            if (_done >= _actions) { enabled = false; Application.Quit(0); }
        }

        void Begin()
        {
            _watch = System.Diagnostics.Stopwatch.StartNew();
            _random = new System.Random(1);
            float sea = _scene.Water != null ? _scene.Water.SeaLevel : 0f;
            HeightGrid g = _scene.Grid;
            while (_places.Count < Places)
            {
                var p = new Place { X = _random.Next(100, g.CellsX - 200), Z = _random.Next(100, g.CellsZ - 200), Key = WorldSave.PlayerKey("old world", _places.Count.ToString()) };
                if (g.GetMetres(p.X, p.Z) > sea + 25f) _places.Add(p);
            }
        }

        void Act(Place p)
        {
            TerrainWorld w = _scene.World;
            if (_random.Next(5) < 3)
            {
                // Shovelling: most of it near the middle, as around a town.
                double r = 45.0 * _random.NextDouble() * _random.NextDouble(), a = _random.NextDouble() * System.Math.PI * 2;
                int vx = p.X + 50 + (int)(r * System.Math.Cos(a)), vz = p.Z + 50 + (int)(r * System.Math.Sin(a));
                if (!w.Shovel(vx, vz, _random.Next(2) * 2 - 1, p.Pack).Applied) _refused++;
            }
            else
            {
                // Galleries two high and four apart, back and forth, then a level further down.
                int step = p.Swings / 2, along = step % 100, row = step / 100 % 25, level = step / 2500;
                var at = new Vector3(w.Grid.Origin.x + (p.X + along + 0.5f) * w.Grid.CellSize, 0f, w.Grid.Origin.z + (p.Z + row * 4 + 0.5f) * w.Grid.CellSize);
                at.y = w.Grid.GetMetres(p.X, p.Z) - 6.5f - level * 5f - p.Swings % 2;
                p.Swings++;
                if (at.y > 2f && w.SolidAt(at)) w.Mine(at, 1f, 1f, false, false, p.Pack);
                else _refused++;
            }
            _scene.Save.Note(p.Key, "Old hand", p.Pack, new Vector3(p.X, 0f, p.Z), 0f);
        }
    }
}
