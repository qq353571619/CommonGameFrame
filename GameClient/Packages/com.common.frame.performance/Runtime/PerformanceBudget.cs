#nullable enable

using System;

namespace Frame.Performance
{
    [Serializable]
    public sealed class PerformanceBudget
    {
        public float MinimumFps = 50f;
        public float MaximumP95Milliseconds = 24f;
        public long MaximumManagedMegabytes = 512;
        public long MaximumAllocationMegabytesPerMinute = 64;

        public string[] Evaluate(FrameMetrics metrics)
        {
            var violations = new System.Collections.Generic.List<string>(4);
            if (metrics.Fps < MinimumFps)
                violations.Add($"FPS {metrics.Fps:F1} < {MinimumFps:F1}");
            if (metrics.P95Milliseconds > MaximumP95Milliseconds)
                violations.Add($"P95 {metrics.P95Milliseconds:F2}ms > {MaximumP95Milliseconds:F2}ms");
            if (metrics.ManagedBytes > MaximumManagedMegabytes * 1024 * 1024)
                violations.Add($"Managed {metrics.ManagedBytes / 1048576f:F1}MB > {MaximumManagedMegabytes}MB");
            if (metrics.AllocationBytesPerMinute > MaximumAllocationMegabytesPerMinute * 1024 * 1024)
                violations.Add($"Alloc {metrics.AllocationBytesPerMinute / 1048576f:F1}MB/min > {MaximumAllocationMegabytesPerMinute}MB/min");
            return violations.ToArray();
        }
    }

    public readonly struct PerformanceBudgetExceeded
    {
        public PerformanceBudgetExceeded(string[] violations) => Violations = violations;
        public string[] Violations { get; }
    }
}
