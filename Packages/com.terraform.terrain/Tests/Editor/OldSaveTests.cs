using System.IO;
using NUnit.Framework;
using UnityEngine;
using Terraform.Core;
using Terraform.Save;
using Terraform.Simulation;
using Terraform.Span;

namespace Terraform.Tests
{
    /// <summary>
    /// A world saved by an earlier version still opens as it was. The files were written by the version in
    /// the folder's name and must never be made again: a world someone has been playing cannot be either.
    /// </summary>
    public class OldSaveTests
    {
        const int Size = 96;
        const ulong Map = 5;
        static string Kept { get { return System.Environment.GetEnvironmentVariable("TERRAFORM_OLD_SAVE") ?? Path.GetFullPath("Packages/com.terraform.terrain/Tests/Editor/OldSaves/0.1"); } }
        static readonly ulong Ann = WorldSave.PlayerKey("secret", "Ann");

        static TerrainWorld World()
        {
            var grid = new HeightGrid(Size, Size, 1f, Vector3.zero, 60f);
            for (int z = 0; z <= Size; z++)
                for (int x = 0; x <= Size; x++) grid.SetRaw(x, z, (ushort)(1200 + (x * 7 + z * 5) / 16 * 2));
            return new TerrainWorld(grid, new TerrainWorldSettings { ColumnSize = 0.5f, SurfaceDetail = 2, UndoSteps = 16, OreSeed = 77 });
        }

        static ulong Mix(ulong h, ulong v) { return (h ^ v) * 1099511628211UL; }

        /// <summary>Everything in the ground, not only what a save says of it.</summary>
        static string Picture(TerrainWorld w, WorldSave save)
        {
            ulong heights = 14695981039346656037UL, columns = heights, blocks = heights;
            for (int z = 0; z <= Size; z++) for (int x = 0; x <= Size; x++) heights = Mix(heights, w.Grid.GetRaw(x, z));
            HybridWorld h = w.Hybrid;
            for (int z = 0; z < h.Spans.ColumnsZ; z++)
                for (int x = 0; x < h.Spans.ColumnsX; x++)
                    if (h.IsMaterialised(x, z))
                    {
                        columns = Mix(columns, (ulong)(z * h.Spans.ColumnsX + x));
                        foreach (MaterialSpan s in h.Spans.Column(x, z)) columns = Mix(Mix(Mix(columns, (ulong)s.BottomMm), (ulong)s.TopMm), s.Material);
                    }
            for (int cz = 20; cz < 76; cz++) for (int cx = 20; cx < 76; cx++) for (int level = 60; level < 150; level++) blocks = Mix(blocks, h.Blocks.At(cx, cz, level).Bits);
            SavedPlayer p = save.PlayerOf(Ann);
            return string.Format(System.Globalization.CultureInfo.InvariantCulture, "heights {0:x16}\ncolumns {1:x16} of {2}\nblocks {3:x16}, {4} changed\npack {5}\nstood {6} {7} {8} facing {9}\n",
                                 heights, columns, h.MaterialisedColumns, blocks, h.Blocks.ChangedBlocks, string.Join(" ", p.Units), p.Feet.x, p.Feet.y, p.Feet.z, p.Yaw);
        }

        static string Copy()
        {
            string to = Path.Combine(Path.GetTempPath(), "terraform-old-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(Kept, "*.bin")) File.Copy(f, Path.Combine(to, Path.GetFileNameWithoutExtension(f)));
            return to;
        }

        [Test]
        public void AWorldFromVersion01StillOpens()
        {
            string folder = Copy();
            try
            {
                TerrainWorld w = World();
                string map;
                ulong fingerprint;
                using (var f = File.OpenRead(Path.Combine(folder, "ore.map"))) w.UseOre(OreField.Read(f, out map, out fingerprint));
                Assert.AreEqual("hills", map);
                using (var save = new WorldSave(folder, w, "hills", Map))
                {
                    Assert.IsTrue(save.Restored);
                    Assert.IsFalse(save.MapChanged);
                    Assert.AreEqual(File.ReadAllText(Path.Combine(Kept, "expected.txt")).Replace("\r", ""), Picture(w, save));
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        /// <summary>How the files were made. Only for the save of a new version, in a new folder.</summary>
        [Test, Explicit]
        public void WriteASaveToKeep()
        {
            string folder = Kept;
            Assert.IsFalse(Directory.Exists(folder), "never over one that is there");
            Directory.CreateDirectory(folder);
            TerrainWorld w = World();
            w.BuildOreField();
            using (var f = File.Create(Path.Combine(folder, "ore.map"))) w.Hybrid.Ore.Write(f, "hills", Map);
            var random = new System.Random(3);
            var pack = new MaterialPack();
            string picture;
            using (var save = new WorldSave(folder, w, "hills", Map))
            {
                for (int i = 0; i < 400; i++)
                {
                    int x = 30 + random.Next(36), z = 30 + random.Next(36);
                    if (i % 4 == 0) w.Shovel(x, z, -1, pack);
                    else if (i % 4 == 1) w.Shovel(x, z, +1, pack);
                    else
                    {
                        var at = new Vector3(40f + i % 16, 0f, 48f);
                        at.y = w.GroundMetresAt(at.x, at.z) - 1f - i / 40;
                        Vector3 mid;
                        float across;
                        w.PlanSwing(at, Vector3.down, 1f, true, out mid, out across);
                        w.Mine(mid, across, 1f, false, i < 40, pack, at);
                    }
                    w.Hybrid.ClearDirty();
                    save.Note(Ann, "Ann", pack, new Vector3(i, 2.5f, 3f), 45f);
                    save.Commit();
                    if (i == 200) w.Shovel(31, 31, -1, pack);
                }
                save.Commit();
                picture = Picture(w, save);
            }
            foreach (string f in Directory.GetFiles(folder)) if (!f.EndsWith("in-use.lock")) File.Move(f, f + ".bin"); else File.Delete(f);
            File.WriteAllText(Path.Combine(folder, "expected.txt"), picture);
        }
    }
}
