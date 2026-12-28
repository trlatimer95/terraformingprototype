using Terraform.Span;

namespace Terraform.Core
{
    /// <summary>
    /// Where dug material goes and dropped material comes from. Implement this on a game's own inventory and
    /// give it to DiggableTerrain.PackFor; MaterialPack is the plain one used until then.
    ///
    /// Amounts are whole units, twenty to a full half-metre layer of one square metre (GroundBlocks.UnitsPerBlock),
    /// and materials are numbered as in SpanMaterials. Add and Remove cannot refuse: by then the ground has
    /// moved. To stop someone whose bags are full, say no in TerrainWorld.MayWork.
    /// </summary>
    public interface IMaterialStore
    {
        int this[int material] { get; }
        void Add(BlockMix mix);
        void Remove(BlockMix mix);

        /// <summary>Hold exactly this, one amount for each material: from a save, or from the server.</summary>
        void Set(int[] units);
    }

    public static class MaterialStores
    {
        public static int Total(this IMaterialStore store)
        {
            int n = 0;
            for (int m = 0; m < SpanMaterials.Solids; m++) n += store[m];
            return n;
        }

        /// <summary>
        /// Choose what a shovel tips out: soil before stone, and never ore. Nothing is taken until
        /// the drop is known to be allowed.
        /// </summary>
        public static BlockMix ChooseFill(this IMaterialStore store, int units)
        {
            var mix = new BlockMix();
            for (byte m = SpanMaterials.Topsoil; m <= SpanMaterials.Rock && units > 0; m++)
            {
                int take = store[m] < units ? store[m] : units;
                if (take <= 0) continue;
                mix.Add(m, take);
                units -= take;
            }
            if (units > 0) mix.Add(SpanMaterials.Topsoil, units);
            return mix;
        }
    }
}
