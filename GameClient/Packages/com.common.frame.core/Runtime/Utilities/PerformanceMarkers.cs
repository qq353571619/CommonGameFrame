#nullable enable

using Unity.Profiling;

namespace Frame.Core
{
    public static class PerformanceMarkers
    {
        public static readonly ProfilerMarker KernelBootstrap = new("Frame.Kernel.Bootstrap");
        public static readonly ProfilerMarker KernelShutdown = new("Frame.Kernel.Shutdown");
        public static readonly ProfilerMarker ModuleResolve = new("Frame.Kernel.ModuleResolve");
        public static readonly ProfilerMarker EventPublish = new("Frame.Events.Publish");
        public static readonly ProfilerMarker ResourceLoad = new("Frame.Resources.Load");
        public static readonly ProfilerMarker SceneLoad = new("Frame.Scenes.Load");
        public static readonly ProfilerMarker UiOpen = new("Frame.UI.Open");
        public static readonly ProfilerMarker SaveWrite = new("Frame.Data.Save.Write");
        public static readonly ProfilerMarker SaveRead = new("Frame.Data.Save.Read");
        public static readonly ProfilerMarker NetworkSend = new("Frame.Net.Send");
        public static readonly ProfilerMarker NetworkReceive = new("Frame.Net.Receive");
        public static readonly ProfilerMarker GameplayUpdate = new("Frame.Gameplay.Update");
        public static readonly ProfilerMarker FrameSample = new("Frame.Performance.FrameSample");
        public static readonly ProfilerMarker ReportCapture = new("Frame.Performance.ReportCapture");
        public static readonly ProfilerMarker ReportSave = new("Frame.Performance.ReportSave");
    }
}
