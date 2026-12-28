namespace Terraform.Core
{
    /// <summary>What the game was started with.</summary>
    public static class CommandLine
    {
        public static bool Has(string name) { return System.Array.IndexOf(System.Environment.GetCommandLineArgs(), name) >= 0; }

        public static string Text(string name, string otherwise)
        {
            string[] args = System.Environment.GetCommandLineArgs();
            int i = System.Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : otherwise;
        }

        public static int Number(string name, int otherwise)
        {
            int n;
            return int.TryParse(Text(name, null), out n) ? n : otherwise;
        }

        public static float Metres(string name, float otherwise)
        {
            float n;
            return float.TryParse(Text(name, null), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out n) ? n : otherwise;
        }
    }
}
