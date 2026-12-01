#nullable enable

using System;

namespace Frame.Performance
{
    /// <summary>
    /// 性能预算配置。定义四项阈值，并据此判断一组帧指标是否越界。
    /// </summary>
    /// <remarks>
    /// 阈值是公开字段而非属性，方便在 Inspector/配置文件中直接填写与序列化。
    /// 判定用 P95 而非平均帧耗时：平均值会被大量流畅帧拉低，掩盖偶发但致命的卡顿；
    /// 95 分位能稳定反映「最差的那一小撮帧」，更接近玩家真实体感。
    /// </remarks>
    [Serializable]
    public sealed class PerformanceBudget
    {
        /// <summary>最低可接受帧率。</summary>
        public float MinimumFps = 50f;

        /// <summary>允许的最大 95 分位帧耗时（毫秒）。</summary>
        public float MaximumP95Milliseconds = 24f;

        /// <summary>允许的最大托管堆占用（MB）。</summary>
        public long MaximumManagedMegabytes = 512;

        /// <summary>允许的最大每分钟托管分配量（MB/min）。</summary>
        public long MaximumAllocationMegabytesPerMinute = 64;

        /// <summary>逐项比对指标与阈值，返回所有越界描述。</summary>
        /// <param name="metrics">待判定的帧指标。</param>
        /// <returns>越界项文本；全部达标时返回空数组。</returns>
        public string[] Evaluate(FrameMetrics metrics)
        {
            // 预分配容量 4：最多四条越界信息，避免逐条扩容。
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

    /// <summary>
    /// 预算越界事件。只在「越界项集合发生变化」时发布，避免每 5 秒刷屏。
    /// </summary>
    public readonly struct PerformanceBudgetExceeded
    {
        /// <summary>构造事件。</summary>
        /// <param name="violations">本次越界的全部描述。</param>
        public PerformanceBudgetExceeded(string[] violations) => Violations = violations;

        /// <summary>越界项描述列表。</summary>
        public string[] Violations { get; }
    }
}
