#nullable enable

using Unity.Profiling;

namespace Frame.Core
{
    /// <summary>
    /// 全局 Profiler 采样标记。集中定义的好处是：命名规范统一、不会出现同名标记互相干扰，
    /// 也方便在 Profiler 里按 "Frame." 前缀一次筛出全框架开销。
    /// </summary>
    /// <remarks>
    /// 使用方式统一为 <c>using var marker = PerformanceMarkers.Xxx.Auto();</c>，
    /// 依靠 using 作用域在方法结束时自动结束采样，异常路径也不会漏掉。
    /// </remarks>
    public static class PerformanceMarkers
    {
        /// <summary>内核启动全流程。</summary>
        public static readonly ProfilerMarker KernelBootstrap = new("Frame.Kernel.Bootstrap");

        /// <summary>内核关闭全流程。</summary>
        public static readonly ProfilerMarker KernelShutdown = new("Frame.Kernel.Shutdown");

        /// <summary>模块图解析与拓扑排序。</summary>
        public static readonly ProfilerMarker ModuleResolve = new("Frame.Kernel.ModuleResolve");

        /// <summary>事件发布。</summary>
        public static readonly ProfilerMarker EventPublish = new("Frame.Events.Publish");

        /// <summary>资源加载。</summary>
        public static readonly ProfilerMarker ResourceLoad = new("Frame.Resources.Load");

        /// <summary>场景加载与切换。</summary>
        public static readonly ProfilerMarker SceneLoad = new("Frame.Scenes.Load");

        /// <summary>UI 面板打开。</summary>
        public static readonly ProfilerMarker UiOpen = new("Frame.UI.Open");

        /// <summary>存档写入（含序列化与磁盘 IO）。</summary>
        public static readonly ProfilerMarker SaveWrite = new("Frame.Data.Save.Write");

        /// <summary>存档读取。</summary>
        public static readonly ProfilerMarker SaveRead = new("Frame.Data.Save.Read");

        /// <summary>网络发包。</summary>
        public static readonly ProfilerMarker NetworkSend = new("Frame.Net.Send");

        /// <summary>网络收包。</summary>
        public static readonly ProfilerMarker NetworkReceive = new("Frame.Net.Receive");

        /// <summary>玩法层更新。</summary>
        public static readonly ProfilerMarker GameplayUpdate = new("Frame.Gameplay.Update");

        /// <summary>帧指标采样。</summary>
        public static readonly ProfilerMarker FrameSample = new("Frame.Performance.FrameSample");

        /// <summary>性能报告采集。</summary>
        public static readonly ProfilerMarker ReportCapture = new("Frame.Performance.ReportCapture");

        /// <summary>性能报告落盘。</summary>
        public static readonly ProfilerMarker ReportSave = new("Frame.Performance.ReportSave");
    }
}
