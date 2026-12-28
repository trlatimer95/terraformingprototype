using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Simulation;

namespace Terraform.Tests
{
    /// <summary>The same connections on a server, where it matters whose shovel it is.</summary>
    public class ServerConnectionTests
    {
        [Test]
        public void AServerSaysWhoIsDiggingAndGivesEachTheirOwnPack()
        {
            var grid = new HeightGrid(96, 96, 1f, Vector3.zero, 60f);
            var world = new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2, UndoSteps = 1 });
            world.BuildOreField();
            var packs = new Dictionary<int, MaterialPack>();
            var server = new DigServer(world) { PackFor = p => packs[p] = new MaterialPack() };
            Vector3 feet = world.PlotWorld(40, 40);
            server.Join(3, feet, 0.0);
            server.Join(4, feet, 0.0);

            var asked = new List<int>();
            var told = new List<int>();
            world.MayWork = work => { asked.Add(work.Player); return work.Player == 4 ? "not your land" : null; };
            world.Changed += work => told.Add(work.Player);

            DigReply yes = server.Handle(3, new DigRequest { Number = 1, Action = DigAction.Dig, Vx = 41, Vz = 40 }, 1.0);
            DigReply no = server.Handle(4, new DigRequest { Number = 1, Action = DigAction.Dig, Vx = 41, Vz = 40 }, 1.0);

            Assert.AreEqual(DigOutcome.Applied, yes.Outcome, yes.Reason);
            Assert.AreEqual(DigOutcome.Refused, no.Outcome);
            Assert.AreEqual("not your land", no.Reason);
            CollectionAssert.AreEqual(new[] { 3, 4 }, asked);
            CollectionAssert.AreEqual(new[] { 3 }, told);
            Assert.Greater(packs[3].Total(), 0);
            Assert.AreEqual(0, packs[4].Total());
            Assert.AreEqual(0, world.Worker);
        }
    }
}
