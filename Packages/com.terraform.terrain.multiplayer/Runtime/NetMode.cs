using Unity.Networking.Transport;
using Unity.Networking.Transport.Utilities;
using Terraform.Core;
using Terraform.Play;

namespace Terraform.Net
{
    /// <summary>
    /// Whether this copy of the game is a server, a player on one, or neither, from its command line:
    ///
    ///   -server [-port 7777] [-public]      without -public, only this computer can join
    ///   -connect 127.0.0.1 [-port 7777]     [-netDelay MS -netLoss PERCENT] acts out a poor connection
    ///
    /// or from the start screen. A public server must have a password, given in the environment variable
    /// TERRAFORM_PASSWORD because other programs can read a command line.
    /// </summary>
    public static class NetMode
    {
        public static readonly bool Server = CommandLine.Has("-server");
        public static string Address { get; private set; } = CommandLine.Text("-connect", null);
        public static bool Client { get { return Address != null && !Server; } }
        public static bool On { get { return Server || Client; } }

        /// <summary>Many bots in one program, each with its own connection. See NetSwarm.</summary>
        public static readonly bool Swarm = CommandLine.Has("-netSwarm");

        /// <summary>On a server, let bots say where they start. Never for real players.</summary>
        public static readonly bool Testing = CommandLine.Has("-netTest");

        public static ushort Port { get; private set; } = (ushort)CommandLine.Number("-port", NetFormat.Port);
        public static readonly ushort HostPort = Port;
        public static readonly bool Public = CommandLine.Has("-public");

        const string PasswordVariable = "TERRAFORM_PASSWORD";

        /// <summary>What a server asks for, or what a player answers with. Null or empty: none.</summary>
        public static string Password { get; private set; } = System.Environment.GetEnvironmentVariable(PasswordVariable);

        public static string PlayerName { get; private set; } = CommandLine.Text("-name", "");

        /// <summary>
        /// Every terrain is made ready for its part, and given its server or its connection, without the scene
        /// or the terrain package having to know.
        /// </summary>
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Attach()
        {
            DiggableTerrain.Preparing -= Prepare;
            DiggableTerrain.Preparing += Prepare;
            DiggableTerrain.Ready -= Begin;
            DiggableTerrain.Ready += Begin;
            if (Server && DiggableTerrain.CannotOpenWorld == null)
                DiggableTerrain.CannotOpenWorld = (terrain, why) => { UnityEngine.Application.Quit(CannotOpen); return true; };
        }

        /// <summary>What a server's program ends with when it cannot open its world, and when it can no longer save it.</summary>
        public const int CannotOpen = 2, CannotSave = 5;

        static void Prepare(DiggableTerrain terrain)
        {
            if (!On) return;
            terrain.Remote = Client;
            terrain.SavedElsewhere = true;
            terrain.WantFingerprint = true;         // so a player on another map can be turned away
            terrain.CarveTestMine = false;          // a server's ground starts as the map, and so must a player's
            terrain.OwnPlayer = null;               // the simple body is the one a server can walk
            if (World != null) terrain.BakedWorld = World;
            if (!Server) return;
            terrain.OreSeed = 0u;                   // nobody may know it
            terrain.BakedWorld = CommandLine.Text("-world", terrain.BakedWorld);
            terrain.WorldFolder = CommandLine.Text("-worldSave", terrain.WorldFolder);
        }

        static void Begin(DiggableTerrain terrain)
        {
            if (Server) terrain.gameObject.AddComponent<NetServer>().Scene = terrain;
            else if (Client && !Swarm) terrain.gameObject.AddComponent<NetClient>().Scene = terrain;
        }

        /// <summary>For playing alone: no server, but a name to keep things under.</summary>
        public static void Alone(string name)
        {
            Address = null;
            PlayerName = name;
        }

        /// <summary>The baked world a menu chose, or null to go by the command line.</summary>
        public static string World;

        /// <summary>The server this game started for its friends, or null.</summary>
        public static System.Diagnostics.Process Hosted { get; private set; }

        /// <summary>"example.net", "1.2.3.4" or either with ":7777".</summary>
        public static bool SplitAddress(string text, out string address, out ushort port)
        {
            address = (text ?? "").Trim();
            port = NetFormat.Port;
            int colon = address.LastIndexOf(':');
            if (colon >= 0)
            {
                if (!ushort.TryParse(address.Substring(colon + 1), out port) || port == 0) return false;
                address = address.Substring(0, colon).Trim();
            }
            return address.Length > 0 && address.IndexOfAny(new[] { ' ', '/', ':' }) < 0;
        }

        public static void Join(string address, ushort port, string name, string password)
        {
            Address = address;
            Port = port;
            PlayerName = name;
            Password = password;
        }

        /// <summary>Start a server beside this game and get ready to join it. Returns what went wrong, or null.</summary>
        public static string Host(string world, string folder, string name, string password)
        {
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName,
                    Arguments = "-world " + world + " -batchmode -nographics -heightWrite server -server" + (CommandLine.Has("-menuPrivate") ? "" : " -public") + " -port " + HostPort
                              + " -worldSave \"" + folder + "\""
                              + " -ownedBy " + System.Diagnostics.Process.GetCurrentProcess().Id
                              + " -logFile \"" + System.IO.Path.Combine(UnityEngine.Application.persistentDataPath, "server.log") + "\"",
                    UseShellExecute = false,
                };
                start.EnvironmentVariables[PasswordVariable] = password;
                Hosted = System.Diagnostics.Process.Start(start);
            }
            catch (System.Exception e) when (e is System.ComponentModel.Win32Exception || e is System.InvalidOperationException || e is System.IO.IOException)
            {
                return e.Message;
            }
            Join("127.0.0.1", HostPort, name, password);
            return null;
        }

        /// <summary>Forget the server; a host closes theirs.</summary>
        public static void Leave()
        {
            Address = null;
            if (Hosted == null) return;
            try { if (!Hosted.HasExited) Hosted.Kill(); }
            catch (System.InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            Hosted.Dispose();
            Hosted = null;
        }

        /// <summary>Addresses this computer has on its own networks, for friends in the same house or on the same VPN.</summary>
        public static string LocalAddresses()
        {
            var found = new System.Collections.Generic.List<string>();
            try
            {
                foreach (System.Net.IPAddress a in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a)) found.Add(a.ToString());
            }
            catch (System.Net.Sockets.SocketException) { }
            return found.Count > 0 ? string.Join(", ", found) : "none found";
        }

        /// <summary>Added each way, so a round trip grows by twice this.</summary>
        public static readonly int DelayMs = CommandLine.Number("-netDelay", 0);
        public static readonly int LossPercent = CommandLine.Number("-netLoss", 0);

        /// <summary>The same at both ends, or messages would be misread. Reliable first, then the one that may lose some.</summary>
        internal static NetworkDriver Open(out NetworkPipeline sure, out NetworkPipeline quick)
        {
            var settings = new NetworkSettings();
            settings.WithNetworkConfigParameters(connectTimeoutMS: 1000, maxConnectAttempts: Hosted != null ? 90 : 20, disconnectTimeoutMS: 10000,
                                                  receiveQueueCapacity: 4096, sendQueueCapacity: 4096);
            settings.WithReliableStageParameters(windowSize: 64);
            // Room is set aside for every connection separately, so this must stay small.
            settings.WithSimulatorStageParameters(maxPacketCount: 200, packetDelayMs: DelayMs, packetDropPercentage: LossPercent,
                                                  randomSeed: (uint)System.Diagnostics.Stopwatch.GetTimestamp() | 1u);
            NetworkDriver driver = NetworkDriver.Create(settings);
            // The acting-out stage adds nothing to a packet, so only the end doing the acting needs it.
            if (DelayMs > 0 || LossPercent > 0)
            {
                sure = driver.CreatePipeline(typeof(ReliableSequencedPipelineStage), typeof(SimulatorPipelineStage));
                quick = driver.CreatePipeline(typeof(UnreliableSequencedPipelineStage), typeof(SimulatorPipelineStage));
            }
            else
            {
                sure = driver.CreatePipeline(typeof(ReliableSequencedPipelineStage));
                quick = driver.CreatePipeline(typeof(UnreliableSequencedPipelineStage));
            }
            settings.Dispose();
            return driver;
        }
    }
}
