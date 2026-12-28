using System.Collections;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using UnityEngine;
using Terraform.Core;
using UnityEngine.SceneManagement;
using Terraform.Net;
using Terraform.Save;

namespace Terraform.Play
{
    /// <summary>
    /// What a built game shows when it is simply opened: host, join, or play alone. A game started with any
    /// options of its own (tests, servers, the editor's menu) skips it, and so does Play in the editor.
    /// Choosing loads the scene again, this time for real.
    /// </summary>
    public sealed class StartScreen : MonoBehaviour
    {
        const string Map = "gaia4k";

        static bool _chosen;
        static string _hostPassword;

        /// <summary>This game was opened from here, so leaving a server can come back here.</summary>
        public static bool Used { get; private set; }

        public static bool Needed
        {
            get
            {
                if (_chosen || Application.isEditor || Application.isBatchMode) return false;
                if (CommandLine.Has("-menu")) return true;
                return !System.Environment.GetCommandLineArgs().Skip(1).Any(a => a.StartsWith("-") && !a.StartsWith("-screen-") && a != "-logFile");
            }
        }

        string _name, _address, _password = "", _said, _busy;
        static string _problem;

        // Every saved world, then a new one: the last entry is a name nothing uses yet.
        System.Collections.Generic.List<string> _worlds;
        string[] _played;
        int _world;
        bool _joining;
        GUIStyle _title, _middle, _label, _field, _button, _small;

        void Start()
        {
            Used = true;
            NetClient.HowToLeave = "Press Esc to go back";
            Look.Begin();
            Application.runInBackground = true;     // or clicking away while it loads would hold it there
            _name = PlayerPrefs.GetString("name", "");
            _address = PlayerPrefs.GetString("address", "");
            _said = _problem;
            _problem = null;
            ListWorlds();
            if (_hostPassword == null) _hostPassword = JoinCheck.NewPassword();
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;

            var cam = new GameObject("Start camera").AddComponent<Camera>();
            cam.transform.SetParent(transform, false);
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.12f, 0.15f, 0.13f);
            cam.cullingMask = 0;

            StartCoroutine(Scripted());
        }

        void ListWorlds()
        {
            _worlds = Worlds.All();
            _played = _worlds.Select(w => "last played " + Worlds.Played(w).ToString("d MMM, HH:mm")).Concat(new[] { "a new world, with its own ore" }).ToArray();
            _worlds.Add(Worlds.NewName());
            _world = Mathf.Max(0, _worlds.IndexOf(PlayerPrefs.GetString("world", "")));
        }

        /// <summary>For tests, with nobody to press the buttons: -menuWorld NAME chooses the world. -menu -menuDo host|join|alone -menuName N -menuAddress A -menuPassword P. -menuPrivate hosts for this computer only.</summary>
        IEnumerator Scripted()
        {
            string what = _scriptedOnce ? null : CommandLine.Text("-menuDo", null);
            if (what == null) yield break;
            _scriptedOnce = true;
            _name = CommandLine.Text("-menuName", "");
            _address = CommandLine.Text("-menuAddress", "");
            _password = CommandLine.Text("-menuPassword", "");
            if (what == "host" && _password != "") _hostPassword = _password;
            string world = CommandLine.Text("-menuWorld", null);
            if (world != null) { _worlds.Insert(0, world); _played = new[] { "" }.Concat(_played).ToArray(); _world = 0; }
            yield return new WaitForSeconds(2f);
            if (CommandLine.Has("-menuShot")) yield return Diagnostics.NetBot.Take(CommandLine.Text("-menuShot", null));
            if (what == "host") Host(); else if (what == "join") Join(); else if (what == "alone") Alone();
        }

        static bool _scriptedOnce;

        void OnGUI()
        {
            Styles();
            float w = 460f, h = 720f;
            GUILayout.BeginArea(new Rect((Screen.width - w) * 0.5f, Mathf.Max(8f, (Screen.height - h) * 0.5f), w, h));
            GUILayout.Label("Terraform", _title);
            if (_busy != null)
            {
                GUILayout.Space(60f);
                GUILayout.Label(_busy, _label);
                GUILayout.EndArea();
                return;
            }

            Row("Your name", ref _name, JoinCheck.LongestName);
            GUILayout.Space(16f);

            GUILayout.Label("<b>Join a friend</b>", _label);
            Row("Address", ref _address, 100);
            Row("Password", ref _password, 40);
            if (GUILayout.Button("Join", _button, GUILayout.Height(36f))) Join();
            GUILayout.Space(16f);

            GUILayout.Label("<b>Your worlds</b>", _label);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("<", _button, GUILayout.Width(40f), GUILayout.Height(32f))) _world = (_world + _worlds.Count - 1) % _worlds.Count;
            GUILayout.Label("<b>" + _worlds[_world] + "</b>\n<size=12>" + _played[_world] + "</size>", _middle, GUILayout.Height(38f));
            if (GUILayout.Button(">", _button, GUILayout.Width(40f), GUILayout.Height(32f))) _world = (_world + 1) % _worlds.Count;
            GUILayout.EndHorizontal();
            GUILayout.Space(4f);
            if (GUILayout.Button("Play alone", _button, GUILayout.Height(36f))) Alone();
            GUILayout.Space(8f);
            Row("Password", ref _hostPassword, 40);
            if (GUILayout.Button("Host for friends", _button, GUILayout.Height(36f))) Host();
            GUILayout.Label("The world is saved as you play, and closes when you do. Keep the same name: what you carry is saved under it.", _small);
            GUILayout.Space(16f);

            GUILayout.BeginHorizontal();
            GUILayout.Label("Graphics", _label, GUILayout.Width(110f));
            int look = GUILayout.Toolbar(Look.Chosen, Look.Names, _button, GUILayout.Height(30f));
            GUILayout.EndHorizontal();
            if (look != Look.Chosen) Look.Choose(look, !Look.Safe);
            GUILayout.Space(8f);

            if (GUILayout.Button("Quit", _button, GUILayout.Height(30f))) Application.Quit();
            if (_said != null) GUILayout.Label("<b>" + _said + "</b>", _label);
            GUILayout.EndArea();
        }

        void Row(string label, ref string value, int longest)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _label, GUILayout.Width(110f));
            value = GUILayout.TextField(value ?? "", longest, _field, GUILayout.Height(28f));
            GUILayout.EndHorizontal();
        }

        void Alone()
        {
            NetMode.Alone(_name);
            Demo.SaveFolder = Worlds.Folder(_worlds[_world]);
            Go("Loading the world...");
        }

        void Join()
        {
            _joining = true;
            string address;
            ushort port;
            if (!NetMode.SplitAddress(_address, out address, out port)) { _joining = false; _said = "Type the address your friend gave you."; return; }
            if (!_scriptedOnce) PlayerPrefs.SetString("address", _address.Trim());
            NetMode.Join(address, port, _name, _password.Trim());
            Go("Loading the world, then joining " + address + "...");
        }

        void Host()
        {
            string password = (_hostPassword ?? "").Trim();
            if (password.Length < 6) { _said = "Use a password of 6 or more characters."; return; }
            if (!Free(NetMode.HostPort)) { _said = "A server is already running on this computer (port " + NetMode.HostPort + "). Close it first."; return; }
            string problem = NetMode.Host(Map, Worlds.Folder(_worlds[_world]), _name, password);
            if (problem != null) { _said = "The server would not start: " + problem; return; }
            Go("Starting your server and loading the world...");
        }

        /// <summary>Windows would let a second server share the port, and the host could then join the wrong one.</summary>
        static bool Free(int port)
        {
            foreach (IPAddress a in new[] { IPAddress.Loopback, IPAddress.Any })
                try
                {
                    using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                    {
                        s.ExclusiveAddressUse = true;
                        s.Bind(new IPEndPoint(a, port));
                    }
                }
                catch (SocketException) { return false; }
            return true;
        }

        void Go(string busy)
        {
            if (!_scriptedOnce)
            {
                PlayerPrefs.SetString("name", (_name ?? "").Trim());
                PlayerPrefs.Save();
            }
            NetMode.World = Map;
            if (_worlds != null && !_joining && !_scriptedOnce) PlayerPrefs.SetString("world", _worlds[_world]);
            _busy = busy;
            _chosen = true;
            StartCoroutine(Load());
        }

        static IEnumerator Load()
        {
            yield return null;      // let the message show: loading holds the screen still
            yield return null;
            SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
        }

        /// <summary>Leave whatever is being played. A host's server closes with them.</summary>
        public static void Back(string problem = null)
        {
            _problem = problem;
            NetMode.Leave();
            Demo.SaveFolder = null;
            _chosen = false;
            SceneManager.LoadScene(SceneManager.GetActiveScene().buildIndex);
        }

        void Styles()
        {
            if (_title != null) return;
            _title = new GUIStyle(GUI.skin.label) { fontSize = 34, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _label = new GUIStyle(GUI.skin.label) { fontSize = 16, richText = true, wordWrap = true };
            _middle = new GUIStyle(_label) { alignment = TextAnchor.MiddleCenter };
            _small = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true };
            _field = new GUIStyle(GUI.skin.textField) { fontSize = 16, alignment = TextAnchor.MiddleLeft };
            _button = new GUIStyle(GUI.skin.button) { fontSize = 16 };
        }
    }
}
