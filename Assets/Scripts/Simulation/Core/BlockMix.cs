using System.Text;
using Terraform.Span;

namespace Terraform.Core
{
    /// <summary>
    /// What a block of ground is made of, in whole units: up to seven materials, a byte each, in one
    /// number. Small enough to keep one per changed block and to send as it is.
    /// </summary>
    public struct BlockMix
    {
        public ulong Bits;

        public int this[int material] { get { return (int)((Bits >> (material * 8)) & 0xFF); } }

        public int Total
        {
            get
            {
                int n = 0;
                for (int m = 0; m < SpanMaterials.Solids; m++) n += this[m];
                return n;
            }
        }

        public void Add(int material, int units) { Bits += (ulong)units << (material * 8); }

        /// <summary>The caller has checked there are that many.</summary>
        public void Remove(int material, int units) { Bits -= (ulong)units << (material * 8); }

        /// <summary>The ore there is most of, and how many units of it. Zero units when there is none.</summary>
        public int RichestOre(out byte ore)
        {
            ore = SpanMaterials.FirstOre;
            int best = 0;
            for (byte m = SpanMaterials.FirstOre; m <= SpanMaterials.LastOre; m++)
                if (this[m] > best) { best = this[m]; ore = m; }
            return best;
        }

        /// <summary>The layer this would lie as if it were tipped out: the soil or rock there is most of.</summary>
        public byte Bulk
        {
            get
            {
                byte best = SpanMaterials.Topsoil;
                for (byte m = SpanMaterials.Subsoil; m <= SpanMaterials.Rock; m++) if (this[m] > this[best]) best = m;
                return this[best] > 0 ? best : Total > 0 ? SpanMaterials.Rock : SpanMaterials.Topsoil;
            }
        }

        /// <summary>"8 iron, 32 rock", ores first because they are what was being looked for.</summary>
        public override string ToString() { return Describe(false); }

        public string Describe(bool percent)
        {
            int total = Total;
            if (total == 0) return "nothing";

            var text = new StringBuilder();
            for (int m = SpanMaterials.Solids - 1; m >= 0; m--)
            {
                if (this[m] == 0) continue;
                if (text.Length > 0) text.Append(", ");
                if (percent) text.Append(this[m] * 100 / total).Append("% ");
                else text.Append(this[m]).Append(' ');
                text.Append(SpanMaterials.Names[m]);
            }
            return text.ToString();
        }
    }

    /// <summary>
    /// What a player is carrying, in the same units blocks are counted in. A stand-in for an
    /// inventory: there is no limit, and dropping more than is carried goes below zero as topsoil
    /// owed, so the total still balances.
    /// </summary>
    public sealed class MaterialPack
    {
        readonly int[] _units = new int[SpanMaterials.Solids];

        public int this[int material] { get { return _units[material]; } }

        public int Total
        {
            get
            {
                int n = 0;
                for (int m = 0; m < _units.Length; m++) n += _units[m];
                return n;
            }
        }

        /// <summary>Take a server's word for what is carried.</summary>
        public void Set(int[] units) { System.Array.Copy(units, _units, _units.Length); }

        public void Add(BlockMix mix) { for (int m = 0; m < _units.Length; m++) _units[m] += mix[m]; }
        public void Remove(BlockMix mix) { for (int m = 0; m < _units.Length; m++) _units[m] -= mix[m]; }

        /// <summary>
        /// Choose what a shovel tips out: soil before stone, and never ore. Nothing is taken until
        /// the drop is known to be allowed.
        /// </summary>
        public BlockMix ChooseFill(int units)
        {
            var mix = new BlockMix();
            for (byte m = SpanMaterials.Topsoil; m <= SpanMaterials.Rock && units > 0; m++)
            {
                int take = _units[m] < units ? _units[m] : units;
                if (take <= 0) continue;
                mix.Add(m, take);
                units -= take;
            }
            if (units > 0) mix.Add(SpanMaterials.Topsoil, units);
            return mix;
        }

        public override string ToString()
        {
            var text = new StringBuilder();
            for (int m = _units.Length - 1; m >= 0; m--)
            {
                if (_units[m] == 0) continue;
                if (text.Length > 0) text.Append(", ");
                text.Append(_units[m]).Append(' ').Append(SpanMaterials.Names[m]);
            }
            return text.Length > 0 ? text.ToString() : "nothing";
        }
    }
}
