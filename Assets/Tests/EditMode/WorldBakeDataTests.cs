using System.IO;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;

namespace Terraform.Tests
{
    /// <summary>The baked world file: what goes in comes out, and a server can stop before the paint.</summary>
    public sealed class WorldBakeDataTests
    {
        static WorldBakeData Sample()
        {
            var d = new WorldBakeData
            {
                CellsX = 32,
                CellsZ = 32,
                CellSize = 1f,
                Origin = new Vector3(-16f, 0f, -16f),
                HeightRange = 64f,
                LayerNames = new[] { "grass", "rock" },
                SplatResolution = 4,
                Heights = new ushort[33 * 33],
                Dominant = new byte[16],
                Weights = new byte[16 * 2],
            };

            for (int i = 0; i < d.Heights.Length; i++) d.Heights[i] = (ushort)((i * 37) % 3000 + (i % 33 == 0 ? 60000 : 0));

            for (int t = 0; t < 16; t++)
            {
                // Rock on the right half of the world, grass on the left.
                bool right = t % 4 >= 2;
                d.Weights[t * 2] = (byte)(right ? 40 : 220);
                d.Weights[t * 2 + 1] = (byte)(right ? 215 : 35);
                d.Dominant[t] = WorldBakeData.PickDominant(d.Weights, t * 2, 2);
            }

            return d;
        }

        static WorldBakeData RoundTrip(WorldBakeData d, bool withPaint)
        {
            using (var stream = new MemoryStream())
            {
                d.Write(stream);
                stream.Position = 0;
                return WorldBakeData.Read(stream, withPaint);
            }
        }

        [Test]
        public void EverythingWrittenIsReadBack()
        {
            WorldBakeData before = Sample();
            WorldBakeData after = RoundTrip(before, true);

            Assert.AreEqual(before.CellsX, after.CellsX);
            Assert.AreEqual(before.Origin, after.Origin);
            Assert.AreEqual(before.HeightRange, after.HeightRange);
            CollectionAssert.AreEqual(before.LayerNames, after.LayerNames);
            CollectionAssert.AreEqual(before.Heights, after.Heights, "heights, including the wrap from a large jump");
            CollectionAssert.AreEqual(before.Dominant, after.Dominant);
            CollectionAssert.AreEqual(before.Weights, after.Weights);
        }

        [Test]
        public void WithoutPaintTheWeightsAreNeverRead()
        {
            WorldBakeData after = RoundTrip(Sample(), false);

            Assert.IsNull(after.Weights);
            Assert.IsNotNull(after.Dominant, "the simulation still needs to know what the ground is");
        }

        [Test]
        public void TheHeaviestLayerIsFoundByWorldPosition()
        {
            WorldBakeData d = RoundTrip(Sample(), false);

            Assert.AreEqual("grass", d.DominantLayerAt(-10f, 0f));
            Assert.AreEqual("rock", d.DominantLayerAt(10f, 0f));
            Assert.AreEqual("rock", d.DominantLayerAt(500f, 0f), "clamped to the world");
        }

        [Test]
        public void TheGridHoldsTheBakedHeights()
        {
            WorldBakeData d = Sample();
            HeightGrid grid = d.BuildGrid();

            Assert.AreEqual(d.Origin, grid.Origin);
            Assert.AreEqual(d.Heights[5 * 33 + 7], grid.GetRaw(7, 5));
        }
    }
}
