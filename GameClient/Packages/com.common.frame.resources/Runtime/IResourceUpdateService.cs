#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Resources
{
    public enum ResourceUpdatePhase
    {
        Idle,
        Check,
        Download,
        Activate,
        Cleanup,
        Complete,
        Failed
    }

    public enum ResourceUpdateErrorCode
    {
        None,
        Disabled,
        ConfigurationInvalid,
        UnsupportedBackend,
        InvalidManifest,
        IncompatibleVersion,
        Network,
        Download,
        ActiveResources,
        Activation,
        CacheCleanup,
        RollbackUnavailable,
        StatePersistence,
        Disposed
    }

    public readonly struct ResourceUpdateProgress
    {
        public static ResourceUpdateProgress Default => new(ResourceUpdatePhase.Idle, 0f, null);

        public ResourceUpdateProgress(
            ResourceUpdatePhase phase,
            float progress,
            ResourceVersionManifest? manifest,
            long downloadedBytes = 0,
            long totalBytes = 0,
            int completedFiles = 0,
            int totalFiles = 0)
        {
            Phase = phase;
            Progress = float.IsNaN(progress) ? 0f : Math.Clamp(progress, 0f, 1f);
            Manifest = manifest;
            DownloadedBytes = Math.Max(0, downloadedBytes);
            TotalBytes = Math.Max(0, totalBytes);
            CompletedFiles = Math.Max(0, completedFiles);
            TotalFiles = Math.Max(0, totalFiles);
        }

        public ResourceUpdatePhase Phase { get; }
        public float Progress { get; }
        public ResourceVersionManifest? Manifest { get; }
        public long DownloadedBytes { get; }
        public long TotalBytes { get; }
        public int CompletedFiles { get; }
        public int TotalFiles { get; }
    }

    public readonly struct ResourceUpdateCheckResult
    {
        public ResourceUpdateCheckResult(bool hasUpdate, ResourceVersionManifest? manifest, long downloadSizeBytes)
        {
            HasUpdate = hasUpdate;
            Manifest = manifest;
            DownloadSizeBytes = Math.Max(0, downloadSizeBytes);
        }

        public bool HasUpdate { get; }
        public ResourceVersionManifest? Manifest { get; }
        public long DownloadSizeBytes { get; }
    }

    public readonly struct ResourceUpdateResult
    {
        public ResourceUpdateResult(ResourceVersionManifest manifest, bool downloaded, bool activated)
        {
            Manifest = manifest;
            Downloaded = downloaded;
            Activated = activated;
        }

        public ResourceVersionManifest Manifest { get; }
        public bool Downloaded { get; }
        public bool Activated { get; }
    }

    public readonly struct ResourceUpdateSnapshot
    {
        public ResourceUpdateSnapshot(
            ResourceUpdatePhase phase,
            ResourceVersionManifest? active,
            ResourceVersionManifest? available,
            ResourceVersionManifest? previous,
            ResourceUpdateProgress progress,
            ResourceUpdateException? error)
        {
            Phase = phase;
            Active = active;
            Available = available;
            Previous = previous;
            Progress = progress;
            Error = error;
        }

        public ResourceUpdatePhase Phase { get; }
        public ResourceVersionManifest? Active { get; }
        public ResourceVersionManifest? Available { get; }
        public ResourceVersionManifest? Previous { get; }
        public ResourceUpdateProgress Progress { get; }
        public ResourceUpdateException? Error { get; }
        public bool CanRollback => Previous != null;
    }

    public interface IResourceUpdateService
    {
        ResourceUpdateSnapshot Snapshot { get; }
        event EventHandler<ResourceUpdateSnapshot>? StateChanged;

        Task InitializeAsync(CancellationToken cancellationToken = default);
        Task<ResourceUpdateCheckResult> CheckForUpdatesAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        Task<ResourceUpdateResult> DownloadAsync(
            ResourceVersionManifest? manifest = null,
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        Task<ResourceUpdateResult> ActivateAsync(
            ResourceVersionManifest? manifest = null,
            CancellationToken cancellationToken = default);
        Task<ResourceUpdateResult> UpdateAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        Task<ResourceUpdateResult> RollbackAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        Task ClearCacheAsync(CancellationToken cancellationToken = default);
    }

    public sealed class ResourceUpdateException : Exception
    {
        public ResourceUpdateException(ResourceUpdateErrorCode code, string message, Exception? innerException = null)
            : base(message, innerException)
        {
            ErrorCode = code;
        }

        public ResourceUpdateErrorCode ErrorCode { get; }
    }

    public sealed class ResourceUpdateInProgressException : InvalidOperationException
    {
        public ResourceUpdateInProgressException()
            : base("Resource content is being updated. Retry the load after activation completes.")
        {
        }
    }
}
