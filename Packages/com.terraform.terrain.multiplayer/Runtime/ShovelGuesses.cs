using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;

namespace Terraform.Net
{
    /// <summary>
    /// Shovels shown before the server has answered.
    ///
    /// The server's ground and our guesses are never mixed: before anything it says is taken in, every
    /// guess is lifted off, and afterwards those still unanswered are worked out again on top of what is
    /// now true. A wrong guess therefore leaves nothing behind, however many clicks were waiting on it.
    /// </summary>
    public sealed class ShovelGuesses
    {
        struct Guess
        {
            public DigRequest Ask;
            public Vector3 From;
            public int Plot;        // -1 when nothing is shown for it
        }

        readonly TerrainWorld _world;
        readonly float _reach;
        readonly List<Guess> _waiting = new List<Guess>();
        readonly Dictionary<int, ushort> _true = new Dictionary<int, ushort>();
        readonly Dictionary<int, ushort> _shown = new Dictionary<int, ushort>();
        bool _lifted;

        public ShovelGuesses(TerrainWorld world, float reach) { _world = world; _reach = reach; }

        public int Waiting { get { return _waiting.Count; } }
        public int Right { get; private set; }
        public int Wrong { get; private set; }

        /// <summary>Clicks that had to wait for the server, being near dug ground or refused by our own rules.</summary>
        public int NotGuessed { get; private set; }

        /// <summary>A shovel was asked for. True when it can be shown now, at the plot given.</summary>
        public bool Add(DigRequest ask, Vector3 from, List<RectInt> changed)
        {
            var g = new Guess { Ask = ask, From = from };
            Try(ref g);
            _waiting.Add(g);
            if (g.Plot < 0) return false;
            changed.Add(Around(g.Plot));
            return true;
        }

        void Try(ref Guess g)
        {
            HeightGrid grid = _world.Grid;
            // The rule says which plot only after moving it, so what stood there is worked back from the step.
            int vx, vz;
            _before.Clear();
            Remember(g.Ask);
            bool moved = _world.GuessShovel(g.Ask, g.From, _reach, out vx, out vz);
            g.Plot = moved ? vz * grid.VertsX + vx : -1;
            if (moved && !_true.ContainsKey(g.Plot)) _true[g.Plot] = _before[g.Plot];
        }

        readonly Dictionary<int, ushort> _before = new Dictionary<int, ushort>();

        void Remember(DigRequest ask)
        {
            HeightGrid grid = _world.Grid;
            bool level = ask.Action == DigAction.Level;
            int x0 = level ? ask.Site.X0 : ask.Vx, z0 = level ? ask.Site.Z0 : ask.Vz, size = level ? ask.Site.Size : 1;
            for (int z = z0; z < z0 + size; z++)
                for (int x = x0; x < x0 + size; x++)
                    if (grid.InBounds(x, z)) _before[z * grid.VertsX + x] = grid.GetStored(x, z);
        }

        /// <summary>Back to exactly what the server last said. Safe to call twice.</summary>
        public void Lift()
        {
            if (_lifted) return;
            _lifted = true;
            _shown.Clear();
            HeightGrid grid = _world.Grid;
            foreach (KeyValuePair<int, ushort> v in _true)
            {
                int x = v.Key % grid.VertsX, z = v.Key / grid.VertsX;
                _shown[v.Key] = grid.GetStored(x, z);
                grid.SetStored(x, z, v.Value);
            }
            _true.Clear();
        }

        /// <summary>The server's answer to a request. Call while lifted.</summary>
        public void Answer(DigReply reply)
        {
            int i = _waiting.FindIndex(g => g.Ask.Number == reply.Number);
            if (i < 0) return;
            int plot = _waiting[i].Plot;
            _waiting.RemoveAt(i);
            if (plot < 0) NotGuessed++;
            else if (reply.Applied && plot == reply.Vz * _world.Grid.VertsX + reply.Vx) Right++;
            else Wrong++;
        }

        /// <summary>Put the guesses still waiting back on top, and list what now looks different.</summary>
        public void Lay(List<RectInt> changed)
        {
            if (!_lifted) return;
            _lifted = false;
            for (int i = 0; i < _waiting.Count; i++)
            {
                Guess g = _waiting[i];
                Try(ref g);
                _waiting[i] = g;
                if (g.Plot >= 0 && !_shown.ContainsKey(g.Plot)) changed.Add(Around(g.Plot));
            }
            HeightGrid grid = _world.Grid;
            foreach (KeyValuePair<int, ushort> v in _shown)
                if (grid.GetStored(v.Key % grid.VertsX, v.Key / grid.VertsX) != v.Value) changed.Add(Around(v.Key));
        }

        RectInt Around(int plot)
        {
            HeightGrid grid = _world.Grid;
            int x = plot % grid.VertsX, z = plot / grid.VertsX, x0 = Mathf.Max(0, x - 2), z0 = Mathf.Max(0, z - 2);
            return new RectInt(x0, z0, Mathf.Min(grid.CellsX, x + 2) - x0, Mathf.Min(grid.CellsZ, z + 2) - z0);
        }
    }
}
