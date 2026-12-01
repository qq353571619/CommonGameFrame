#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Performance
{
    [Serializable]
    public readonly struct FrameMetrics
    {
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

        public readonly long Frame;
        public readonly float Fps;
        public readonly float FrameMilliseconds;
        public readonly float P50Milliseconds;
        public readonly float P95Milliseconds;
        public readonly long ManagedBytes;
        public readonly long MonoBytes;
        public readonly long AllocationBytesPerMinute;
        public readonly float MainThreadMilliseconds;
        public readonly float RenderThreadMilliseconds;
    }

    [Serializable]
    public sealed class PerformanceSnapshot
    {
        public string CapturedAtUtc = DateTime.UtcNow.ToString("O");
        public string UnityVersion = Application.unityVersion;
        public string ProductName = Application.productName;
        public string Version = Application.version;
        public string DeviceModel = SystemInfo.deviceModel;
        public string OperatingSystem = SystemInfo.operatingSystem;
        public string GraphicsDevice = SystemInfo.graphicsDeviceName;
        public int GraphicsMemoryMegabytes = SystemInfo.graphicsMemorySize;
        public int SystemMemoryMegabytes = SystemInfo.systemMemorySize;
        public int QualityLevel = QualitySettings.GetQualityLevel();
        public int ScreenWidth = Screen.width;
        public int ScreenHeight = Screen.height;
        public FrameMetrics Metrics;
        public string[] Violations = Array.Empty<string>();
    }

    public interface IPerformanceMonitor
    {
        FrameMetrics Current { get; }
        void SetBudget(PerformanceBudget budget);
        PerformanceSnapshot Capture();
    }

    [Serializable]
    public sealed class HotUpdatePerformanceSnapshot
    {
        public string CapturedAtUtc = DateTime.UtcNow.ToString("O");
        public string Version = string.Empty;
        public int BuildNumber;
        public bool Succeeded;
        public bool Degraded;
        public bool UsedBundledFallback;
        public string FailureReason = string.Empty;
        public double DurationMilliseconds;
        public int LoadedAssemblyCount;
        public string[] RejectedModuleIds = Array.Empty<string>();
        public PerformanceSnapshot? Baseline;
        public PerformanceSnapshot? Result;
    }

    public interface IPerformanceReporter
    {
        Task<string> SaveAsync(PerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default);
    }

    public interface IHotUpdatePerformanceReporter : IPerformanceReporter
    {
        Task<string> SaveAsync(HotUpdatePerformanceSnapshot snapshot, string reportName, CancellationToken cancellationToken = default);
    }
}
