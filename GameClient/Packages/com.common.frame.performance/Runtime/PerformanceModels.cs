#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Performance
{
    /// <summary>
    /// 某一帧（或某次采样时刻）的性能指标快照，是监控、预算判定与报告落盘的共同数据模型。
    /// </summary>
    /// <remarks>
    /// 做成不可变结构体：监控器每帧覆盖写入的是自己的字段，读取方拿到的是值拷贝，
    /// 不会出现「读到一半被下一帧改写」的撕裂问题。字段全部为公开只读，便于直接序列化。
    /// </remarks>
    [Serializable]
    public readonly struct FrameMetrics
    {
        /// <summary>构造指标快照。</summary>
        /// <param name="frame">帧序号。</param>
        /// <param name="fps">平滑后的帧率。</param>
        /// <param name="frameMilliseconds">最近一帧耗时（毫秒）。</param>
        /// <param name="p50Milliseconds">采样窗口内帧耗时的 50 分位（毫秒）。</param>
        /// <param name="p95Milliseconds">采样窗口内帧耗时的 95 分位（毫秒）。</param>
        /// <param name="managedBytes">托管堆已用字节数。</param>
        /// <param name="monoBytes">Mono 堆已用字节数。</param>
        /// <param name="allocationBytesPerMinute">折算后的每分钟托管分配量。</param>
        /// <param name="mainThreadMilliseconds">主线程耗时（毫秒）。</param>
        /// <param name="renderThreadMilliseconds">渲染线程耗时（毫秒）。</param>
        public FrameMetrics(long frame, float fps, float frameMilliseconds, float p50Milliseconds, float p95Milliseconds, long managedBytes, long monoBytes, long allocationBytesPerMinute, float mainThreadMilliseconds, float renderThreadMilliseconds)
        {
            Frame = frame;
            Fps = fps;
            FrameMilliseconds = frameMilliseconds;
            P50Milliseconds = p50Milliseconds;
            P95Milliseconds = p95Milliseconds;
            ManagedBytes = managedBytes;
            MonoBytes = monoBytes;
            AllocationBytesPerMinute = allocationBytesPerMinute;
            MainThreadMilliseconds = mainThreadMilliseconds;
            RenderThreadMilliseconds = renderThreadMilliseconds;
        }

        /// <summary>帧序号，自监控器创建起单调递增。</summary>
        public readonly long Frame;

        /// <summary>平滑后的帧率，用指数滑动平均抑制瞬时抖动。</summary>
        public readonly float Fps;

        /// <summary>最近一帧的耗时（毫秒）。</summary>
        public readonly float FrameMilliseconds;

        /// <summary>采样窗口内帧耗时的 50 分位（毫秒），代表「典型帧」。</summary>
        public readonly float P50Milliseconds;

        /// <summary>采样窗口内帧耗时的 95 分位（毫秒），代表「卡顿帧」的下沿。</summary>
        public readonly float P95Milliseconds;

        /// <summary>托管堆已用字节数。</summary>
        public readonly long ManagedBytes;

        /// <summary>Mono 堆已用字节数。</summary>
        public readonly long MonoBytes;

        /// <summary>每分钟托管分配量（字节），用于发现持续的小对象分配。</summary>
        public readonly long AllocationBytesPerMinute;

        /// <summary>主线程耗时（毫秒）。</summary>
        public readonly float MainThreadMilliseconds;

        /// <summary>渲染线程耗时（毫秒）。</summary>
        public readonly float RenderThreadMilliseconds;
    }

    /// <summary>
    /// 可序列化的完整性能快照：在 <see cref="FrameMetrics"/> 之上补充设备、版本与画质等环境信息。
    /// </summary>
    /// <remarks>
    /// 字段用公开字段而非属性，是为了让 <c>JsonUtility</c> 能直接序列化（它不认属性）。
    /// 环境信息在构造时（字段初始化器）抓取，因此一份快照能独立还原「当时是什么机器、什么画质」。
    /// </remarks>
    [Serializable]
    public sealed class PerformanceSnapshot
    {
        /// <summary>采集时刻（UTC，ISO 8601 往返格式）。</summary>
        public string CapturedAtUtc = DateTime.UtcNow.ToString("O");

        /// <summary>Unity 版本。</summary>
        public string UnityVersion = Application.unityVersion;

        /// <summary>产品名。</summary>
        public string ProductName = Application.productName;

        /// <summary>应用版本号。</summary>
        public string Version = Application.version;

        /// <summary>设备型号。</summary>
        public string DeviceModel = SystemInfo.deviceModel;

        /// <summary>操作系统描述。</summary>
        public string OperatingSystem = SystemInfo.operatingSystem;

        /// <summary>显卡名称。</summary>
        public string GraphicsDevice = SystemInfo.graphicsDeviceName;

        /// <summary>显存大小（MB）。</summary>
        public int GraphicsMemoryMegabytes = SystemInfo.graphicsMemorySize;

        /// <summary>系统内存大小（MB）。</summary>
        public int SystemMemoryMegabytes = SystemInfo.systemMemorySize;

        /// <summary>采集时的质量等级下标。</summary>
        public int QualityLevel = QualitySettings.GetQualityLevel();

        /// <summary>采集时的屏幕宽度。</summary>
        public int ScreenWidth = Screen.width;

        /// <summary>采集时的屏幕高度。</summary>
        public int ScreenHeight = Screen.height;

        /// <summary>核心帧指标。</summary>
        public FrameMetrics Metrics;

        /// <summary>本次采集触发的预算越界项；空数组表示全部达标。</summary>
        public string[] Violations = Array.Empty<string>();
    }

    /// <summary>
    /// 性能监控器。提供当前指标、预算设置与快照采集三项能力。
    /// </summary>
    public interface IPerformanceMonitor
    {
        /// <summary>最近的帧指标。每次读取都会构造一个新的值类型实例。</summary>
        FrameMetrics Current { get; }

        /// <summary>替换预算阈值。传 null 视为非法参数。</summary>
        /// <param name="budget">新的预算配置。</param>
        void SetBudget(PerformanceBudget budget);

        /// <summary>抓取一份包含环境信息的完整快照，并顺带计算越界项。</summary>
        /// <returns>性能快照。</returns>
        PerformanceSnapshot Capture();
    }

    /// <summary>
    /// 热更新激活过程的性能记录：把激活前后的快照与结果放在一起，便于对比「热更是否拖慢了启动」。
    /// </summary>
    /// <remarks>
    /// <see cref="Baseline"/> 与 <see cref="Result"/> 可为 null —— 当监控器未接入或激活在采集前就失败时。
    /// 失败信息用字符串保留而不是异常对象，保证可序列化。
    /// </remarks>
    [Serializable]
    public sealed class HotUpdatePerformanceSnapshot
    {
        /// <summary>采集时刻（UTC）。</summary>
        public string CapturedAtUtc = DateTime.UtcNow.ToString("O");

        /// <summary>热更包版本号。</summary>
        public string Version = string.Empty;

        /// <summary>热更包构建号。</summary>
        public int BuildNumber;

        /// <summary>激活是否完全成功。</summary>
        public bool Succeeded;

        /// <summary>是否以降级模式完成（部分模块被拒绝）。</summary>
        public bool Degraded;

        /// <summary>是否回退到了内置包。</summary>
        public bool UsedBundledFallback;

        /// <summary>失败原因；成功时为空字符串。</summary>
        public string FailureReason = string.Empty;

        /// <summary>激活总耗时（毫秒）。</summary>
        public double DurationMilliseconds;

        /// <summary>成功加载的程序集数量。</summary>
        public int LoadedAssemblyCount;

        /// <summary>被拒绝加载的模块 Id 列表。</summary>
        public string[] RejectedModuleIds = Array.Empty<string>();

        /// <summary>激活开始前的性能快照；未接入监控时为 null。</summary>
        public PerformanceSnapshot? Baseline;

        /// <summary>激活结束后的性能快照；未接入监控时为 null。</summary>
        public PerformanceSnapshot? Result;
    }

    /// <summary>性能报告写入器。实现方决定落盘格式与位置。</summary>
    public interface IPerformanceReporter
    {
        /// <summary>保存一份性能快照。</summary>
        /// <param name="snapshot">要保存的快照。</param>
        /// <param name="reportName">报告名前缀，用于生成文件名。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实际写入的文件路径。</returns>
        Task<string> SaveAsync(PerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default);
    }

    /// <summary>支持热更新快照的报告写入器。</summary>
    public interface IHotUpdatePerformanceReporter : IPerformanceReporter
    {
        /// <summary>保存一份热更新性能快照。</summary>
        /// <param name="snapshot">要保存的快照。</param>
        /// <param name="reportName">报告名前缀。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实际写入的文件路径。</returns>
        Task<string> SaveAsync(HotUpdatePerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default);
    }
}
