#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.Networking;
using YooAsset;

namespace Frame.Resources.YooAsset
{
    public sealed partial class YooAssetResourceProvider
    {
        private ResourceUpdateConfig _updateConfig = new();
        private readonly SemaphoreSlim _updateOperationGate = new(1, 1);
        private string _builtinRoot = string.Empty;
        private string _sandboxRoot = string.Empty;
        private string? _initialVersion;
        private ResourceVersionManifest? _preparedManifest;
        private ResourceVersionManifest? _activeManifest;
        private Dictionary<string, string> _remoteFilePaths = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string> _remoteFileHashes = new(StringComparer.OrdinalIgnoreCase);

        public void Configure(ResourceUpdateConfig config)
        {
            lock (_cleanupGate)
            {
                if (_package != null)
                    throw new InvalidOperationException("YooAsset update configuration cannot change after initialization.");
                _updateConfig = (config ?? throw new ArgumentNullException(nameof(config))).Clone();
            }
        }

        public Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => RestoreCoreAsync(snapshot, token), cancellationToken);
        }

        public Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => PrepareCoreAsync(snapshot, progress, token), cancellationToken);
        }

        public Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => ActivateCoreAsync(snapshot, token), cancellationToken);
        }

        public Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest?.Clone();
            return RunUpdateOperationAsync(token => RollbackCoreAsync(snapshot, token), cancellationToken);
        }

        public Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            var known = knownManifests.Select(manifest => manifest.Clone()).ToArray();
            var protectedReleases = protectedManifests.Select(manifest => manifest.Clone()).ToArray();
            return RunUpdateOperationAsync(
                token => ClearCacheCoreAsync(known, protectedReleases, token),
                cancellationToken);
        }

        private async Task RestoreCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var package = GetInitializedPackage();
            ValidateDownloadLimits(manifest);
            RegisterRemoteFiles(manifest);
            if (package.GetPackageVersion() == manifest.NativeVersion)
            {
                VerifyManifestHash(manifest);
                lock (_cleanupGate)
                {
                    _preparedManifest = manifest;
                    _activeManifest = manifest;
                }
                return;
            }
            var prefetch = package.PrefetchManifestAsync(
                new PrefetchManifestOptions(manifest.NativeVersion, _updateConfig.RequestTimeoutSeconds));
            await AwaitPrefetchAsync(prefetch, cancellationToken);
            EnsureSucceeded(prefetch, $"prefetch YooAsset manifest '{manifest.NativeVersion}'");
            VerifyManifestHash(manifest);
            var downloader = prefetch.CreateResourceDownloader(new ResourceDownloaderOptions(
                _updateConfig.MaximumConcurrency, _updateConfig.RetryCount));
            ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            if (downloader.TotalDownloadCount != 0)
                throw new InvalidOperationException($"Cached YooAsset content is incomplete ({downloader.TotalDownloadCount} bundles missing).");
            await ActivateManifestAsync(package, manifest.NativeVersion, cancellationToken);
            lock (_cleanupGate)
            {
                _preparedManifest = manifest;
                _activeManifest = manifest;
            }
        }

#if UNITY_EDITOR
        private Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Managed YooAsset content updates require a development player build, not editor simulation.");
#else
        private async Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            var package = GetInitializedPackage();
            ValidateDownloadLimits(manifest);
            RegisterRemoteFiles(manifest);
            var prefetch = package.PrefetchManifestAsync(
                new PrefetchManifestOptions(manifest.NativeVersion, _updateConfig.RequestTimeoutSeconds));
            await AwaitPrefetchAsync(prefetch, cancellationToken);
            EnsureSucceeded(prefetch, $"prefetch YooAsset manifest '{manifest.NativeVersion}'");
            VerifyManifestHash(manifest);
            var downloader = prefetch.CreateResourceDownloader(new ResourceDownloaderOptions(
                _updateConfig.MaximumConcurrency, _updateConfig.RetryCount));
            ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            progress?.Report(new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 0f, manifest.Clone(),
                totalBytes: downloader.TotalDownloadBytes, totalFiles: downloader.TotalDownloadCount));
            if (downloader.TotalDownloadCount == 0)
            {
                lock (_cleanupGate)
                    _preparedManifest = manifest;
                progress?.Report(new ResourceUpdateProgress(ResourceUpdatePhase.Download, 1f, manifest.Clone()));
                return;
            }

            downloader.StartDownload();
            var downloadTask = ToTask(downloader);
            TrackOperation(downloadTask);
            try
            {
                while (!downloader.IsDone)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
                    progress?.Report(new ResourceUpdateProgress(
                        ResourceUpdatePhase.Download,
                        downloader.Progress,
                        manifest.Clone(),
                        downloader.CurrentDownloadBytes,
                        downloader.TotalDownloadBytes,
                        downloader.CurrentDownloadCount,
                        downloader.TotalDownloadCount));
                    await Task.Yield();
                }
                EnsureSucceeded(downloader, $"download YooAsset content '{manifest.NativeVersion}'");
                ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            }
            catch
            {
                try
                {
                    downloader.CancelDownload();
                }
                finally
                {
                    await downloadTask;
                }
                throw;
            }
            lock (_cleanupGate)
                _preparedManifest = manifest;
            progress?.Report(new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 1f, manifest.Clone(),
                downloader.TotalDownloadBytes, downloader.TotalDownloadBytes,
                downloader.TotalDownloadCount, downloader.TotalDownloadCount));
        }
#endif

        private async Task ActivateCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var package = GetInitializedPackage();
            lock (_cleanupGate)
            {
                if (_preparedManifest == null || !_preparedManifest.SameContent(manifest))
                    throw new InvalidOperationException("The requested YooAsset manifest has not been prepared.");
            }
            await ActivateManifestAsync(package, manifest.NativeVersion, cancellationToken);
            lock (_cleanupGate)
            {
                _activeManifest = manifest;
            }
        }

        private async Task RollbackCoreAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var package = GetInitializedPackage();
            if (manifest == null)
            {
                string? version;
                lock (_cleanupGate)
                    version = _initialVersion;
                if (string.IsNullOrEmpty(version))
                    throw new InvalidOperationException("The bundled YooAsset package version is unavailable for rollback.");
                await RestoreBundledVersionFilesAsync(version);
                await ActivateManifestAsync(package, version, CancellationToken.None);
                lock (_cleanupGate)
                {
                    _activeManifest = null;
                    _preparedManifest = null;
                }
                return;
            }

            lock (_cleanupGate)
            {
                if (_activeManifest != null && _activeManifest.SameContent(manifest) &&
                    package.GetPackageVersion() == manifest.NativeVersion)
                    return;
            }
            await RestoreCoreAsync(manifest, CancellationToken.None);
        }

        private async Task ActivateManifestAsync(ResourcePackage package, string version, CancellationToken cancellationToken)
        {
            if (package.GetPackageVersion() == version)
                return;
            var unload = package.UnloadAllAssetsAsync(new UnloadAllAssetsOptions(
                shouldReleaseHandles: true,
                shouldLockLoading: true,
                shouldWaitUnloadUnused: true));
            await AwaitOperationAsync(ToTask(unload), CancellationToken.None);
            EnsureSucceeded(unload, "unload YooAsset assets before activation");
            var load = package.LoadPackageManifestAsync(new LoadPackageManifestOptions(version, _updateConfig.RequestTimeoutSeconds));
            await AwaitOperationAsync(ToTask(load), CancellationToken.None);
            EnsureSucceeded(load, $"activate YooAsset manifest '{version}'");
        }

#if UNITY_EDITOR
        private Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Managed YooAsset cache cleanup requires a player build.");
#else
        private async Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                YooAssetConfiguration.GetPackageVersionFileName(_packageName)
            };
            string? initialVersion;
            lock (_cleanupGate)
                initialVersion = _initialVersion;
            if (!string.IsNullOrEmpty(initialVersion))
            {
                keep.Add(YooAssetConfiguration.GetManifestBinaryFileName(_packageName, initialVersion));
                keep.Add(YooAssetConfiguration.GetPackageHashFileName(_packageName, initialVersion));
            }
            foreach (var manifest in protectedManifests)
            {
                keep.Add(GetExpectedManifestFileName(manifest));
                keep.Add(GetExpectedHashFileName(manifest));
            }

            var delete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var manifest in knownManifests)
            {
                delete.Add(GetExpectedManifestFileName(manifest));
                delete.Add(GetExpectedHashFileName(manifest));
            }
            delete.ExceptWith(keep);
            var manifestDirectory = Path.Combine(_sandboxRoot, "ManifestFiles");
            if (delete.Count == 0 || !Directory.Exists(manifestDirectory))
                return;
            foreach (var fileName in delete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = Path.Combine(manifestDirectory, fileName);
                if (File.Exists(path))
                    File.Delete(path);
                await Task.Yield();
            }
        }
#endif

        private static async Task AwaitPrefetchAsync(
            AsyncOperationBase operation,
            CancellationToken cancellationToken)
        {
            var task = ToTask(operation);
            try
            {
                await AsyncUtility.WithCancellation(task, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    await task;
                }
                catch
                {
                }
                throw;
            }
        }

        private async Task RunUpdateOperationAsync(
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            var completion = BeginOperation();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            try
            {
                await _updateOperationGate.WaitAsync(lifetime.Token);
                try
                {
                    await operation(lifetime.Token);
                    ThrowIfDisposed();
                }
                finally
                {
                    _updateOperationGate.Release();
                }
            }
            finally
            {
                completion.TrySetResult(true);
            }
        }

        private void ConfigureUpdateFileSystems()
        {
            _updateConfig.Validate();
#if UNITY_WEBGL
            throw new InvalidOperationException("Managed YooAsset content updates are not supported on WebGL.");
#else
            var folder = YooAssetConfiguration.GetYooFolderName();
            var builtinFolder = string.IsNullOrWhiteSpace(folder)
                ? Application.streamingAssetsPath
                : ResourceUpdateHttp.AppendPath(Application.streamingAssetsPath, folder);
            var cacheFolder = string.IsNullOrWhiteSpace(folder) ? "yoo" : folder;
            _builtinRoot = ResourceUpdateHttp.AppendPath(builtinFolder, _packageName);
            _sandboxRoot = Path.Combine(Application.persistentDataPath, cacheFolder, _packageName);
#endif
        }

        private async Task<string> LoadBundledVersionAsync()
        {
            var fileName = YooAssetConfiguration.GetPackageVersionFileName(_packageName);
            var versionBytes = await ReadBuiltinFileAsync(fileName);
            var version = DecodeBundledVersion(versionBytes);

            var manifestName = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, version);
            var hashName = YooAssetConfiguration.GetPackageHashFileName(_packageName, version);
            await SeedSandboxFileAsync(hashName);
            await SeedSandboxFileAsync(manifestName);
            await SeedSandboxFileAsync(fileName);
            return version;
        }

        private static string DecodeBundledVersion(byte[] versionBytes)
        {
            var version = new UTF8Encoding(false, true).GetString(versionBytes).Trim();
            if (string.IsNullOrWhiteSpace(version) || version.Length > 240 ||
                version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                version.Contains('/') || version.Contains('\\') || version.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("The bundled YooAsset package version is invalid.");
            return version;
        }

        private async Task RestoreBundledVersionFilesAsync(string version)
        {
            var versionFileName = YooAssetConfiguration.GetPackageVersionFileName(_packageName);
            var versionBytes = await ReadBuiltinFileAsync(versionFileName);
            if (!string.Equals(DecodeBundledVersion(versionBytes), version, StringComparison.Ordinal))
                throw new InvalidDataException("The bundled YooAsset package version changed after initialization.");

            RestoreSandboxFile(versionFileName, versionBytes);
            var manifestName = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, version);
            var hashName = YooAssetConfiguration.GetPackageHashFileName(_packageName, version);
            RestoreSandboxFile(manifestName, await ReadBuiltinFileAsync(manifestName));
            RestoreSandboxFile(hashName, await ReadBuiltinFileAsync(hashName));
        }

        private void RestoreSandboxFile(string fileName, byte[] expectedBytes)
        {
            var destination = Path.Combine(_sandboxRoot, "ManifestFiles", fileName);
            if (File.Exists(destination))
            {
                using var stream = File.OpenRead(destination);
                if (stream.Length == expectedBytes.LongLength &&
                    string.Equals(
                        ResourceVersionManifest.ComputeSha256(stream),
                        ResourceVersionManifest.ComputeSha256(expectedBytes),
                        StringComparison.OrdinalIgnoreCase))
                    return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, expectedBytes);
                if (File.Exists(destination))
                    File.Replace(temporaryPath, destination, null);
                else
                    File.Move(temporaryPath, destination);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        private async Task SeedSandboxFileAsync(string fileName)
        {
            var destination = Path.Combine(_sandboxRoot, "ManifestFiles", fileName);
            if (File.Exists(destination))
                return;
            var bytes = await ReadBuiltinFileAsync(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, destination);
        }

        private async Task<byte[]> ReadBuiltinFileAsync(string fileName)
        {
            var path = ResourceUpdateHttp.AppendPath(_builtinRoot, fileName);
            using var request = UnityWebRequest.Get(ResourceUpdateHttp.FileUrl(path));
            request.timeout = 60;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
                await Task.Yield();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidDataException($"Failed to read bundled YooAsset file '{path}': {request.error}");
            return request.downloadHandler.data;
        }

        private void VerifyManifestHash(ResourceVersionManifest manifest)
        {
            var path = Path.Combine(_sandboxRoot, "ManifestFiles", GetExpectedManifestFileName(manifest));
            if (!File.Exists(path))
                throw new FileNotFoundException("YooAsset manifest cache is missing.", path);
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (new FileInfo(path).Length != metadata.SizeBytes)
                throw new InvalidDataException("YooAsset manifest size does not match the resource version manifest.");
            using var stream = File.OpenRead(path);
            var hash = ResourceVersionManifest.ComputeSha256(stream);
            if (!string.Equals(hash, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("YooAsset manifest hash does not match the resource version manifest.");
        }

        private void ValidateDownloadLimits(ResourceVersionManifest manifest)
        {
            if (manifest.DownloadSizeBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("YooAsset release exceeds the configured download size limit.");
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata.SizeBytes <= 0 || metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("YooAsset manifest exceeds the configured metadata size limit.");
        }

        private void ValidateDownloaderLimits(long totalBytes, long currentBytes, ResourceVersionManifest manifest)
        {
            if (totalBytes < 0 || totalBytes > manifest.DownloadSizeBytes ||
                totalBytes > _updateConfig.MaximumDownloadBytes ||
                currentBytes < 0 || currentBytes > totalBytes ||
                currentBytes > manifest.DownloadSizeBytes ||
                currentBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("YooAsset download exceeded the resource release size limit.");
        }

        private string GetExpectedManifestFileName(ResourceVersionManifest manifest)
        {
            var expected = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, manifest.NativeVersion);
            if (manifest.MetadataFileName != expected)
                throw new InvalidDataException("YooAsset metadata does not match the requested package version.");
            return expected;
        }

        private string GetExpectedHashFileName(ResourceVersionManifest manifest)
            => YooAssetConfiguration.GetPackageHashFileName(_packageName, manifest.NativeVersion);

        private void RegisterRemoteFiles(ResourceVersionManifest manifest)
        {
            GetExpectedManifestFileName(manifest);
            lock (_cleanupGate)
            {
                var paths = new Dictionary<string, string>(_remoteFilePaths, StringComparer.OrdinalIgnoreCase);
                var hashes = new Dictionary<string, string>(_remoteFileHashes, StringComparer.OrdinalIgnoreCase);
                foreach (var file in manifest.Files)
                {
                    if (hashes.TryGetValue(file.FileName, out var knownHash) &&
                        !string.Equals(knownHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"YooAsset remote file name '{file.FileName}' is reused with different content.");
                    // Shared immutable files keep their first route so a failed preparation cannot redirect the active release.
                    if (!paths.ContainsKey(file.FileName))
                        paths[file.FileName] = manifest.ContentPath;
                    hashes[file.FileName] = file.Sha256;
                }
                _remoteFilePaths = paths;
                _remoteFileHashes = hashes;
            }
        }

        private string GetRemoteUrl(string fileName)
        {
            lock (_cleanupGate)
            {
                if (!_remoteFilePaths.TryGetValue(fileName, out var contentPath))
                    throw new InvalidOperationException($"No managed resource release provides remote file '{fileName}'.");
                return ResourceUpdateHttp.Combine(_updateConfig.RemoteContentBaseUrl, contentPath, fileName);
            }
        }

        private sealed class ResourceUpdateRemoteService : IRemoteService
        {
            private readonly YooAssetResourceProvider _owner;

            public ResourceUpdateRemoteService(YooAssetResourceProvider owner) => _owner = owner;

            public IReadOnlyList<string> GetRemoteUrls(string fileName)
                => new[] { _owner.GetRemoteUrl(fileName) };
        }
    }
}
