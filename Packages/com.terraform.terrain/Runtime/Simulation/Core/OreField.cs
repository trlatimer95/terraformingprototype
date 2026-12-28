using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using UnityEngine;
using Terraform.Span;

namespace Terraform.Core
{
    /// <summary>
    /// Where the ore is: a function of position, of what the ground is like there, and of a
    /// seed the server keeps to itself.
    ///
    /// The first version was position alone, which made it deterministic but arbitrary -- a
    /// deposit had no reason to be where it was, or to be one mineral rather than another.
    /// Reading the terrain gives the distribution a shape a player can reason about before
    /// digging: silver in the peaks, coal in the low ground. Prospecting becomes a judgement
    /// instead of a lottery.
    ///
    /// **The seed is the secret, not a table.** A field anyone can evaluate is a field anyone
    /// can read the answers out of, which turns prospecting into a lookup for whoever is
    /// willing to run the arithmetic offline. A private seed is rolled once, when a world is
    /// created, and neither it nor the veins it made are ever sent to a client, which learns where
    /// ore is only by exposing it.
    ///
    /// **Every vein is laid when the world is created, and never again.** Which ore a vein holds is
    /// read from the ground, and players move the ground: working veins out afresh on each load could
    /// turn iron into silver. So <see cref="Freeze"/> lays them all at once, a server writes them down
    /// with <see cref="Write"/>, and from then on the ground and the rules here have no say in them.
    ///
    /// It cannot stop a client adding ore either way -- the span store is server state and
    /// mining is a server-validated edit -- so what the seed protects is knowledge, not
    /// integrity. Worth being clear about which of the two is at stake.
    ///
    /// Each deposit is a VEIN: a path through the rock, sometimes forked, rich along its middle and
    /// fading outward. The fade is the point. A hard-edged body is either hit or missed; a vein that
    /// thins out can be picked up at its edge and followed in, by digging toward whatever is richer.
    ///
    /// One end sits near the surface on purpose. Ore forty metres down is ore nobody finds,
    /// and the question this prototype has to answer is whether digging for it feels like
    /// anything, which needs it findable.
    /// </summary>
    public sealed class OreField
    {
        /// <summary>Spacing of the candidate lattice, in metres.</summary>
        public const float CellMetres = 22f;

        /// <summary>Fraction of lattice cells that hold a deposit.</summary>
        public const float Density = 0.55f;

        /// <summary>Deepest a vein runs, in metres below the rock head.</summary>
        public const float MaxDepth = 14f;

        /// <summary>Ores the field can place, in SpanMaterials order from FirstOre.</summary>
        public const int OreCount = SpanMaterials.LastOre - SpanMaterials.FirstOre + 1;

        /// <summary>Furthest a vein strays sideways from its middle. With the halo, still inside the next lattice cell.</summary>
        const float MaxReach = 13f;

        /// <summary>
        /// What the ground is like at a point: how high it stands relative to the rest of the
        /// world, and whether rock reaches the surface there.
        /// </summary>
        public delegate void Probe(float worldX, float worldZ, out float elevation01, out bool rocky);

        /// <summary>
        /// Server-side world state. Rolled once when a world is created and persisted with
        /// it; never sent to a client. Two worlds with the same seed and the same terrain have
        /// the same ore, which is what makes a saved world reloadable without storing one.
        /// </summary>
        public readonly uint Seed;

        Probe _probe;
        bool _frozen;
        readonly Dictionary<long, Deposit> _cache = new Dictionary<long, Deposit>();

        public OreField(Probe probe, uint seed)
        {
            _probe = probe;
            Seed = seed == 0u ? 1u : seed;
        }

        /// <summary>Whether the veins are settled. Nothing about the ground can change them after that.</summary>
        public bool Frozen { get { return _frozen; } }

        /// <summary>Veins on record. Only complete once frozen.</summary>
        public int Veins
        {
            get
            {
                int n = 0;
                foreach (Deposit d in _cache.Values) if (d.Exists) n++;
                return n;
            }
        }

        /// <summary>Lay every vein that can reach a world rectangle now, and stop reading the ground.</summary>
        public void Freeze(float minX, float minZ, float maxX, float maxZ)
        {
            if (_frozen) return;

            // One lattice cell further than the world: GradesAt looks in the neighbours too.
            int cx1 = Mathf.FloorToInt(maxX / CellMetres) + 1, cz1 = Mathf.FloorToInt(maxZ / CellMetres) + 1;
            for (int cz = Mathf.FloorToInt(minZ / CellMetres) - 1; cz <= cz1; cz++)
                for (int cx = Mathf.FloorToInt(minX / CellMetres) - 1; cx <= cx1; cx++) At(cx, cz);

            _frozen = true;
            _probe = null;
        }

        // ---- file ---------------------------------------------------------------------------

        const int Magic = 0x4F524654;   // "TFRO"
        const int FileVersion = 1;

        /// <summary>
        /// Every vein, and which map they were laid in. Server only: this is the answer sheet.
        /// </summary>
        public void Write(Stream output, string map, ulong mapFingerprint)
        {
            if (!_frozen) throw new System.InvalidOperationException("the veins are not settled yet");

            using (var deflate = new DeflateStream(output, System.IO.Compression.CompressionLevel.Optimal, true))
            using (var w = new BinaryWriter(deflate))
            {
                w.Write(Magic);
                w.Write(FileVersion);
                w.Write(map ?? string.Empty);
                w.Write(mapFingerprint);
                w.Write(Seed);
                w.Write(Veins);

                foreach (KeyValuePair<long, Deposit> pair in _cache)
                {
                    Deposit d = pair.Value;
                    if (!d.Exists) continue;

                    w.Write(pair.Key);
                    w.Write(d.Material);
                    w.Write(d.Outcrops);
                    w.Write(d.X); w.Write(d.Z); w.Write(d.Bound);
                    w.Write((byte)d.From.Length);
                    for (int i = 0; i < d.From.Length; i++)
                    {
                        WritePoint(w, d.From[i]); WritePoint(w, d.To[i]);
                        w.Write(d.FromWidth[i]); w.Write(d.ToWidth[i]);
                    }
                }

                w.Write(Magic);   // so a file cut short is noticed
            }
        }

        /// <summary>Read veins back exactly as they were laid.</summary>
        public static OreField Read(Stream input, out string map, out ulong mapFingerprint)
        {
            using (var deflate = new DeflateStream(input, CompressionMode.Decompress, true))
            using (var r = new BinaryReader(deflate))
            {
                if (r.ReadInt32() != Magic) throw new InvalidDataException("not an ore map");
                int version = r.ReadInt32();
                if (version != FileVersion) throw new InvalidDataException("ore map version " + version + ", expected " + FileVersion);

                map = r.ReadString();
                mapFingerprint = r.ReadUInt64();
                var field = new OreField(null, r.ReadUInt32()) { _frozen = true };

                int veins = r.ReadInt32();
                for (int v = 0; v < veins; v++)
                {
                    long key = r.ReadInt64();
                    var d = new Deposit { Exists = true, Material = r.ReadByte(), Outcrops = r.ReadBoolean() };
                    d.X = r.ReadSingle(); d.Z = r.ReadSingle(); d.Bound = r.ReadSingle();

                    int n = r.ReadByte();
                    d.From = new Vector3[n]; d.To = new Vector3[n];
                    d.FromWidth = new float[n]; d.ToWidth = new float[n];
                    for (int i = 0; i < n; i++)
                    {
                        d.From[i] = ReadPoint(r); d.To[i] = ReadPoint(r);
                        d.FromWidth[i] = r.ReadSingle(); d.ToWidth[i] = r.ReadSingle();
                    }
                    field._cache[key] = d;
                }

                if (r.ReadInt32() != Magic) throw new InvalidDataException("the ore map is damaged");
                return field;
            }
        }

        static void WritePoint(BinaryWriter w, Vector3 p) { w.Write(p.x); w.Write(p.y); w.Write(p.z); }
        static Vector3 ReadPoint(BinaryReader r) { return new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }

        struct Deposit
        {
            public bool Exists;
            public byte Material;
            public bool Outcrops;

            /// <summary>Middle of the vein, and how far from it any of its ore can be.</summary>
            public float X, Z, Bound;

            /// <summary>The path, as x, metres below the ROCK HEAD, z. Segments join pairs of points.</summary>
            public Vector3[] From, To;
            public float[] FromWidth, ToWidth;
        }

        /// <summary>A vein as a prospector's answer: where its shallow end is, and which way it runs.</summary>
        public struct Found
        {
            public float X, Z;
            public float Depth;
            public float Radius;
            public float Length;
            public float Heading;
            public byte Material;
            public bool Outcrops;
        }

        // Share of the rock in the core, and how wide the vein is, for coal, iron, copper, silver.
        static readonly float[] Peak = { 0.75f, 0.60f, 0.55f, 0.45f };
        static readonly float[] Width = { 1.35f, 1.10f, 1.00f, 0.85f };

        /// <summary>Half-width of the core and how fast the share falls beyond it, for a vein one metre wide.</summary>
        const float CoreMetres = 0.35f, Falloff = 1.35f;

        /// <summary>Below this share there is nothing worth calling ore.</summary>
        const float Faintest = 0.025f;

        const float WidestScale = 1.35f * 1.3f;
        static readonly float HaloMetres = (CoreMetres + Mathf.Log(0.75f / Faintest) / Falloff) * WidestScale;

        /// <summary>Core share of an ore's veins, so a readout or a test can say how close to it a block is.</summary>
        public static float PeakOf(byte ore) { return Peak[ore - SpanMaterials.FirstOre]; }

        /// <summary>
        /// Each ore's share of the rock at a point and depth below the rock head, 0 to 1. False when
        /// there is none at all. Where veins cross, both are there, up to most of the rock between them.
        /// </summary>
        public bool GradesAt(float worldX, float depthBelowRockHead, float worldZ, float[] grades)
        {
            for (int i = 0; i < OreCount; i++) grades[i] = 0f;
            if (depthBelowRockHead > MaxDepth + HaloMetres) return false;

            int cx = Mathf.FloorToInt(worldX / CellMetres);
            int cz = Mathf.FloorToInt(worldZ / CellMetres);
            var at = new Vector3(worldX, depthBelowRockHead, worldZ);
            float total = 0f;

            // The neighbours too: a vein runs well past the lattice cell it belongs to.
            for (int j = -1; j <= 1; j++)
            {
                for (int i = -1; i <= 1; i++)
                {
                    Deposit d = At(cx + i, cz + j);
                    if (!d.Exists) continue;

                    float dx = worldX - d.X, dz = worldZ - d.Z;
                    if (dx * dx + dz * dz > d.Bound * d.Bound) continue;

                    int ore = d.Material - SpanMaterials.FirstOre;
                    float g = Share(ref d, at) * Peak[ore];
                    if (g < Faintest || g <= grades[ore]) continue;

                    total += g - grades[ore];
                    grades[ore] = g;
                }
            }

            const float most = 0.85f;
            if (total > most)
                for (int i = 0; i < OreCount; i++) grades[i] *= most / total;

            return total > 0f;
        }

        /// <summary>Whether GradesAt could find anything here at some depth.</summary>
        public bool AnyNear(float worldX, float worldZ)
        {
            int cx = Mathf.FloorToInt(worldX / CellMetres), cz = Mathf.FloorToInt(worldZ / CellMetres);
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                {
                    Deposit d = At(cx + i, cz + j);
                    float dx = worldX - d.X, dz = worldZ - d.Z;
                    if (d.Exists && dx * dx + dz * dz <= d.Bound * d.Bound) return true;
                }
            return false;
        }

        /// <summary>One in the core, falling away with distance from the path, faster where it is pinched.</summary>
        static float Share(ref Deposit d, Vector3 at)
        {
            float nearest = float.MaxValue;
            for (int i = 0; i < d.From.Length; i++)
            {
                Vector3 along = d.To[i] - d.From[i];
                float t = Mathf.Clamp01(Vector3.Dot(at - d.From[i], along) / Mathf.Max(1e-6f, along.sqrMagnitude));
                float width = Mathf.Lerp(d.FromWidth[i], d.ToWidth[i], t);
                float away = (at - (d.From[i] + along * t)).magnitude / width;
                if (away < nearest) nearest = away;
            }
            return Mathf.Exp(-Falloff * Mathf.Max(0f, nearest - CoreMetres));
        }

        /// <summary>
        /// Every vein whose shallow end falls in a world rectangle, nearest first.
        ///
        /// A development and server-side tool. Handing this to a client would give away the
        /// thing the seed exists to protect.
        /// </summary>
        public List<Found> Enumerate(float minX, float minZ, float maxX, float maxZ, Vector2 near)
        {
            var found = new List<Found>();

            int cx0 = Mathf.FloorToInt(minX / CellMetres) - 1;
            int cz0 = Mathf.FloorToInt(minZ / CellMetres) - 1;
            int cx1 = Mathf.FloorToInt(maxX / CellMetres) + 1;
            int cz1 = Mathf.FloorToInt(maxZ / CellMetres) + 1;

            for (int cz = cz0; cz <= cz1; cz++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    Deposit d = At(cx, cz);
                    if (!d.Exists) continue;

                    Vector3 mouth = d.From[0];
                    if (mouth.x < minX || mouth.x > maxX || mouth.z < minZ || mouth.z > maxZ) continue;

                    float length = 0f;
                    Vector3 far = mouth;
                    for (int i = 0; i < d.From.Length; i++)
                    {
                        if (d.From[i] != far) break;   // the fork starts here; the trunk is measured
                        length += (d.To[i] - d.From[i]).magnitude;
                        far = d.To[i];
                    }

                    found.Add(new Found
                    {
                        X = mouth.x, Z = mouth.z,
                        Depth = mouth.y,
                        Radius = 1.5f,
                        Length = length,
                        Heading = Mathf.Atan2(far.x - mouth.x, far.z - mouth.z) * Mathf.Rad2Deg,
                        Material = d.Material,
                        Outcrops = d.Outcrops
                    });
                }
            }

            found.Sort((a, b) =>
            {
                float da = (a.X - near.x) * (a.X - near.x) + (a.Z - near.y) * (a.Z - near.y);
                float db = (b.X - near.x) * (b.X - near.x) + (b.Z - near.y) * (b.Z - near.y);
                return da.CompareTo(db);
            });

            return found;
        }

        Deposit At(int cx, int cz)
        {
            long key = ((long)cx << 32) ^ (uint)cz;

            Deposit cached;
            if (_cache.TryGetValue(key, out cached)) return cached;
            if (_frozen) return new Deposit();   // off the edge of the world, or no vein here

            Deposit d = Build(cx, cz);
            _cache[key] = d;
            return d;
        }

        /// <summary>
        /// Preferred height of each mineral, and how far from it it will still appear.
        ///
        /// Overlapping on purpose. Hard bands would draw a visible contour across the map
        /// where one mineral stopped and the next began; overlapping ones let the mix shift
        /// as you climb, which is what makes elevation a clue rather than a rule.
        /// </summary>
        static readonly float[] Prefer = { 0.15f, 0.62f, 0.42f, 0.90f };   // coal, iron, copper, silver
        static readonly float[] Tolerate = { 0.42f, 0.34f, 0.34f, 0.30f };

        static readonly byte[] Minerals =
        {
            SpanMaterials.Coal, SpanMaterials.Iron, SpanMaterials.Copper, SpanMaterials.Silver
        };

        Deposit Build(int cx, int cz)
        {
            var d = new Deposit();

            uint h = Hash(Seed ^ (uint)(cx * 73856093) ^ (uint)(cz * 19349663));

            d.Exists = Unit(h) < Density;
            if (!d.Exists) return d;

            h = Hash(h);
            float jx = (Unit(h) - 0.5f) * CellMetres * 0.7f;

            h = Hash(h);
            float jz = (Unit(h) - 0.5f) * CellMetres * 0.7f;

            d.X = (cx + 0.5f) * CellMetres + jx;
            d.Z = (cz + 0.5f) * CellMetres + jz;

            float elevation = 0.5f;
            bool rocky = false;
            if (_probe != null) _probe(d.X, d.Z, out elevation, out rocky);

            // Weighted by how close this ground is to each mineral's preferred height, then
            // drawn from that weighting -- so a peak usually gives silver and sometimes gives
            // iron, rather than always giving silver.
            float total = 0f;
            var weight = new float[Minerals.Length];

            for (int i = 0; i < Minerals.Length; i++)
            {
                weight[i] = Mathf.Max(0f, 1f - Mathf.Abs(elevation - Prefer[i]) / Tolerate[i]);
                total += weight[i];
            }

            h = Hash(h);
            float pick = Unit(h) * (total > 0.0001f ? total : 1f);

            d.Material = Minerals[0];

            for (int i = 0; i < Minerals.Length; i++)
            {
                pick -= weight[i];
                if (pick > 0f) continue;

                d.Material = Minerals[i];
                break;
            }

            BuildVein(ref d, h);
            return d;
        }

        /// <summary>
        /// Lay the path: a trunk that wanders and dips away from a shallow end, swelling and pinching
        /// as it goes, and often one fork off its middle.
        /// </summary>
        void BuildVein(ref Deposit d, uint h)
        {
            const int trunk = 5;
            float scale = Width[d.Material - SpanMaterials.FirstOre];
            var points = new Vector3[trunk + 1];
            var widths = new float[trunk + 1];

            h = Hash(h);
            float heading = Unit(h) * Mathf.PI * 2f;
            h = Hash(h);
            float dip = Mathf.Lerp(0.08f, 0.45f, Unit(h));   // metres down per metre along

            for (int i = 0; i <= trunk; i++)
            {
                h = Hash(h);
                widths[i] = Mathf.Lerp(0.75f, 1.3f, Unit(h)) * scale;
                if (i == trunk) break;

                h = Hash(h);
                heading += (Unit(h) - 0.5f) * 1.1f;
                h = Hash(h);
                float step = Mathf.Lerp(2.4f, 4.4f, Unit(h));
                h = Hash(h);
                float down = step * dip * Mathf.Lerp(0.3f, 1.7f, Unit(h));
                points[i + 1] = points[i] + new Vector3(Mathf.Sin(heading) * step, down, Mathf.Cos(heading) * step);
            }

            // Centred on the lattice point, so nothing strays past the cells GradesAt looks in.
            var shift = new Vector3(d.X - (points[0].x + points[trunk].x) * 0.5f, 0f, d.Z - (points[0].z + points[trunk].z) * 0.5f);
            for (int i = 0; i <= trunk; i++) points[i] += shift;

            // Where rock reaches the surface the rock head IS the surface, so a vein starting near
            // zero breaks ground. Everywhere else it starts under a metre or so of rock, which is
            // still within a couple of swings.
            float elevation;
            bool rocky = false;
            if (_probe != null) _probe(points[0].x, points[0].z, out elevation, out rocky);
            h = Hash(h);
            d.Outcrops = rocky && Unit(h) < 0.55f;
            h = Hash(h);
            float start = d.Outcrops ? Mathf.Lerp(-0.3f, 0.5f, Unit(h)) : Mathf.Lerp(0.4f, 2.5f, Unit(h));

            var from = new List<Vector3>();
            var to = new List<Vector3>();
            var fromWidth = new List<float>();
            var toWidth = new List<float>();

            for (int i = 0; i <= trunk; i++)
            {
                points[i].y = Mathf.Min(points[i].y + start, MaxDepth);
                points[i] = Rein(points[i], d);
                if (i == 0) continue;
                from.Add(points[i - 1]); to.Add(points[i]);
                fromWidth.Add(widths[i - 1]); toWidth.Add(widths[i]);
            }

            h = Hash(h);
            if (Unit(h) < 0.6f)
            {
                h = Hash(h);
                int at = 1 + (int)(Unit(h) * (trunk - 1));
                Vector3 p = points[at];
                float w = widths[at];

                h = Hash(h);
                float turn = Mathf.Lerp(0.7f, 1.3f, Unit(h));
                h = Hash(h);
                Vector3 run = points[at] - points[at - 1];
                float fork = Mathf.Atan2(run.x, run.z) + (Unit(h) < 0.5f ? -turn : turn);

                for (int i = 0; i < 2; i++)
                {
                    h = Hash(h);
                    float step = Mathf.Lerp(2f, 3.6f, Unit(h));
                    h = Hash(h);
                    float down = step * Mathf.Lerp(-0.2f, 0.4f, Unit(h));
                    Vector3 next = Rein(p + new Vector3(Mathf.Sin(fork) * step, down, Mathf.Cos(fork) * step), d);
                    next.y = Mathf.Clamp(next.y, 0.4f, MaxDepth);

                    float narrow = Mathf.Max(0.7f * scale, w * 0.8f);
                    from.Add(p); to.Add(next);
                    fromWidth.Add(w); toWidth.Add(narrow);
                    p = next;
                    w = narrow;
                }
            }

            d.From = from.ToArray(); d.To = to.ToArray();
            d.FromWidth = fromWidth.ToArray(); d.ToWidth = toWidth.ToArray();
            d.Bound = MaxReach + HaloMetres;
        }

        static Vector3 Rein(Vector3 p, Deposit d)
        {
            float dx = p.x - d.X, dz = p.z - d.Z;
            float away = Mathf.Sqrt(dx * dx + dz * dz);
            if (away <= MaxReach) return p;
            return new Vector3(d.X + dx * MaxReach / away, p.y, d.Z + dz * MaxReach / away);
        }

        /// <summary>
        /// Integer avalanche. Adjacent lattice cells must not correlate, or the deposits line
        /// up into rows.
        /// </summary>
        internal static uint Hash(uint x)
        {
            x ^= 2747636419u;
            x *= 2654435769u;
            x ^= x >> 16;
            x *= 2654435769u;
            x ^= x >> 16;
            x *= 2654435769u;
            return x;
        }

        static float Unit(uint h) { return (h & 0xFFFFFF) / (float)0x1000000; }
    }
}
