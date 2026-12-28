using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using Debug = UnityEngine.Debug;

namespace Terraform.EditorTools
{
    /// <summary>
    /// Terraform > Multiplayer: build the game once, then start a server and as many players as you like
    /// on this computer. The same program is both; its command line says which (see NetMode).
    /// </summary>
    public static class Multiplayer
    {
        const string Folder = "Builds/Multiplayer";
        const string Exe = Folder + "/Terraform.exe";
        const string Menu = "Terraform/Multiplayer/";
        const string Started = "Terraform.Multiplayer.Started";
        const string World = "-world gaia4k ";

        [MenuItem(Menu + "1. Build", priority = 0)]
        public static void Build()
        {
            if (Running().Any()) { Tell("Close the server and players first: a running game cannot be replaced."); return; }
            var options = new BuildPlayerOptions
            {
                scenes = new[] { "Assets/Scenes/NativeHybrid.unity" },
                locationPathName = Exe,
                target = BuildTarget.StandaloneWindows64,
                subtarget = (int)StandaloneBuildSubtarget.Player,
            };
            BuildSummary done = BuildPipeline.BuildPlayer(options).summary;
            string said = "[Multiplayer] build " + done.result + " in " + done.totalTime.TotalSeconds.ToString("0") + " s";
            if (done.result == BuildResult.Succeeded) Debug.Log(said); else Debug.LogError(said);
            if (UnityEngine.Application.isBatchMode) EditorApplication.Exit(done.result == BuildResult.Succeeded ? 0 : 1);
        }

        [MenuItem(Menu + "2. Start Server and Two Players", priority = 1)]
        public static void StartAll()
        {
            if (!Built() || !StartServer()) return;
            StartPlayer(0);
            StartPlayer(1);
        }

        /// <summary>The last build, with instructions, as one file to send. It opens on the start screen.</summary>
        [MenuItem(Menu + "3. Make Zip for Friends", priority = 2)]
        public static void MakeZip()
        {
            if (!Built()) return;
            const string zip = "Builds/Terraform-Friends.zip";
            string part = zip + ".part";
            File.Delete(part);
            using (var file = File.Create(part))
            using (var archive = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (string path in Directory.GetFiles(Folder, "*", SearchOption.AllDirectories))
                {
                    string inside = path.Substring(Folder.Length + 1).Replace('\\', '/');
                    if (inside.EndsWith(".log") || inside.Contains("DontShipItWithYourGame") || inside.Contains("DoNotShip")) continue;
                    Add(archive, path, "Terraform/" + inside);
                }
                Add(archive, "Docs/friends-readme.txt", "Terraform/READ ME FIRST.txt");
                Add(archive, "Docs/safe-mode.bat", "Terraform/Safe mode (if it crashes).bat");
            }
            File.Delete(zip);
            File.Move(part, zip);
            Debug.Log("[Multiplayer] wrote " + zip + ", " + new FileInfo(zip).Length / 1048576 + " MB");
            if (!UnityEngine.Application.isBatchMode) EditorUtility.RevealInFinder(zip);
        }

        static void Add(System.IO.Compression.ZipArchive archive, string path, string name)
        {
            using (Stream to = archive.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open())
            using (FileStream from = File.OpenRead(path)) from.CopyTo(to);
        }

        [MenuItem(Menu + "Add Another Player", priority = 20)]
        public static void AddPlayer() { if (Built()) StartPlayer(Running().Count() - 1); }

        [MenuItem(Menu + "Stop Server and Players", priority = 21)]
        public static void StopAll()
        {
            foreach (Process p in Running().ToList()) p.Kill();
            SessionState.EraseString(Started);
        }

        [MenuItem(Menu + "Show Server Log", priority = 22)]
        public static void ShowLog()
        {
            if (File.Exists(Folder + "/server.log")) EditorUtility.OpenWithDefaultApp(Folder + "/server.log");
            else Tell("No server has been started yet.");
        }

        static bool StartServer()
        {
            if (Running().Any()) { Tell("A server or player is already running. Use Stop Server and Players first."); return false; }
            Launch(World + "-batchmode -nographics -heightWrite server -server -worldSave \"" + Terraform.Save.Worlds.Folder("Test server") + "\"", "server");
            return true;
        }

        static void StartPlayer(int n)
        {
            Launch(World + "-connect 127.0.0.1 -screen-fullscreen 0 -screen-width 1280 -screen-height 720 -name \"Player " + (n + 1) + "\"", "player" + (n + 1));
        }

        static void Launch(string arguments, string log)
        {
            Process p = Process.Start(new ProcessStartInfo
            {
                FileName = Path.GetFullPath(Exe),
                Arguments = arguments + " -logFile \"" + Path.GetFullPath(Folder + "/" + log + ".log") + "\"",
                UseShellExecute = false,
            });
            SessionState.SetString(Started, SessionState.GetString(Started, "") + p.Id + " ");
        }

        /// <summary>Only what this menu started, and only if it is still our game: Windows reuses ids.</summary>
        static System.Collections.Generic.IEnumerable<Process> Running()
        {
            foreach (string id in SessionState.GetString(Started, "").Split(new[] { ' ' }, System.StringSplitOptions.RemoveEmptyEntries))
            {
                Process p = null;
                try
                {
                    p = Process.GetProcessById(int.Parse(id));
                    if (p.HasExited || p.ProcessName != "Terraform") p = null;
                }
                catch (System.ArgumentException) { }
                catch (System.InvalidOperationException) { }
                if (p != null) yield return p;
            }
        }

        static bool Built()
        {
            if (File.Exists(Exe)) return true;
            Tell("Build it first, with Terraform > Multiplayer > 1. Build.");
            return false;
        }

        static void Tell(string what) { EditorUtility.DisplayDialog("Multiplayer", what, "OK"); }
    }
}
