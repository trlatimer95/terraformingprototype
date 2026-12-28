using System;
using System.Collections.Generic;
using System.IO;

namespace Terraform.Save
{
    /// <summary>The saved worlds on this computer, one folder each. Hosting and playing alone share them.</summary>
    public static class Worlds
    {
        public static string Root { get { return Path.Combine(UnityEngine.Application.persistentDataPath, "Worlds"); } }

        public static string Folder(string name) { return Path.Combine(Root, name); }

        /// <summary>By name, the one played last first.</summary>
        public static List<string> All()
        {
            var found = new List<string>();
            if (!Directory.Exists(Root)) return found;
            foreach (string folder in Directory.GetDirectories(Root))
                if (File.Exists(Path.Combine(folder, "ore.map")) || WorldSave.Exists(folder)) found.Add(Path.GetFileName(folder));
            found.Sort((a, b) => Played(b).CompareTo(Played(a)));
            return found;
        }

        /// <summary>When a world was last written to.</summary>
        public static DateTime Played(string name)
        {
            DateTime last = DateTime.MinValue;
            string folder = Folder(name);
            if (Directory.Exists(folder))
                foreach (string file in Directory.GetFiles(folder))
                {
                    DateTime at = File.GetLastWriteTime(file);
                    if (at > last) last = at;
                }
            return last;
        }

        /// <summary>A name nothing uses yet.</summary>
        public static string NewName()
        {
            for (int n = 1; ; n++) if (!Directory.Exists(Folder("World " + n))) return "World " + n;
        }
    }
}
