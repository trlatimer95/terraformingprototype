using System.Runtime.InteropServices;

namespace Terraform.Net
{
    /// <summary>Millisecond timings in 0.1 ms buckets up to 250 ms: percentiles without keeping every sample.</summary>
    internal sealed class Histogram
    {
        const float BucketMs = 0.1f;
        readonly int[] _buckets = new int[2500];
        public int Count;
        public double Sum;
        public double Max;

        public void Add(double ms)
        {
            _buckets[System.Math.Min(_buckets.Length - 1, (int)(ms / BucketMs))]++;
            Count++;
            Sum += ms;
            if (ms > Max) Max = ms;
        }

        public double Average { get { return Count == 0 ? 0 : Sum / Count; } }

        public double Percentile(float p)
        {
            if (Count == 0) return 0;
            int target = (int)(Count * p), seen = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                seen += _buckets[i];
                if (seen > target) return (i + 1) * BucketMs;
            }
            return Max;
        }

        public int Over(double ms)
        {
            int n = 0;
            for (int i = System.Math.Min(_buckets.Length - 1, (int)(ms / BucketMs) + 1); i < _buckets.Length; i++) n += _buckets[i];
            return n;
        }

        public void Clear()
        {
            System.Array.Clear(_buckets, 0, _buckets.Length);
            Count = 0;
            Sum = 0;
            Max = 0;
        }
    }

    static class ThisProgram
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN || UNITY_SERVER && PLATFORM_STANDALONE_WIN
        [StructLayout(LayoutKind.Sequential)]
        struct ProcessMemoryCounters
        {
            public uint cb, PageFaultCount;
            public System.UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                                  QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("psapi.dll")]
        static extern bool GetProcessMemoryInfo(System.IntPtr process, out ProcessMemoryCounters counters, uint size);

        [DllImport("kernel32.dll")]
        static extern System.IntPtr GetCurrentProcess();

        internal static float MemoryMb()
        {
            ProcessMemoryCounters counters;
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out counters, (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)))) return 0f;
            return counters.WorkingSetSize.ToUInt64() / (1024f * 1024f);
        }
#else
        internal static float MemoryMb() { return UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / (1024f * 1024f); }
#endif
    }
}
