using System.Collections;
using UnityEngine;
using Terraform.Core;
using Terraform.Net;

namespace Terraform.Play
{
    /// <summary>
    /// How hard a built game works the graphics card: chosen on the start screen and remembered. The frame
    /// rate is always limited, because an unlimited one runs any card flat out, however simple the picture.
    /// </summary>
    public sealed class Look : MonoBehaviour
    {
        public const int MostFrames = 60;
        public static readonly string[] Names = { "Low", "Medium", "High" };
        static readonly string[] Levels = { "Low", "High", "Ultra" };
        static readonly float[] Trees = { 600f, 1500f, 3000f };

        public static int Chosen { get; private set; } = -1;

        /// <summary>Started from the safe mode file: least work, whatever was chosen before.</summary>
        public static bool Safe { get { return CommandLine.Has("-safe"); } }

        /// <summary>How far trees are drawn. No limit of its own until something was chosen.</summary>
        public static float TreeDistance { get { return Chosen < 0 ? float.MaxValue : Trees[Chosen]; } }

        /// <summary>What was chosen last time, or a guess from the card's memory the first time.</summary>
        public static void Begin()
        {
            if (Chosen >= 0) return;
            int memory = SystemInfo.graphicsMemorySize;
            int guess = memory < 4500 ? 0 : memory < 7000 ? 1 : 2;
            int asked = System.Array.FindIndex(Names, n => string.Equals(n, CommandLine.Text("-graphics", ""), System.StringComparison.OrdinalIgnoreCase));
            Choose(Safe ? 0 : asked >= 0 ? asked : Mathf.Clamp(PlayerPrefs.GetInt("graphics", guess), 0, 2), false);
            if (CommandLine.Has("-measureLook")) DontDestroyOnLoad(new GameObject("Look").AddComponent<Look>().gameObject);
        }

        public static void Choose(int look, bool remember)
        {
            Chosen = look;
            int level = System.Array.IndexOf(QualitySettings.names, Levels[look]);
            if (level >= 0) QualitySettings.SetQualityLevel(level, true);
            QualitySettings.vSyncCount = 0;         // the levels turn it on, and it would replace the limit
            Application.targetFrameRate = MostFrames;
            if (remember) { PlayerPrefs.SetInt("graphics", look); PlayerPrefs.Save(); }
            Debug.LogFormat("[LOOK] {0}, {1} frames at most, {2} with {3} MB, {4}", Names[look], MostFrames,
                            SystemInfo.graphicsDeviceName, SystemInfo.graphicsMemorySize, SystemInfo.graphicsDeviceType);
        }

        /// <summary>For tests: how fast it goes with no limit, then with it, once the world is up.</summary>
        IEnumerator Start()
        {
            while (FindFirstObjectByType<PlayerRig>() == null) yield return null;
            yield return new WaitForSecondsRealtime(6f);
            foreach (int limit in new[] { -1, MostFrames })
            {
                Application.targetFrameRate = limit;
                yield return new WaitForSecondsRealtime(1f);
                int first = Time.frameCount;
                float from = Time.realtimeSinceStartup;
                yield return new WaitForSecondsRealtime(6f);
                Debug.LogFormat("[LOOK] {0} limit {1}: {2:0} fps", Names[Chosen], limit, (Time.frameCount - first) / (Time.realtimeSinceStartup - from));
            }
            if (CommandLine.Has("-measureShot")) yield return Diagnostics.NetBot.Take(CommandLine.Text("-measureShot", null));
            yield return new WaitForSecondsRealtime(4f);
            Application.Quit();
        }
    }
}
