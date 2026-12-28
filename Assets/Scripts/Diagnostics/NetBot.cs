using System.Collections;
using System.Linq;
using UnityEngine;
using Terraform.Core;
using Terraform.Net;
using Terraform.Play;

namespace Terraform.Diagnostics
{
    /// <summary>
    /// A player with nobody at the keyboard, through the same connection, controls and tools as a person:
    ///
    ///   Terraform.exe -connect 127.0.0.1 -netBot mine|shovel|watch|junk [-netSeconds 40] [-netVein] [-netShots FOLDER]
    ///
    /// mine digs a ramp and follows it down; shovel works the ground around where it stands and follows
    /// anyone it can see into their mine at the end; watch only looks. Exits 0 when the ground matched
    /// the server's at every check, 1 when not.
    /// </summary>
    public sealed class NetBot : MonoBehaviour
    {
        string _kind, _shots;
        int _seconds;
        DiggableTerrain _scene;
        MoveCommand _keys;
        System.Random _random;
        int _clicks;
        float _walked, _lowest = float.MaxValue, _highest = float.MinValue;
        Vector3 _last;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            string kind = CommandLine.Text("-netBot", null);
            if (kind == null || !NetMode.Client && !CommandLine.Has("-menu")) return;
            var bot = new GameObject("NetBot").AddComponent<NetBot>();
            bot._kind = kind;
            DontDestroyOnLoad(bot.gameObject);          // the start screen loads the scene again
            bot._seconds = CommandLine.Number("-netSeconds", 40);
            bot._shots = CommandLine.Text("-netShots", null);
        }

        IEnumerator Start()
        {
            Application.targetFrameRate = CommandLine.Number("-netFps", 90);
            QualitySettings.vSyncCount = 0;
            while (_scene == null || NetClient.Of(_scene) == null) { _scene = FindFirstObjectByType<DiggableTerrain>(); yield return null; }
            NetClient net = NetClient.Of(_scene);
            FirstPersonController me = _scene.Rig.Player;
            me.Script = () => _keys;

            float asked = Time.realtimeSinceStartup;
            while (!net.Joined && net.Problem == null) yield return null;
            if (net.Problem != null) { Finish(net, 2); yield break; }
            Debug.LogFormat("[BOT] player {0} ({1}) in after {2:0.0} s", net.Id, _kind, Time.realtimeSinceStartup - asked);
            _random = new System.Random(net.Id);
            yield return new WaitForSeconds(1f);

            if (CommandLine.Has("-netVein")) { net.AskNextVein(); yield return new WaitForSeconds(2f); }

            // A hostile player: the server must drop us and carry on with everyone else.
            if (_kind == "junk")
            {
                var junk = new byte[60];
                for (int i = 0; i < 50 && net.Problem == null; i++) { _random.NextBytes(junk); net.SendRaw(junk); yield return new WaitForSeconds(0.1f); }
                Finish(net, net.Problem != null ? 0 : 1);
                yield break;
            }

            float end = Time.realtimeSinceStartup + _seconds;
            if (_kind == "mine") yield return Mine(me, end);
            else if (_kind == "shovel") yield return Shovel(me, net, end);
            else yield return Watch(me, net, end);

            // The control: claim to be somewhere the server never put us. It must pull us back.
            if (CommandLine.Has("-netCheat"))
            {
                _keys = new MoveCommand();
                yield return new WaitForSeconds(1f);
                int before = net.Corrections;
                Vector3 honest = me.Body.Feet;
                me.Body.Teleport(honest + Vector3.up * 3f);
                yield return new WaitForSeconds(1f);
                Debug.LogFormat("[BOT] moved ourselves 3 m: {0} corrections, now {1:0.00} m from where we were", net.Corrections - before, Vector3.Distance(honest, me.Body.Feet));
            }

            // Let the last answers and at least one more check arrive.
            _keys = new MoveCommand();
            int checks = net.Checks;
            float limit = Time.realtimeSinceStartup + 15f;
            while ((net.Unanswered > 0 || net.Checks < checks + 2) && net.Problem == null && Time.realtimeSinceStartup < limit) yield return null;
            Shot("end");
            yield return new WaitForSeconds(1f);
            Finish(net, net.Problem == null && net.Differences == 0 && net.Checks > 1 && net.Unanswered == 0 ? 0 : 1);
        }

        void Update()
        {
            if (_scene == null || NetClient.Of(_scene) == null || !NetClient.Of(_scene).Joined) return;
            Vector3 feet = _scene.Rig.Player.Body.Feet;
            if (_last != Vector3.zero) _walked += Vector3.Distance(feet, _last);
            _last = feet;
            _lowest = Mathf.Min(_lowest, feet.y);
            _highest = Mathf.Max(_highest, feet.y);
        }

        IEnumerator Mine(FirstPersonController me, float end)
        {
            _scene.Tool.SetJob(TerraformTool.Job.Mine);
            // Into the hill, where there is something to dig.
            float heading = me.Yaw, best = float.MinValue;
            for (int a = 0; a < 360; a += 15)
            {
                Vector3 at = me.Body.Feet + Quaternion.Euler(0f, a, 0f) * Vector3.forward * 12f;
                float up = _scene.World.GroundMetresAt(at.x, at.z);
                if (up > best) { best = up; heading = a; }
            }
            float[] pitches = { 55f, 35f, 15f, -5f };
            for (int i = 0; Time.realtimeSinceStartup < end; i++)
            {
                Vector3 along = Quaternion.Euler(pitches[i % pitches.Length], heading, 0f) * Vector3.forward;
                me.LookAt(_scene.Rig.Head.position + along * 5f);
                yield return null;
                _scene.Tool.Click(-1);
                _clicks++;
                _keys = new MoveCommand { Z = (sbyte)(i % 4 == 3 ? 1 : 0) };
                yield return new WaitForSeconds(0.25f);
                if (i % 40 == 39) Shot("mine" + i);
            }
        }

        IEnumerator Shovel(FirstPersonController me, NetClient net, float end)
        {
            Vector3 home = me.Body.Feet;
            _scene.Tool.BrushIndex = 2;
            for (int i = 0; Time.realtimeSinceStartup < end - 8f; i++)
            {
                _scene.Tool.SetSurfaceTool(i % 20 < 12 ? TerraformTool.SurfaceTool.Sculpt : TerraformTool.SurfaceTool.Level);
                Vector3 spot = home + new Vector3(Range(-5f, 5f), 0f, Range(-5f, 5f));
                if (CommandLine.Has("-netClash")) spot = home + new Vector3(Range(-2f, 2f), 0f, 2f + Range(-1f, 1f));   // everyone on one patch
                spot.y = _scene.World.GroundMetresAt(spot.x, spot.z);
                me.LookAt(spot);
                yield return null;
                _scene.Tool.Click(i % 7 == 0 ? 1 : -1);
                _clicks++;
                bool walk = i % 3 == 0;
                _keys = new MoveCommand { Z = (sbyte)(walk ? 1 : 0), Jump = i % 11 == 0, Sprint = i % 5 == 0 };
                yield return new WaitForSeconds(CommandLine.Has("-netClash") ? 0.15f : 0.3f);
                if (i % 40 == 20) { yield return Look(me, net); Shot("shovel" + i); }
            }
            yield return Watch(me, net, end);
        }

        /// <summary>Walk to somebody and look at them.</summary>
        IEnumerator Watch(FirstPersonController me, NetClient net, float end)
        {
            for (int i = 0; Time.realtimeSinceStartup < end; i++)
            {
                OtherPlayer other = net.Others.FirstOrDefault();
                if (other != null)
                {
                    Vector3 to = other.Feet + Vector3.up;
                    me.LookAt(to);
                    float far = new Vector2(to.x - me.Body.Feet.x, to.z - me.Body.Feet.z).magnitude;
                    _keys = new MoveCommand { Z = (sbyte)(far > 3.5f ? 1 : 0), Sprint = far > 15f };
                }
                yield return null;
                if (i % 400 == 200) Shot("watch" + i);
            }
        }

        IEnumerator Look(FirstPersonController me, NetClient net)
        {
            OtherPlayer other = net.Others.FirstOrDefault();
            _keys = new MoveCommand();
            if (other != null) me.LookAt(other.Feet + Vector3.up);
            yield return new WaitForSeconds(0.3f);
        }

        float Range(float a, float b) { return a + (float)_random.NextDouble() * (b - a); }

        void Shot(string name)
        {
            if (_shots == null || SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) return;
            System.IO.Directory.CreateDirectory(_shots);
            StartCoroutine(Take(System.IO.Path.Combine(_shots, _kind + "_" + name + ".png")));
        }

        internal static IEnumerator Take(string path)
        {
            yield return new WaitForEndOfFrame();
            var shot = new Texture2D(Screen.width, Screen.height, TextureFormat.RGBA32, false);
            shot.ReadPixels(new Rect(0f, 0f, Screen.width, Screen.height), 0, 0);
            shot.Apply();
            System.IO.File.WriteAllBytes(path, Terraform.View.Png.Encode(shot));
            Destroy(shot);
        }

        void Finish(NetClient net, int code)
        {
            var ms = net.ClickMs.OrderBy(v => v).ToList();
            Debug.LogFormat("[BOT] player {0} ({1}): {2} | {3} clicks, {4} applied, {5} refused, {6} unanswered | click to answer {7:0} ms typical, {8:0} ms for 95 in 100 | "
                            + "ground checked {9} times, {10} differences | position corrected {11} times, worst {12:0.00} m | {13:0} KB down, {14:0} KB up in all | pack {15} | {16} others | shovels shown at once {17}, wrong {18}, waited {19}",
                            net.Id, _kind, net.Problem ?? "fine", _clicks, net.Applied, net.Refused, net.Unanswered,
                            ms.Count > 0 ? ms[ms.Count / 2] : 0f, ms.Count > 0 ? ms[(int)(ms.Count * 0.95f)] : 0f,
                            net.Checks, net.Differences, net.Corrections, net.WorstCorrection, net.BytesIn / 1024f, net.BytesOut / 1024f, _scene.Tool.Pack, net.Others.Count(), net.Guesses.Right + net.Guesses.Wrong, net.Guesses.Wrong, net.Guesses.NotGuessed);
            Debug.LogFormat("[BOT] player {0} travelled {1:0.0} m, between {2:0.0} and {3:0.0} m high, ended at {4}", net.Id, _walked, _lowest, _highest, _last.ToString("0.000"));
            Application.Quit(code);
        }
    }
}
