using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Terraform.Simulation;
using Terraform.View;

namespace Terraform.Play
{
    /// <summary>
    /// Brings a server's collision up to date with its ground, once an update rather than once a click,
    /// so ground two players worked in the same update is rebuilt a single time.
    /// </summary>
    public sealed class ServerGround
    {
        readonly DigServer _server;
        readonly TiledTerrainView _surface;
        readonly DugGroundRenderer _dug;

        /// <summary>What the last update spent on each part, in milliseconds.</summary>
        public double TerrainMs { get; private set; }
        public double BricksMs { get; private set; }
        public double HolesMs { get; private set; }

        /// <summary>Inside BricksMs: shaping the walls, handing them to physics, and how many bricks.</summary>
        public double BuildMs { get { return _dug.BuildMs; } }
        public double CookMs { get { return _dug.CookMs; } }
        public int Bricks { get { return _dug.EditBricks; } }

        public ServerGround(DigServer server, TiledTerrainView surface, DugGroundRenderer dug)
        {
            _server = server;
            _surface = surface;
            _dug = dug;
        }

        public void CatchUp()
        {
            TerrainMs = BricksMs = HolesMs = 0;
            if (_server.SurfaceChanges.Count == 0 && _server.BrickChanges.Count == 0) return;

            var watch = Stopwatch.StartNew();
            foreach (RectInt r in _server.SurfaceChanges) _surface.Sync(r.xMin, r.yMin, r.xMax, r.yMax);
            TerrainMs = watch.Elapsed.TotalMilliseconds;

            if (_server.BrickChanges.Count > 0)
            {
                _dug.Flush(_server.BrickChanges);
                BricksMs = watch.Elapsed.TotalMilliseconds - TerrainMs;
                _dug.SyncHoles(new List<int>(_server.BrickChanges));
                HolesMs = watch.Elapsed.TotalMilliseconds - TerrainMs - BricksMs;
            }

            _server.ClearChanges();
        }
    }
}
