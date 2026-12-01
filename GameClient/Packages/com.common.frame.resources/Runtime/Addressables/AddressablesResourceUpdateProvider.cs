#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.Exceptions;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityAddressables = UnityEngine.AddressableAssets.Addressables;

namespace Frame.Resources.Addressables
{
    public sealed partial class AddressablesResourceProvider
    {
        private readonly object _updateGate = new();
        private readonly HashSet<Task> _updateOperations = new();
        private readonly HashSet<Task> _pendingDownloads = new();
        private readonly HashSet<Task> _lateOperations = new();
        private readonly SemaphoreSlim _updateOperationGate = new(1, 1);
        private readonly Lazy<Task> _updateDisposeTask;
        private ResourceUpdateConfig _updateConfig = new();
        private AsyncOperationHandle<IResourceLocator>? _preparedCatalogHandle;
        private IResourceLocator? _preparedLocator;
        private ResourceVersionManifest? _preparedManifest;
        private Dictionary<string, string> _preparedRoutes = new(StringComparer.OrdinalIgnoreCase);
        private CatalogState? _initialState;
        private CatalogState? _activeState;
        private CatalogState? _rollbackState;
        private Dictionary<string, string> _activeRoutes = new(StringComparer.OrdinalIgnoreCase);
        private Func<IResourceLocation, string>? _previousIdTransform;
        private Func<IResourceLocation, string>? _installedIdTransform;
        private bool _callbacksInstalled;
        private bool _initialized;
        private int _disposed;

        public AddressablesResourceProvider(string packageName)
        {
            ResourceUpdateStateStore.ValidatePackageName(packageName);
            _packageName = packageName;
            _updateDisposeTask = new Lazy<Task>(DisposeUpdateProviderCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public void Configure(ResourceUpdateConfig config)
        {
            lock (_updateGate)
            {
                if (_initialized)
                    throw new InvalidOperationException("Addressables update configuration cannot change after initialization.");
                _updateConfig = (config ?? throw new ArgumentNullException(nameof(config))).Clone();
            }
        }

        public Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => RestoreCoreAsync(manifest, cancellationToken));
        }

        public Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => PrepareCoreAsync(manifest, progress, cancellationToken));
        }

        public Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => ActivateCoreAsync(manifest, cancellationToken));
        }

        public Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => RollbackCoreAsync(manifest, cancellationToken));
        }

        public Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => ClearCacheCoreAsync(knownManifests, protectedManifests, cancellationToken));
        }

        private async Task RestoreCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingOperationsAsync();
                await PrepareRestoreAfterGateAsync(manifest, cancellationToken);
                await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        private async Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingOperationsAsync();
                await PrepareAfterGateAsync(manifest, progress, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        private async Task PrepareAfterGateAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            EnsureManagedUpdatesSupported();
            ValidateDownloadLimits(manifest);
            DiscardPrepared();
            var catalogPath = await EnsureCatalogFileAsync(manifest, allowDownload: true, cancellationToken);
            var handle = await LoadDetachedCatalogAsync(catalogPath, cancellationToken);
            IResourceLocator locator;
            Dictionary<string, string> routes;
            try
            {
                EnsureSucceeded(handle, "load Addressables catalog");
                locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                UnityAddressables.RemoveResourceLocator(locator);
                routes = BuildRoutes(locator, manifest);
            }
            catch
            {
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                throw;
            }

            lock (_updateGate)
            {
                _preparedCatalogHandle = handle;
                _preparedLocator = locator;
                _preparedRoutes = routes;
            }

            try
            {
                var locations = CreateDownloadLocations(GetDownloadLocations(locator), manifest.ContentPath);
                var sizeOperation = UnityAddressables.GetDownloadSizeAsync(locations);
                long totalBytes;
                try
                {
                    await AsyncUtility.WithCancellation(sizeOperation.Task, cancellationToken);
                    EnsureSucceeded(sizeOperation, "query Addressables download size");
                    totalBytes = sizeOperation.Result;
                    if (totalBytes < 0 || totalBytes > manifest.DownloadSizeBytes || totalBytes > _updateConfig.MaximumDownloadBytes)
                        throw new InvalidDataException("Addressables dependency size exceeds the resource release download limit.");
                }
                finally
                {
                    if (sizeOperation.IsValid())
                        UnityAddressables.Release(sizeOperation);
                }

                progress?.Report(new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 0f, manifest, totalBytes: totalBytes, totalFiles: locations.Count));
                if (locations.Count == 0 || totalBytes == 0)
                {
                    lock (_updateGate)
                        _preparedManifest = manifest;
                    progress?.Report(new ResourceUpdateProgress(
                        ResourceUpdatePhase.Download, 1f, manifest, totalBytes, totalBytes, locations.Count, locations.Count));
                    return;
                }

                var download = UnityAddressables.DownloadDependenciesAsync(locations, autoReleaseHandle: false);
                DownloadStatus finalStatus = default;
                try
                {
                    while (!download.IsDone)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var status = download.GetDownloadStatus();
                        if (status.DownloadedBytes > manifest.DownloadSizeBytes || status.DownloadedBytes > _updateConfig.MaximumDownloadBytes)
                            throw new InvalidDataException("Addressables download exceeded the resource release size limit.");
                        progress?.Report(new ResourceUpdateProgress(
                            ResourceUpdatePhase.Download,
                            status.Percent,
                            manifest,
                            status.DownloadedBytes,
                            status.TotalBytes,
                            completedFiles: 0,
                            totalFiles: locations.Count));
                        await Task.Yield();
                    }
                    EnsureSucceeded(download, "download Addressables dependencies");
                    finalStatus = download.GetDownloadStatus();
                    if (finalStatus.DownloadedBytes < 0 || finalStatus.DownloadedBytes > manifest.DownloadSizeBytes ||
                        finalStatus.DownloadedBytes > _updateConfig.MaximumDownloadBytes ||
                        finalStatus.TotalBytes < 0 || finalStatus.TotalBytes > manifest.DownloadSizeBytes ||
                        finalStatus.TotalBytes > _updateConfig.MaximumDownloadBytes)
                        throw new InvalidDataException("Addressables download exceeded the resource release size limit.");
                }
                catch
                {
                    if (!download.IsDone)
                        TrackPendingDownload(download);
                    throw;
                }
                finally
                {
                    if (download.IsDone && download.IsValid())
                        UnityAddressables.Release(download);
                }

                lock (_updateGate)
                    _preparedManifest = manifest;
                progress?.Report(new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 1f, manifest, finalStatus.TotalBytes, finalStatus.TotalBytes, locations.Count, locations.Count));
            }
            catch
            {
                DiscardPrepared();
                throw;
            }
        }

        private async Task PrepareRestoreAfterGateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            EnsureManagedUpdatesSupported();
            ValidateDownloadLimits(manifest);
            DiscardPrepared();
            var catalogPath = GetCatalogPath(manifest);
            if (!File.Exists(catalogPath))
                throw new FileNotFoundException("Cached Addressables catalog is missing.", catalogPath);
            ReadCatalogBytes(catalogPath, manifest);
            var handle = await LoadDetachedCatalogAsync(catalogPath, cancellationToken);
            IResourceLocator locator;
            Dictionary<string, string> routes;
            try
            {
                EnsureSucceeded(handle, "restore Addressables catalog");
                locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                UnityAddressables.RemoveResourceLocator(locator);
                routes = BuildRoutes(locator, manifest);
            }
            catch
            {
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                throw;
            }

            lock (_updateGate)
            {
                _preparedCatalogHandle = handle;
                _preparedLocator = locator;
                _preparedRoutes = routes;
            }
            try
            {
                var sizeOperation = UnityAddressables.GetDownloadSizeAsync(
                    CreateDownloadLocations(GetDownloadLocations(locator), manifest.ContentPath));
                long missingBytes;
                try
                {
                    await AsyncUtility.WithCancellation(sizeOperation.Task, cancellationToken);
                    EnsureSucceeded(sizeOperation, "query cached Addressables dependencies");
                    missingBytes = sizeOperation.Result;
                }
                finally
                {
                    if (sizeOperation.IsValid())
                        UnityAddressables.Release(sizeOperation);
                }
                if (missingBytes != 0)
                    throw new InvalidOperationException($"Cached Addressables content is incomplete ({missingBytes} bytes missing).");
                lock (_updateGate)
                    _preparedManifest = manifest;
            }
            catch
            {
                DiscardPrepared();
                throw;
            }
        }

        private async Task ActivateCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingOperationsAsync();
                await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        private Task ActivatePreparedAfterGateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IResourceLocator locator;
            AsyncOperationHandle<IResourceLocator> handle;
            Dictionary<string, string> routes;
            lock (_updateGate)
            {
                if (_preparedLocator == null || _preparedManifest == null || _preparedCatalogHandle == null ||
                    !_preparedManifest.SameContent(manifest))
                    throw new InvalidOperationException("The requested Addressables catalog has not been prepared.");
                locator = _preparedLocator;
                handle = _preparedCatalogHandle.Value;
                routes = _preparedRoutes;
            }

            var oldState = CaptureCurrentState();
            var nextState = new CatalogState
            {
                Manifest = manifest,
                Handle = handle,
                Routes = routes,
                Locators = new List<ResourceLocatorInfo> { new(locator, null, null) }
            };
            try
            {
                ApplyCatalogState(nextState);
            }
            catch
            {
                ApplyCatalogState(oldState);
                throw;
            }

            var obsoleteRollback = _rollbackState;
            _rollbackState = oldState;
            ClearPrepared(releaseHandle: false);
            if (obsoleteRollback != null && !ReferenceEquals(obsoleteRollback, oldState))
                ReleaseCatalogState(obsoleteRollback);
            return Task.CompletedTask;
        }

        private async Task RollbackCoreAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                CatalogState? target;
                lock (_updateGate)
                {
                    var current = _activeState;
                    if (current?.Manifest != null && manifest != null && current.Manifest.SameContent(manifest))
                    {
                        DiscardPrepared();
                        return;
                    }
                    target = _rollbackState;
                    if (target == null || target.Manifest != null && manifest != null && !target.Manifest.SameContent(manifest) ||
                        target.Manifest == null && manifest != null || target.Manifest != null && manifest == null)
                        target = null;
                }

                if (target == null)
                {
                    if (manifest == null)
                    {
                        bool initial;
                        lock (_updateGate)
                            initial = _activeState == null || _activeState.Manifest == null;
                        if (initial)
                        {
                            DiscardPrepared();
                            return;
                        }
                        throw new InvalidOperationException("The previous Addressables catalog is unavailable for rollback.");
                    }
                    await PrepareAfterGateAsync(manifest, null, cancellationToken);
                    await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
                    return;
                }

                var currentState = CaptureCurrentState();
                try
                {
                    ApplyCatalogState(target);
                }
                catch
                {
                    ApplyCatalogState(currentState);
                    throw;
                }
                var obsoleteRollback = _rollbackState;
                _rollbackState = currentState;
                DiscardPrepared();
                if (obsoleteRollback != null && !ReferenceEquals(obsoleteRollback, target))
                    ReleaseCatalogState(obsoleteRollback);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        private async Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingOperationsAsync();
                var protectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var manifest in protectedManifests)
                {
                    var cached = await TryLoadCachedCatalogAsync(manifest, cancellationToken);
                    if (cached == null)
                        throw new InvalidOperationException("A protected Addressables catalog is missing; cache cleanup was aborted.");
                    try
                    {
                        foreach (var location in GetDownloadLocations(cached.Value.Locator))
                        {
                            var key = GetCacheKey(location);
                            if (key != null)
                                protectedKeys.Add(key);
                        }
                    }
                    finally
                    {
                        ReleaseDetachedCatalog(cached.Value.Handle, cached.Value.Locator);
                    }
                }

                foreach (var manifest in knownManifests)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (protectedManifests.Any(candidate => candidate.SameContent(manifest)))
                        continue;
                    var cached = await TryLoadCachedCatalogAsync(manifest, cancellationToken);
                    if (cached == null)
                        continue;
                    try
                    {
                        var locations = GetDownloadLocations(cached.Value.Locator)
                            .Where(location => GetCacheKey(location) is { } key && !protectedKeys.Contains(key))
                            .ToList();
                        ClearCachedVersions(locations, cancellationToken);
                    }
                    finally
                    {
                        ReleaseDetachedCatalog(cached.Value.Handle, cached.Value.Locator);
                    }

                    var catalogPath = GetCatalogPath(manifest);
                    if (File.Exists(catalogPath))
                        File.Delete(catalogPath);
                    var directory = Path.GetDirectoryName(catalogPath);
                    if (directory != null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        private async Task<(AsyncOperationHandle<IResourceLocator> Handle, IResourceLocator Locator)?> TryLoadCachedCatalogAsync(
            ResourceVersionManifest manifest,
            CancellationToken cancellationToken)
        {
            ValidateDownloadLimits(manifest);
            var path = GetCatalogPath(manifest);
            if (!File.Exists(path))
                return null;
            ReadCatalogBytes(path, manifest);
            var handle = await LoadDetachedCatalogAsync(path, cancellationToken);
            try
            {
                EnsureSucceeded(handle, "load cached Addressables catalog for cleanup");
                var locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                UnityAddressables.RemoveResourceLocator(locator);
                _ = BuildRoutes(locator, manifest);
                return (handle, locator);
            }
            catch
            {
                ReleaseDetachedCatalog(handle, null);
                throw;
            }
        }

        private async Task<AsyncOperationHandle<IResourceLocator>> LoadDetachedCatalogAsync(
            string catalogPath,
            CancellationToken cancellationToken)
        {
            var handle = UnityAddressables.LoadContentCatalogAsync(ResourceUpdateHttp.FileUrl(catalogPath), autoReleaseHandle: false);
            try
            {
                await AsyncUtility.WithCancellation(handle.Task, cancellationToken);
                EnsureSucceeded(handle, "load Addressables catalog");
                return handle;
            }
            catch
            {
                if (handle.IsValid())
                {
                    if (handle.IsDone)
                    {
                        RemoveDetachedCatalogLocators(catalogPath);
                        UnityAddressables.Release(handle);
                    }
                    else
                    {
                        TrackLateOperation(handle, () =>
                        {
                            RemoveDetachedCatalogLocators(catalogPath);
                            UnityAddressables.Release(handle);
                        });
                    }
                }
                throw;
            }
        }

        private static void RemoveDetachedCatalogLocators(string catalogPath)
        {
            foreach (var locator in UnityAddressables.ResourceLocators.ToArray())
            {
                var info = UnityAddressables.GetLocatorInfo(locator);
                if (info != null && string.Equals(info.CatalogLocation.InternalId, catalogPath, StringComparison.OrdinalIgnoreCase))
                    UnityAddressables.RemoveResourceLocator(locator);
            }
        }

        private static void ClearCachedVersions(
            IReadOnlyList<IResourceLocation> locations,
            CancellationToken cancellationToken)
        {
#if ENABLE_CACHING
            foreach (var location in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (location.Data is not AssetBundleRequestOptions options ||
                    string.IsNullOrEmpty(options.BundleName) || string.IsNullOrEmpty(options.Hash))
                    throw new InvalidDataException("Addressables cache entry does not contain a valid bundle name and hash.");
                if (!Caching.ClearCachedVersion(options.BundleName, Hash128.Parse(options.Hash)))
                    throw new InvalidOperationException(
                        $"Addressables bundle '{options.BundleName}' could not be removed because it is still loaded or unavailable.");
            }
#else
            throw new PlatformNotSupportedException("Addressables cache cleanup is not supported on this platform.");
#endif
        }

        private byte[] ReadCatalogBytes(string path, ResourceVersionManifest manifest)
        {
            var metadata = manifest.Files.FirstOrDefault(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata == null)
                throw new InvalidDataException("Addressables catalog metadata is missing from the resource manifest.");
            var info = new FileInfo(path);
            if (info.Length != metadata.SizeBytes || metadata.SizeBytes > int.MaxValue)
                throw new InvalidDataException("Cached Addressables catalog does not match the persisted resource version.");
            var bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != metadata.SizeBytes ||
                !string.Equals(ResourceVersionManifest.ComputeSha256(bytes), manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Cached Addressables catalog does not match the persisted resource version.");
            return bytes;
        }

        private void ValidateDownloadLimits(ResourceVersionManifest manifest)
        {
            if (manifest.DownloadSizeBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("Addressables release exceeds the configured download size limit.");
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("Addressables catalog exceeds the configured metadata size limit.");
        }

        private async Task<string> EnsureCatalogFileAsync(
            ResourceVersionManifest manifest,
            bool allowDownload,
            CancellationToken cancellationToken)
        {
            var path = GetCatalogPath(manifest);
            if (File.Exists(path))
            {
                try
                {
                    ReadCatalogBytes(path, manifest);
                    return path;
                }
                catch (Exception exception) when (!allowDownload)
                {
                    throw new InvalidDataException("Cached Addressables catalog is invalid.", exception);
                }
                catch (Exception exception) when (allowDownload &&
                    exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                }
            }
            if (!allowDownload)
                throw new FileNotFoundException("Cached Addressables catalog is missing.", path);

            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata.SizeBytes <= 0 || metadata.SizeBytes > int.MaxValue || metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("Addressables catalog size is invalid or exceeds the configured metadata limit.");
            var url = ResourceUpdateHttp.Combine(
                _updateConfig.RemoteContentBaseUrl, manifest.ContentPath, manifest.MetadataFileName);
            var bytes = await ResourceUpdateHttp.GetAsync(
                url,
                _updateConfig.RequestTimeoutSeconds,
                _updateConfig.RetryCount,
                (int)metadata.SizeBytes,
                cancellationToken);
            if (bytes.LongLength != metadata.SizeBytes ||
                !string.Equals(ResourceVersionManifest.ComputeSha256(bytes), manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded Addressables catalog does not match the resource manifest.");

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, bytes);
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            return path;
        }

        private string GetCatalogPath(ResourceVersionManifest manifest)
        {
            if (string.IsNullOrEmpty(manifest.ContentPath) || manifest.ContentPath.Contains('\\') ||
                manifest.ContentPath.Split('/').Any(segment =>
                    string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                    segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                string.IsNullOrWhiteSpace(manifest.MetadataFileName) ||
                manifest.MetadataFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                manifest.MetadataFileName.Contains('/') || manifest.MetadataFileName.Contains('\\') ||
                manifest.MetadataFileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("Addressables catalog path is invalid.");
            var root = Path.GetFullPath(Path.Combine(
                Application.persistentDataPath, "CommonFrame", "ResourceUpdates", "Addressables", _packageName, "Catalogs"));
            var path = Path.GetFullPath(Path.Combine(root, manifest.ContentPath, manifest.MetadataFileName));
            if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Addressables catalog path escapes its cache root.");
            return path;
        }

        private Dictionary<string, string> BuildRoutes(IResourceLocator locator, ResourceVersionManifest manifest)
        {
            var files = new HashSet<string>(manifest.Files.Select(file => file.FileName), StringComparer.OrdinalIgnoreCase);
            var routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var location in GetDownloadLocations(locator))
            {
                var fileName = GetLocationFileName(location.InternalId);
                if (!files.Contains(fileName))
                    throw new InvalidDataException($"Addressables catalog references unlisted resource file '{fileName}'.");
                var key = GetCacheKey(location);
                if (key != null)
                    routes[key] = manifest.ContentPath;
            }
            return routes;
        }

        private static List<IResourceLocation> GetDownloadLocations(IResourceLocator locator)
        {
            var locations = new List<IResourceLocation>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var location in locator.AllLocations)
            {
                if (location.Data is not ILocationSizeData)
                    continue;
                var key = GetCacheKey(location) ?? location.PrimaryKey + "\n" + location.InternalId;
                if (keys.Add(key))
                    locations.Add(location);
            }
            return locations;
        }

        private static List<IResourceLocation> CreateDownloadLocations(
            IEnumerable<IResourceLocation> locations,
            string contentPath)
            => locations.Select(location => CreateDownloadLocation(location, contentPath)).ToList();

        private static IResourceLocation CreateDownloadLocation(IResourceLocation location, string contentPath)
        {
            if (location.Data is not AssetBundleRequestOptions options)
                return location;
            var dependencies = location.Dependencies == null
                ? Array.Empty<IResourceLocation>()
                : location.Dependencies.Select(dependency => CreateDownloadLocation(dependency, contentPath)).ToArray();
            return new ResourceLocationBase(
                location.PrimaryKey,
                location.InternalId,
                location.ProviderId,
                location.ResourceType,
                new ManagedAssetBundleRequestOptions(options, contentPath),
                dependencies);
        }

        private static string? GetCacheKey(IResourceLocation location)
            => location.Data is AssetBundleRequestOptions options && !string.IsNullOrEmpty(options.BundleName)
                ? options.BundleName + "\n" + options.Hash
                : null;

        private static string GetLocationFileName(string internalId)
        {
            var path = internalId.Split('?')[0].Replace('\\', '/');
            var name = path.Substring(path.LastIndexOf('/') + 1);
            return Uri.UnescapeDataString(name);
        }

        private CatalogState CaptureCurrentState()
        {
            lock (_updateGate)
            {
                if (_activeState != null)
                    return _activeState;
                if (_initialState != null)
                    return _initialState;
                return new CatalogState
                {
                    Routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Locators = new List<ResourceLocatorInfo>()
                };
            }
        }

        private void ApplyCatalogState(CatalogState state)
        {
            lock (_updateGate)
            {
                var currentLocators = _activeState?.Locators ?? _initialState?.Locators ?? new List<ResourceLocatorInfo>();
                foreach (var info in currentLocators)
                    UnityAddressables.RemoveResourceLocator(info.Locator);
                foreach (var info in state.Locators)
                {
                    if (!UnityAddressables.ResourceLocators.Contains(info.Locator))
                        UnityAddressables.AddResourceLocator(info.Locator, info.LocalHash, info.CatalogLocation);
                }
                _activeState = state;
                _activeRoutes = state.Routes;
            }
        }

        private static void EnsureManagedUpdatesSupported()
        {
#if UNITY_EDITOR
            // The asset database locator reports no locations and stays ahead of every catalog, so an
            // activated release would never be the one that resolves addresses.
            foreach (var locator in UnityAddressables.ResourceLocators)
            {
                if (locator.GetType().Name == "AddressableAssetSettingsLocator")
                    throw new NotSupportedException(
                        "Managed Addressables content updates require the 'Use Existing Build' play mode script or a player build, not 'Use Asset Database'.");
            }
#endif
        }

        private static List<ResourceLocatorInfo> GetContentLocatorInfos(IResourceLocator? excluded)
        {
            var result = new List<ResourceLocatorInfo>();
            foreach (var locator in UnityAddressables.ResourceLocators.ToArray())
            {
                if (ReferenceEquals(locator, excluded))
                    continue;
                var hasContent = false;
                foreach (var location in locator.AllLocations)
                {
                    if (location.Data is ILocationSizeData)
                    {
                        hasContent = true;
                        break;
                    }
                }
                if (!hasContent)
                    continue;
                var info = UnityAddressables.GetLocatorInfo(locator);
                if (info != null)
                    result.Add(info);
            }
            return result;
        }

        private void DiscardPrepared()
        {
            AsyncOperationHandle<IResourceLocator>? handle;
            lock (_updateGate)
            {
                handle = _preparedCatalogHandle;
                _preparedCatalogHandle = null;
                _preparedLocator = null;
                _preparedManifest = null;
                _preparedRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            if (handle is { } value && value.IsValid())
                UnityAddressables.Release(value);
        }

        private void ClearPrepared(bool releaseHandle)
        {
            AsyncOperationHandle<IResourceLocator>? handle;
            lock (_updateGate)
            {
                handle = _preparedCatalogHandle;
                _preparedCatalogHandle = null;
                _preparedLocator = null;
                _preparedManifest = null;
                _preparedRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            if (releaseHandle && handle is { } value && value.IsValid())
                UnityAddressables.Release(value);
        }

        private static void ReleaseDetachedCatalog(AsyncOperationHandle<IResourceLocator> handle, IResourceLocator? locator)
        {
            if (locator != null)
                UnityAddressables.RemoveResourceLocator(locator);
            if (handle.IsValid())
                UnityAddressables.Release(handle);
        }

        private static void ReleaseCatalogState(CatalogState? state)
        {
            if (state?.Handle is not { } handle || !handle.IsValid())
                return;
            UnityAddressables.Release(handle);
        }

        private void TrackPendingDownload(AsyncOperationHandle download)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_updateGate)
                _pendingDownloads.Add(completion.Task);
            _ = TrackUpdateOperationAsync(ObserveDownloadAsync(download, completion), allowDisposed: true);
        }

        private async Task ObserveDownloadAsync(AsyncOperationHandle handle, TaskCompletionSource<bool> completion)
        {
            try
            {
                await handle.Task;
            }
            catch
            {
            }
            finally
            {
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                lock (_updateGate)
                    _pendingDownloads.Remove(completion.Task);
                completion.TrySetResult(true);
            }
        }

        private void TrackLateOperation(AsyncOperationHandle handle, Action release)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_updateGate)
                _lateOperations.Add(completion.Task);
            _ = ObserveLateOperationAsync(handle, release, completion);
        }

        private async Task ObserveLateOperationAsync(
            AsyncOperationHandle handle,
            Action release,
            TaskCompletionSource<bool> completion)
        {
            try
            {
                await handle.Task;
            }
            catch
            {
            }
            finally
            {
                try
                {
                    release();
                    completion.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    lock (_updateGate)
                        _lateOperations.Remove(completion.Task);
                }
            }
        }

        private async Task WaitForPendingOperationsAsync()
        {
            while (true)
            {
                Task[] pending;
                lock (_updateGate)
                    pending = _pendingDownloads.Concat(_lateOperations).ToArray();
                if (pending.Length == 0)
                    return;
                await Task.WhenAll(pending);
            }
        }

        private Task TrackUpdateOperationAsync(Func<Task> operationFactory)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_updateGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
                _updateOperations.Add(completion.Task);
            }

            Task operation;
            try
            {
                operation = operationFactory();
            }
            catch (Exception exception)
            {
                lock (_updateGate)
                    _updateOperations.Remove(completion.Task);
                completion.TrySetException(exception);
                return completion.Task;
            }
            _ = operation.ContinueWith(completed =>
            {
                lock (_updateGate)
                    _updateOperations.Remove(completion.Task);
                if (completed.IsCanceled)
                    completion.TrySetCanceled();
                else if (completed.IsFaulted)
                    completion.TrySetException(completed.Exception!);
                else
                    completion.TrySetResult(true);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return completion.Task;
        }

        private Task TrackUpdateOperationAsync(Task operation, bool allowDisposed = false)
        {
            lock (_updateGate)
            {
                if (Volatile.Read(ref _disposed) != 0 && !allowDisposed)
                    throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
                _updateOperations.Add(operation);
            }
            _ = operation.ContinueWith(completed =>
            {
                lock (_updateGate)
                    _updateOperations.Remove(operation);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return operation;
        }

        private async Task DisposeUpdateProviderCoreAsync()
        {
            Volatile.Write(ref _disposed, 1);
            while (true)
            {
                Task[] pending;
                lock (_updateGate)
                    pending = _updateOperations.ToArray();
                if (pending.Length == 0)
                    break;
                try
                {
                    await Task.WhenAll(pending);
                }
                catch
                {
                }
            }

            await _updateOperationGate.WaitAsync();
            try
            {
                await WaitForPendingOperationsAsync();
                DiscardPrepared();
                CatalogState? active;
                CatalogState? rollback;
                lock (_updateGate)
                {
                    active = _activeState;
                    rollback = _rollbackState;
                    _activeState = null;
                    _rollbackState = null;
                    if (active != null)
                    {
                        foreach (var info in active.Locators)
                            UnityAddressables.RemoveResourceLocator(info.Locator);
                    }
                    if (_callbacksInstalled && ReferenceEquals(UnityAddressables.InternalIdTransformFunc, _installedIdTransform))
                        UnityAddressables.InternalIdTransformFunc = _previousIdTransform;
                    _callbacksInstalled = false;
                }
                ReleaseCatalogState(active);
                ReleaseCatalogState(rollback);
            }
            finally
            {
                _updateOperationGate.Release();
                _updateOperationGate.Dispose();
            }
        }

        private void ThrowIfUpdateDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
        }

        private string? FindRoute(IResourceLocation location)
        {
            var key = GetCacheKey(location);
            if (key == null)
                return null;
            lock (_updateGate)
            {
                if (_activeRoutes.TryGetValue(key, out var active))
                    return active;
            }
            return null;
        }

        internal void ConfigureUpdateCallbacks()
        {
            lock (_updateGate)
            {
                if (_callbacksInstalled || !_updateConfig.Enabled)
                    return;
                _updateConfig.Validate();
                _previousIdTransform = UnityAddressables.InternalIdTransformFunc;
                var remoteBaseUrl = _updateConfig.RemoteContentBaseUrl.TrimEnd('/');
                _installedIdTransform = location =>
                {
                    var transformed = _previousIdTransform?.Invoke(location) ?? location.InternalId;
                    var contentPath = location.Data is ManagedAssetBundleRequestOptions managed
                        ? managed.ContentPath
                        : FindRoute(location);
                    if (contentPath == null)
                        return transformed;
                    var fileName = GetLocationFileName(transformed);
                    return string.IsNullOrEmpty(fileName)
                        ? transformed
                        : ResourceUpdateHttp.Combine(remoteBaseUrl, contentPath, fileName);
                };
                UnityAddressables.InternalIdTransformFunc = _installedIdTransform;
                _callbacksInstalled = true;
            }
        }

        private sealed class ManagedAssetBundleRequestOptions : AssetBundleRequestOptions
        {
            public string ContentPath { get; }

            public ManagedAssetBundleRequestOptions(AssetBundleRequestOptions options, string contentPath)
                : base(options)
            {
                ContentPath = contentPath;
                ClearOtherCachedVersionsWhenLoaded = false;
            }
        }

        private sealed class CatalogState
        {
            public ResourceVersionManifest? Manifest { get; set; }
            public AsyncOperationHandle<IResourceLocator>? Handle { get; set; }
            public Dictionary<string, string> Routes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public List<ResourceLocatorInfo> Locators { get; set; } = new();
        }
    }
}
