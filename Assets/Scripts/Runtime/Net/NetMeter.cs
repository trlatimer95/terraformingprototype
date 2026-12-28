using System.Diagnostics;
using Terraform.Play;

namespace Terraform.Net
{
    /// <summary>Where a server's time goes, from the end of Unity's wait for the next update to the end of the update.</summary>
    sealed class NetMeter
    {
        public enum Part { Receive, Players, Save, Gather, Collision, Digest, Send }

        const float WarmUp = 5f;

        readonly ServerLoad.Histogram _whole = new ServerLoad.Histogram();
        readonly ServerLoad.Histogram[] _parts = new ServerLoad.Histogram[7];
        readonly double[] _now = new double[7];
        double _last, _quietUntil;

        public void Start()
        {
            for (int i = 0; i < _parts.Length; i++) _parts[i] = new ServerLoad.Histogram();
            _quietUntil = UnityEngine.Time.realtimeSinceStartupAsDouble + WarmUp;
            LoopClock.Wrap(Finish);
        }

        public void Mark(Part part)
        {
            double at = LoopClock.Watch.Elapsed.TotalMilliseconds;
            _now[(int)part] = at - _last;
            _last = at;
        }

        void Finish()
        {
            double whole = LoopClock.Watch.Elapsed.TotalMilliseconds;
            _last = 0;
            if (UnityEngine.Time.realtimeSinceStartupAsDouble < _quietUntil) return;
            _whole.Add(whole);
            for (int i = 0; i < _parts.Length; i++) _parts[i].Add(_now[i]);
            if (whole > 16.0)
                UnityEngine.Debug.LogFormat("[SERVER] SLOW update {0:0.0} ms: receive {1:0.0}, players {2:0.0}, save {3:0.0}, gather {4:0.0}, collision {5:0.0}, digest {6:0.0}, send {7:0.0}",
                                            whole, _now[0], _now[1], _now[2], _now[3], _now[4], _now[5], _now[6]);
        }

        public void Report()
        {
            var text = new System.Text.StringBuilder();
            text.AppendFormat("[SERVER] update avg {0:0.00} p99 {1:0.0} max {2:0.0} ms over {3}, {4} over 16 ms |", _whole.Average, _whole.Percentile(0.99f), _whole.Max, _whole.Count, _whole.Over(16));
            for (int i = 0; i < _parts.Length; i++)
                text.AppendFormat(" {0} {1:0.00}/{2:0.0}", ((Part)i).ToString().ToLowerInvariant(), _parts[i].Average, _parts[i].Percentile(0.99f));
            text.AppendFormat(" (avg/p99), slowest save {0:0.0} | ", _parts[(int)Part.Save].Max).Append(ServerLoad.WorkingSetMb().ToString("0")).Append(" MB");
            UnityEngine.Debug.Log(text.ToString());
            _whole.Clear();
            foreach (ServerLoad.Histogram h in _parts) h.Clear();
        }
    }
}
