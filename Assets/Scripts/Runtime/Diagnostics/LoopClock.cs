using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine.LowLevel;

namespace Terraform.Play
{
    /// <summary>Times whole updates: from the first stage after Unity's wait for the next tick to the last stage.</summary>
    struct LoopClockStage { }

    static class LoopClock
    {
        public static readonly Stopwatch Watch = new Stopwatch();

        public static void Wrap(System.Action finish)
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            var stages = new List<PlayerLoopSystem>(loop.subSystemList);

            // TimeUpdate holds the wait, and comes first.
            int start = stages.FindIndex(s => s.type == typeof(UnityEngine.PlayerLoop.TimeUpdate)) + 1;
            stages.Insert(start, new PlayerLoopSystem { type = typeof(LoopClockStage), updateDelegate = () => Watch.Restart() });
            stages.Add(new PlayerLoopSystem { type = typeof(LoopClockStage), updateDelegate = () => finish() });
            loop.subSystemList = stages.ToArray();
            PlayerLoop.SetPlayerLoop(loop);
        }
    }
}
