#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Resources
{
    public sealed class ResourceUpdateService : IResourceUpdateService, IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _operationGate = new(1, 1);
        private readonly ResourceService _resources;
        private readonly IResourceProvider _provider;
        private readonly IResourceUpdateProvider? _updateProvider;
        private readonly ResourceUpdateConfig _config;
        private readonly ResourceUpdateStateStore _stateStore;
        private readonly Lazy<Task> _disposeTask;
        private ResourceUpdateState _state = new();
        private ResourceVersionManifest? _latest;
        private ResourceVersionManifest? _available;
        private readonly Dictionary<string, ResourceVersionManifest> _knownReleases = new(StringComparer.Ordinal);
        private ResourceUpdateSnapshot _snapshot;
        private bool _initialized;
        private int _disposed;

        public ResourceUpdateService(ResourceService resources, IResourceProvider provider, ResourceUpdateConfig? config = null)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            if (!ReferenceEquals(resources.Provider, provider))
                throw new ArgumentException("Resource update service must use the resource service's provider.", nameof(provider));
            _config = (config ?? new ResourceUpdateConfig()).Clone();
            _updateProvider = provider as IResourceUpdateProvider;
            _stateStore = new ResourceUpdateStateStore(provider.Backend, GetPackageName(provider));
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
            _updateProvider?.Configure(_config);
            _snapshot = CreateSnapshot(ResourceUpdatePhase.Idle, ResourceUpdateProgress.Default, null);
        }

        public ResourceUpdateSnapshot Snapshot
        {
            get
            {
                lock (_gate)
                    return _snapshot;
            }
        }

        public event EventHandler<ResourceUpdateSnapshot>? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => RunAsync(() => InitializeCoreAsync(cancellationToken));

        public Task<ResourceUpdateCheckResult> CheckForUpdatesAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => CheckCoreAsync(progress, cancellationToken));

        public Task<ResourceUpdateResult> DownloadAsync(
            ResourceVersionManifest? manifest = null,
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => DownloadCoreAsync(manifest, progress, cancellationToken));

        public Task<ResourceUpdateResult> ActivateAsync(
            ResourceVersionManifest? manifest = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => ActivateCoreAsync(manifest, allowDowngrade: false, cancellationToken));

        public Task<ResourceUpdateResult> UpdateAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => UpdateCoreAsync(progress, cancellationToken));

        public Task<ResourceUpdateResult> RollbackAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => RollbackCoreAsync(progress, cancellationToken));

        public Task ClearCacheAsync(CancellationToken cancellationToken = default)
            => RunAsync(() => ClearCacheCoreAsync(cancellationToken));

        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        private async Task InitializeCoreAsync(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (_config.Enabled)
            {
                try
                {
                    _config.Validate();
                }
                catch (Exception exception)
                {
                    throw new ResourceUpdateException(ResourceUpdateErrorCode.ConfigurationInvalid, exception.Message, exception);
                }
            }
            lock (_gate)
            {
                if (_initialized)
                    return;
            }

            using (var activation = await _resources.BeginActivationAsync(cancellationToken))
            {
                ThrowIfDisposed();
                if (_config.Enabled)
                {
                    _state = LoadValidatedState();
                    var restoreTarget = _state.PendingActivation != null ? _state.Previous : _state.Active;
                    if (_state.PendingActivation != null || restoreTarget != null)
                    {
                        try
                        {
                            if (_updateProvider != null && restoreTarget != null)
                                await _updateProvider.RestoreAsync(restoreTarget.Clone(), cancellationToken);
                            if (_state.PendingActivation != null)
                            {
                                var recoveredState = new ResourceUpdateState { Active = restoreTarget };
                                SaveState(recoveredState);
                                _state = recoveredState;
                            }
                        }
                        catch (Exception exception)
                        {
                            try
                            {
                                if (_updateProvider != null)
                                    await _updateProvider.RollbackAsync(null, CancellationToken.None);
                            }
                            catch (Exception rollbackException)
                            {
                                throw new AggregateException(
                                    "Resource restoration failed and the backend could not return to bundled content.",
                                    exception,
                                    rollbackException);
                            }
                            // A canceled restore says nothing about the release, so its pointer stays for the next start.
                            if (exception is OperationCanceledException)
                            {
                                _state = new ResourceUpdateState();
                                throw;
                            }
                            try
                            {
                                SaveState(new ResourceUpdateState());
                            }
                            catch (Exception persistenceException)
                            {
                                throw new AggregateException(
                                    "Resource restoration failed and its fallback state could not be persisted.",
                                    exception,
                                    persistenceException);
                            }
                            _state = new ResourceUpdateState();
                            Debug.LogWarning($"Could not restore cached resource revision {restoreTarget?.Revision}; using bundled content: {exception.Message}");
                        }
                    }
                }
            }

            lock (_gate)
                _initialized = true;
            SetSnapshot(ResourceUpdatePhase.Idle, ResourceUpdateProgress.Default, null);
            if (_config.Enabled && _config.CheckOnInitialize)
                await CheckCoreAsync(null, cancellationToken);
        }

        private async Task<ResourceUpdateCheckResult> CheckCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            _ = updateProvider;
            cancellationToken.ThrowIfCancellationRequested();
            var checkProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Check, 0f, null);
            Report(progress, checkProgress);
            try
            {
                var json = await ResourceUpdateHttp.GetTextAsync(
                    _config.VersionManifestUrl,
                    _config.RequestTimeoutSeconds,
                    _config.RetryCount,
                    _config.MaximumManifestBytes,
                    cancellationToken);
                var manifest = ResourceVersionManifestReader.Read(
                    json,
                    _provider.Backend,
                    GetPackageName(_provider),
                    ResourceUpdatePlatform.Current,
                    string.Empty,
                    _config.MaximumManifestBytes,
                    !Application.isEditor);
                ResourceVersionManifest? active;
                lock (_gate)
                {
                    active = _state.Active;
                    RememberRelease(manifest);
                }
                var hasUpdate = manifest.IsNewerThan(active);
                lock (_gate)
                {
                    _latest = manifest.Clone();
                    RememberRelease(manifest);
                }
                var completedCheck = new ResourceUpdateProgress(ResourceUpdatePhase.Check, 1f, manifest.Clone());
                SetSnapshot(ResourceUpdatePhase.Complete, completedCheck, null);
                progress?.Report(completedCheck);
                return new ResourceUpdateCheckResult(hasUpdate, manifest.Clone(), manifest.DownloadSizeBytes);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ResourceUpdateException exception)
            {
                Fail(exception.ErrorCode, "Resource version check failed.", exception);
                throw;
            }
            catch (InvalidDataException exception)
            {
                Fail(ResourceUpdateErrorCode.InvalidManifest, "Resource version manifest is invalid.", exception);
                throw;
            }
            catch (Exception exception)
            {
                Fail(ResourceUpdateErrorCode.Network, "Resource version check failed.", exception);
                throw;
            }
        }

        private async Task<ResourceUpdateResult> DownloadCoreAsync(
            ResourceVersionManifest? manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken,
            bool allowDowngrade = false)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var target = ResolveTarget(manifest);
            ValidateTarget(target, allowDowngrade);
            lock (_gate)
                RememberRelease(target);
            var downloadProgress = new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 0f, target, totalBytes: target.DownloadSizeBytes, totalFiles: target.FileCount);
            Report(progress, downloadProgress);
            try
            {
                await updateProvider.PrepareAsync(target.Clone(), CreateProgressProxy(progress), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var completedDownload = new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 1f, target, target.DownloadSizeBytes, target.DownloadSizeBytes, target.FileCount, target.FileCount);
                lock (_gate)
                {
                    _latest = target.Clone();
                    _available = target.Clone();
                }
                Report(progress, completedDownload);
                SetSnapshot(ResourceUpdatePhase.Complete, completedDownload, null);
                return new ResourceUpdateResult(target.Clone(), true, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Fail(ResourceUpdateErrorCode.Download, $"Failed to prepare resource version '{target.Version}' (revision {target.Revision}).", exception);
                throw;
            }
        }

        private async Task<ResourceUpdateResult> ActivateCoreAsync(
            ResourceVersionManifest? manifest,
            bool allowDowngrade,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var target = ResolveTarget(manifest);
            ValidateTarget(target, allowDowngrade);
            lock (_gate)
            {
                if (_state.Active != null && target.SameContent(_state.Active))
                {
                    _latest = target.Clone();
                    _available = target.Clone();
                    return new ResourceUpdateResult(target.Clone(), false, false);
                }
            }
            await updateProvider.PrepareAsync(target.Clone(), null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var activateProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Activate, 0f, target);
            SetSnapshot(ResourceUpdatePhase.Activate, activateProgress, null);

            ResourceUpdateState oldState;
            lock (_gate)
                oldState = _state;
            using var activation = await _resources.BeginActivationAsync(cancellationToken);
            var nextState = new ResourceUpdateState { Active = target, Previous = oldState.Active };
            var pendingState = new ResourceUpdateState
            {
                Active = target,
                Previous = oldState.Active,
                PendingActivation = target
            };
            try
            {
                SaveState(pendingState);
            }
            catch (ResourceUpdateException exception)
            {
                Fail(exception.ErrorCode, "Failed to persist the resource version pointer.", exception);
                throw;
            }

            try
            {
                await updateProvider.ActivateAsync(target.Clone(), cancellationToken);
                SaveState(nextState);
            }
            catch (Exception exception)
            {
                try
                {
                    await updateProvider.RollbackAsync(oldState.Active?.Clone(), CancellationToken.None);
                }
                catch (Exception rollbackException)
                {
                    var aggregate = new AggregateException(
                        "Resource activation failed and the backend could not restore the previous release.",
                        exception,
                        rollbackException);
                    Fail(ResourceUpdateErrorCode.Activation, "Resource activation and backend rollback both failed.", aggregate);
                    throw aggregate;
                }

                try
                {
                    SaveState(oldState);
                }
                catch (Exception restoreException)
                {
                    var aggregate = new AggregateException(
                        "Resource activation failed and its persisted state could not be restored.",
                        exception,
                        restoreException);
                    Fail(ResourceUpdateErrorCode.Activation, "Resource activation state rollback failed.", aggregate);
                    throw aggregate;
                }
                var errorCode = exception is ResourceUpdateException updateException
                    ? updateException.ErrorCode
                    : ResourceUpdateErrorCode.Activation;
                Fail(errorCode, $"Failed to activate resource version '{target.Version}'.", exception);
                throw;
            }

            lock (_gate)
            {
                _state = nextState;
                _latest = target.Clone();
                _available = target.Clone();
                RememberRelease(target);
                if (oldState.Active != null)
                    RememberRelease(oldState.Active);
            }
            var completed = new ResourceUpdateProgress(ResourceUpdatePhase.Activate, 1f, target.Clone());
            SetSnapshot(ResourceUpdatePhase.Complete, completed, null);
            return new ResourceUpdateResult(target.Clone(), true, true);
        }

        private async Task<ResourceUpdateResult> UpdateCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            var check = await CheckCoreAsync(progress, cancellationToken);
            if (!check.HasUpdate || check.Manifest == null)
                return new ResourceUpdateResult((check.Manifest ?? throw new ResourceUpdateException(
                    ResourceUpdateErrorCode.InvalidManifest, "No resource version manifest is available.")).Clone(), false, false);
            var download = await DownloadCoreAsync(check.Manifest, progress, cancellationToken);
            return await ActivateCoreAsync(download.Manifest, allowDowngrade: false, cancellationToken);
        }

        private async Task<ResourceUpdateResult> RollbackCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            ResourceVersionManifest? previous;
            lock (_gate)
                previous = _state.Previous;
            if (previous == null)
                throw new ResourceUpdateException(ResourceUpdateErrorCode.RollbackUnavailable, "No previous resource version is available.");
            await DownloadCoreAsync(previous, progress, cancellationToken, allowDowngrade: true);
            return await ActivateCoreAsync(previous, allowDowngrade: true, cancellationToken);
        }

        private async Task ClearCacheCoreAsync(CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var protectedManifests = new List<ResourceVersionManifest>();
            ResourceVersionManifest[] knownManifests;
            lock (_gate)
            {
                knownManifests = _knownReleases.Values.Select(manifest => manifest.Clone()).ToArray();
                if (_state.Active != null)
                    protectedManifests.Add(_state.Active.Clone());
                if (_state.Previous != null)
                    protectedManifests.Add(_state.Previous.Clone());
                if (_available != null)
                    protectedManifests.Add(_available.Clone());
            }
            using var activation = await _resources.BeginActivationAsync(cancellationToken);
            var cleanupProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Cleanup, 0f, _state.Active);
            SetSnapshot(ResourceUpdatePhase.Cleanup, cleanupProgress, null);
            try
            {
                await updateProvider.ClearCacheAsync(knownManifests, protectedManifests, cancellationToken);
                SetSnapshot(ResourceUpdatePhase.Complete, new ResourceUpdateProgress(ResourceUpdatePhase.Cleanup, 1f, _state.Active), null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Fail(ResourceUpdateErrorCode.CacheCleanup, "Failed to clear unused resource cache.", exception);
                throw;
            }
        }

        private ResourceVersionManifest ResolveTarget(ResourceVersionManifest? manifest)
        {
            lock (_gate)
            {
                if (manifest != null)
                    return manifest.Clone();
                if (_latest != null)
                    return _latest.Clone();
                if (_available != null)
                    return _available.Clone();
                if (_state.Active != null)
                    return _state.Active.Clone();
            }
            throw new ResourceUpdateException(ResourceUpdateErrorCode.InvalidManifest, "Check for updates or provide a resource manifest first.");
        }

        private void ValidateTarget(ResourceVersionManifest target, bool allowDowngrade)
        {
            try
            {
                ResourceVersionManifestReader.Validate(
                    target,
                    _provider.Backend,
                    GetPackageName(_provider),
                    ResourceUpdatePlatform.Current,
                    string.Empty,
                    _config.MaximumManifestBytes,
                    !Application.isEditor);
                if (target.DownloadSizeBytes > _config.MaximumDownloadBytes)
                    throw new ResourceUpdateException(
                        ResourceUpdateErrorCode.Download,
                        $"Resource release '{target.NativeVersion}' exceeds the configured download size limit.");
                lock (_gate)
                {
                    RememberRelease(target);
                    if (!allowDowngrade && _state.Active != null &&
                        !target.SameContent(_state.Active) && !target.IsNewerThan(_state.Active))
                        throw new ResourceUpdateException(
                            ResourceUpdateErrorCode.IncompatibleVersion,
                            "Cannot activate a resource release older than the active release.");
                }
            }
            catch (ResourceUpdateException)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new ResourceUpdateException(ResourceUpdateErrorCode.InvalidManifest, "Resource manifest validation failed.", exception);
            }
        }

        private ResourceUpdateState LoadValidatedState()
        {
            try
            {
                var state = _stateStore.Load();
                if (state.Active != null)
                    ResourceVersionManifestReader.Validate(
                        state.Active, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                if (state.Previous != null)
                    ResourceVersionManifestReader.Validate(
                        state.Previous, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                if (state.PendingActivation != null)
                {
                    ResourceVersionManifestReader.Validate(
                        state.PendingActivation, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                    if (state.Active == null || !state.PendingActivation.SameIdentity(state.Active) ||
                        !state.PendingActivation.SameContent(state.Active))
                        throw new InvalidDataException("Persisted pending activation does not match the active release intent.");
                }
                if (state.Active != null && state.Previous != null && state.Active.SameIdentity(state.Previous) &&
                    !state.Active.SameContent(state.Previous))
                    throw new InvalidDataException("Persisted active and previous releases reuse an identity with different content.");
                RememberRelease(state.Active);
                RememberRelease(state.Previous);
                RememberRelease(state.PendingActivation);
                return state;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Ignoring invalid resource update state at '{_stateStore.StatePath}': {exception.Message}");
                return new ResourceUpdateState();
            }
        }

        private IResourceUpdateProvider GetUpdateProvider()
        {
            ThrowIfDisposed();
            if (!_config.Enabled)
                throw new ResourceUpdateException(ResourceUpdateErrorCode.Disabled, "Resource updates are disabled in ResourceProviderConfig.");
            return _updateProvider ?? throw new ResourceUpdateException(
                ResourceUpdateErrorCode.UnsupportedBackend,
                $"Resource backend '{_provider.Backend}' does not support managed content updates.");
        }

        private Task RunAsync(Func<Task> operation)
            => RunAsync<bool>(async () =>
            {
                await operation();
                return true;
            });

        private Task<T> RunAsync<T>(Func<Task<T>> operation)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.FromException<T>(new ObjectDisposedException(nameof(ResourceUpdateService)));
            return _resources.RunUpdateAsync(async () =>
            {
                ThrowIfDisposed();
                await _operationGate.WaitAsync();
                try
                {
                    ThrowIfDisposed();
                    return await operation();
                }
                finally
                {
                    _operationGate.Release();
                }
            });
        }

        private void Report(IProgress<ResourceUpdateProgress>? progress, ResourceUpdateProgress value)
        {
            var snapshotProgress = CloneProgress(value);
            SetSnapshot(value.Phase, snapshotProgress, null);
            progress?.Report(snapshotProgress);
        }

        private void SaveState(ResourceUpdateState state)
        {
            try
            {
                _stateStore.Save(state);
            }
            catch (Exception exception)
            {
                throw new ResourceUpdateException(
                    ResourceUpdateErrorCode.StatePersistence,
                    "Failed to persist the resource version pointer.",
                    exception);
            }
        }

        private static ResourceUpdateProgress CloneProgress(ResourceUpdateProgress progress)
            => new(
                progress.Phase,
                progress.Progress,
                progress.Manifest?.Clone(),
                progress.DownloadedBytes,
                progress.TotalBytes,
                progress.CompletedFiles,
                progress.TotalFiles);

        private static IProgress<ResourceUpdateProgress>? CreateProgressProxy(IProgress<ResourceUpdateProgress>? progress)
            => progress == null ? null : new CloningProgress(progress);

        private sealed class CloningProgress : IProgress<ResourceUpdateProgress>
        {
            private readonly IProgress<ResourceUpdateProgress> _inner;

            public CloningProgress(IProgress<ResourceUpdateProgress> inner) => _inner = inner;

            public void Report(ResourceUpdateProgress value) => _inner.Report(CloneProgress(value));
        }

        private void Fail(ResourceUpdateErrorCode code, string message, Exception exception)
        {
            var error = exception as ResourceUpdateException ?? new ResourceUpdateException(code, message, exception);
            SetSnapshot(ResourceUpdatePhase.Failed, Snapshot.Progress, error);
        }

        private void SetSnapshot(ResourceUpdatePhase phase, ResourceUpdateProgress progress, ResourceUpdateException? error)
        {
            ResourceUpdateSnapshot snapshot;
            lock (_gate)
            {
                snapshot = CreateSnapshot(phase, progress, error);
                _snapshot = snapshot;
            }
            if (StateChanged == null)
                return;
            try
            {
                StateChanged.Invoke(this, snapshot);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private ResourceUpdateSnapshot CreateSnapshot(
            ResourceUpdatePhase phase,
            ResourceUpdateProgress progress,
            ResourceUpdateException? error)
        {
            lock (_gate)
                return new ResourceUpdateSnapshot(
                phase,
                _state.Active?.Clone(),
                _available?.Clone(),
                _state.Previous?.Clone(),
                CloneProgress(progress),
                error);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ResourceUpdateService));
        }

        private async Task DisposeCoreAsync()
        {
            Volatile.Write(ref _disposed, 1);
            await _operationGate.WaitAsync();
            _operationGate.Release();
            _operationGate.Dispose();
        }

        private void RememberRelease(ResourceVersionManifest? manifest)
        {
            if (manifest == null)
                return;
            var key = ReleaseKey(manifest);
            if (_knownReleases.TryGetValue(key, out var known) && !known.SameContent(manifest))
                throw new InvalidDataException("A resource release reuses an existing version identity with different content.");
            _knownReleases[key] = manifest.Clone();
        }

        private static string ReleaseKey(ResourceVersionManifest manifest)
            => $"{manifest.Version}|{manifest.BuildNumber}|{manifest.Revision}";

        private static string GetPackageName(IResourceProvider provider)
            => provider is IResourceUpdateProvider updateProvider
                ? updateProvider.PackageName
                : ResourceProviderConfig.DefaultPackageName;
    }
}
