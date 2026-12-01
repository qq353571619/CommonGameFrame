#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.SceneManagement;
using YooAsset;
using Object = UnityEngine.Object;
using SceneHandle = YooAsset.SceneHandle;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Frame.Resources.YooAsset
{
    [UnityEngine.Scripting.Preserve]
    [ResourceProviderFactory(ResourceBackend.YooAsset)]
    public sealed class YooAssetResourceProviderFactory : IResourceProviderFactory
    {
        public IResourceProvider Create(string packageName) => new YooAssetResourceProvider(packageName);
    }

    [UnityEngine.Scripting.Preserve]
    public sealed partial class YooAssetResourceProvider : IResourceProvider, IResourceUpdateProvider
    {
        private readonly string _packageName;
        // 操作登记表只短期持锁，等待加载或清理时不会占用它。
        private readonly object _cleanupGate = new();
        private readonly HashSet<Task> _operations = new();
        private readonly List<Exception> _operationErrors = new();
        // 初始化与销毁串行，避免获取引用和释放引用交错。
        private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
        private readonly CancellationTokenSource _lifetimeCts = new();
        private readonly Lazy<Task> _disposeTask;
        private ResourcePackage? _package;
        private int _packageAcquired;
        private int _disposed;

        public ResourceBackend Backend => ResourceBackend.YooAsset;
        public string PackageName => _packageName;

        public YooAssetResourceProvider(string packageName)
        {
            ResourceUpdateStateStore.ValidatePackageName(packageName);
            _packageName = packageName;
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            await _lifecycleGate.WaitAsync(lifetime.Token);
            try
            {
                ThrowIfDisposed();
                if (_package != null && _package.PackageValid)
                    return;

                var package = await YooAssetRuntime.AcquirePackageAsync(_packageName, lifetime.Token);
                _package = package;
                Volatile.Write(ref _packageAcquired, 1);

                try
                {
                    await YooAssetRuntime.InitializePackageAsync(
                        _packageName,
                        () => InitializePackageCoreAsync(package),
                        lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    ThrowIfDisposed();
                }
                catch (Exception exception)
                {
                    try
                    {
                        await ReleasePackageAsync();
                    }
                    catch (Exception cleanupException)
                    {
                        throw new AggregateException(
                            $"Failed to initialize and clean up YooAsset package '{_packageName}'.",
                            exception,
                            cleanupException);
                    }
                    throw;
                }
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }

        // 官方初始化由同包共享，单个调用方取消不能终止它。
        private async Task InitializePackageCoreAsync(ResourcePackage package)
        {
            if (package.InitializeStatus == EOperationStatus.None)
            {
                InitializePackageOptions options;
#if UNITY_EDITOR
                var buildResult = EditorSimulateBuildInvoker.Build(_packageName, (int)EBundleType.VirtualAssetBundle);
                if (string.IsNullOrWhiteSpace(buildResult.PackageRootDirectory))
                    throw new InvalidOperationException($"YooAsset simulation did not produce a package directory for '{_packageName}'.");
                options = new EditorSimulateModeOptions
                {
                    EditorFileSystemParameters = FileSystemParameters.CreateDefaultEditorFileSystemParameters(
                        buildResult.PackageRootDirectory)
                };
#else
                if (_updateConfig.Enabled)
                {
                    ConfigureUpdateFileSystems();
                    var fileSystems = new CustomPlayModeOptions();
                    fileSystems.FileSystemParameterList.Add(FileSystemParameters.CreateDefaultBuiltinFileSystemParameters(_builtinRoot));
                    fileSystems.FileSystemParameterList.Add(FileSystemParameters.CreateDefaultSandboxFileSystemParameters(
                        new ResourceUpdateRemoteService(this), _sandboxRoot));
                    options = fileSystems;
                }
                else
                {
                    options = new OfflinePlayModeOptions
                    {
                        BuiltinFileSystemParameters = FileSystemParameters.CreateDefaultBuiltinFileSystemParameters()
                    };
                }
#endif
                var initialize = package.InitializePackageAsync(options);
                await AwaitOperationAsync(ToTask(initialize), CancellationToken.None);
                EnsureSucceeded(initialize, $"initialize YooAsset package '{_packageName}'");
            }

            if (!package.PackageValid)
            {
                string packageVersion;
#if UNITY_EDITOR
                var version = package.RequestPackageVersionAsync();
                await AwaitOperationAsync(ToTask(version), CancellationToken.None);
                EnsureSucceeded(version, $"request YooAsset package version '{_packageName}'");
                packageVersion = version.PackageVersion;
#else
                if (_updateConfig.Enabled)
                    packageVersion = await LoadBundledVersionAsync();
                else
                {
                    var version = package.RequestPackageVersionAsync();
                    await AwaitOperationAsync(ToTask(version), CancellationToken.None);
                    EnsureSucceeded(version, $"request YooAsset package version '{_packageName}'");
                    packageVersion = version.PackageVersion;
                }
#endif

                lock (_cleanupGate)
                    _initialVersion ??= packageVersion;
                var manifest = package.LoadPackageManifestAsync(new LoadPackageManifestOptions(packageVersion, _updateConfig.Enabled ? _updateConfig.RequestTimeoutSeconds : 60));
                await AwaitOperationAsync(ToTask(manifest), CancellationToken.None);
                EnsureSucceeded(manifest, $"load YooAsset package manifest '{_packageName}'");
            }

            if (!package.PackageValid)
                throw new InvalidOperationException($"YooAsset package '{_packageName}' has no active manifest.");
        }

        public async Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = BeginOperation();
            try
            {
                var package = GetInitializedPackage();
                AssetHandle? handle = null;
                var released = 0;
                Action releaseHandle = () =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        handle?.Release();
                };
                try
                {
                    handle = package.LoadAssetAsync<T>(key);
                    await AwaitOperationAsync(WaitForHandleAsync(handle), cancellationToken);
                    EnsureSucceeded(handle, $"load YooAsset asset '{key}'");
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    var asset = handle.GetAssetObject<T>();
                    if (asset == null)
                        throw new InvalidOperationException($"YooAsset asset '{key}' is not a {typeof(T).Name}.");

                    return new ResourceAssetLease<T>(asset, releaseHandle);
                }
                catch
                {
                    releaseHandle();
                    throw;
                }
            }
            finally
            {
                operation.TrySetResult(true);
            }
        }

        public async Task<ResourceAssetLease<GameObject>> InstantiateAsync(
            string key,
            Transform? parent,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = BeginOperation();
            try
            {
                var package = GetInitializedPackage();
                AssetHandle? assetHandle = null;
                GameObject? instance = null;
                InstantiateOperation? yooOperation = null;
                try
                {
                    assetHandle = package.LoadAssetAsync<GameObject>(key);
                    yooOperation = assetHandle.InstantiateAsync(new InstantiateOptions(true, parent, inWorldSpace: false));
                    await AwaitOperationAsync(ToTask(yooOperation), cancellationToken);
                    instance = yooOperation.Result;
                    EnsureSucceeded(yooOperation, $"instantiate YooAsset asset '{key}'");
                    if (instance == null)
                        throw new InvalidOperationException($"YooAsset did not instantiate a GameObject for '{key}'.");
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    var handle = assetHandle;
                    var result = instance;
                    var released = 0;
                    return new ResourceAssetLease<GameObject>(result, () =>
                    {
                        if (Interlocked.Exchange(ref released, 1) != 0)
                            return;
                        try
                        {
                            if (result != null)
                                Object.Destroy(result);
                        }
                        finally
                        {
                            handle.Release();
                        }
                    });
                }
                catch
                {
                    // 取消可能发生在操作已完成、Result 尚未返回的窗口。
                    yooOperation?.Cancel();
                    var completedInstance = instance ?? yooOperation?.Result;
                    if (completedInstance != null)
                        Object.Destroy(completedInstance);
                    assetHandle?.Release();
                    throw;
                }
            }
            finally
            {
                operation.TrySetResult(true);
            }
        }

        public async Task<ResourceSceneLease> LoadSceneAsync(
            string key,
            LoadSceneMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = BeginOperation();
            try
            {
                var package = GetInitializedPackage();
                SceneHandle? handle = null;
                Task? loadTask = null;
                try
                {
                    handle = package.LoadSceneAsync(key, mode, allowSceneActivation: true);
                    loadTask = WaitForHandleAsync(handle);
                    await AwaitOperationAsync(loadTask, cancellationToken);
                    EnsureSucceeded(handle, $"load YooAsset scene '{key}'");
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    var scene = handle.SceneObject;
                    if (!scene.IsValid())
                        throw new InvalidOperationException($"YooAsset produced an invalid scene for '{key}'.");

                    var sceneHandle = handle;
                    var unloadStarted = 0;
                    return new ResourceSceneLease(scene, async () =>
                    {
                        if (Interlocked.Exchange(ref unloadStarted, 1) == 0)
                            await UnloadSceneAsync(sceneHandle, scene, key);
                    });
                }
                catch (Exception loadException)
                {
                    if (handle != null)
                    {
                        // 加载未结束时保留句柄，等迟到场景真正加载完再卸载。
                        var waitForLoad = loadTask != null && loadTask.IsCompleted == false;
                        var cleanup = waitForLoad
                            ? CleanupSceneAfterLoadCompletionAsync(handle, loadTask!, key)
                            : CleanupSceneAfterLoadFailureAsync(handle, key);
                        TrackOperation(cleanup);

                        if (cancellationToken.IsCancellationRequested == false)
                        {
                            try
                            {
                                await cleanup;
                            }
                            catch (Exception cleanupException)
                            {
                                throw new AggregateException(
                                    $"Failed to clean up YooAsset scene '{key}' after loading failed.",
                                    loadException,
                                    cleanupException);
                            }
                        }
                    }
                    throw;
                }
            }
            finally
            {
                operation.TrySetResult(true);
            }
        }

        // 所有并发关停调用共享同一个完成 Task，后调用者不会提前返回成功。
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        private async Task DisposeCoreAsync()
        {
            Volatile.Write(ref _disposed, 1);
            var errors = new List<Exception>();
            try
            {
                _lifetimeCts.Cancel();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            await _lifecycleGate.WaitAsync();
            try
            {
                try
                {
                    await DrainOperationsAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                try
                {
                    await ReleasePackageAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                _updateOperationGate.Dispose();
            }
            finally
            {
                _lifecycleGate.Release();
                _lifetimeCts.Dispose();
            }

            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException($"Failed to dispose YooAsset package '{_packageName}'.", errors);
        }

        private TaskCompletionSource<bool> BeginOperation()
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_cleanupGate)
            {
                // 与 Dispose 的置位/排空竞争同一把锁，决定操作是否属于关停前。
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(YooAssetResourceProvider));
                _operations.Add(completion.Task);
            }
            TrackOperation(completion.Task);
            return completion;
        }

        private void TrackOperation(Task operation)
        {
            lock (_cleanupGate)
                _operations.Add(operation);

            _ = operation.ContinueWith(completed =>
            {
                if (completed.IsFaulted)
                {
                    lock (_cleanupGate)
                        _operationErrors.Add(completed.Exception!);
                    UnityEngine.Debug.LogException(completed.Exception);
                }
                lock (_cleanupGate)
                    _operations.Remove(operation);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task DrainOperationsAsync()
        {
            while (true)
            {
                Task[] pending;
                lock (_cleanupGate)
                    pending = _operations.ToArray();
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

            Exception[] errors;
            lock (_cleanupGate)
            {
                errors = _operationErrors.ToArray();
                _operationErrors.Clear();
            }
            if (errors.Length > 0)
                throw new AggregateException($"Failed to clean up YooAsset operations in package '{_packageName}'.", errors);
        }

        private static async Task CleanupSceneAfterLoadCompletionAsync(SceneHandle handle, Task loadTask, string key)
        {
            try
            {
                // 不能 ConfigureAwait(false)，后续卸载必须回到 Unity 主线程。
                await loadTask;
            }
            catch
            {
            }
            await CleanupSceneAfterLoadFailureAsync(handle, key);
        }

        private ResourcePackage GetInitializedPackage()
        {
            ThrowIfDisposed();
            var package = _package;
            if (package == null || !package.PackageValid)
                throw new InvalidOperationException($"YooAsset package '{_packageName}' is not initialized.");
            return package;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(YooAssetResourceProvider));
        }

        private async Task ReleasePackageAsync()
        {
            if (Interlocked.Exchange(ref _packageAcquired, 0) == 0)
            {
                _package = null;
                return;
            }

            try
            {
                await YooAssetRuntime.ReleasePackageAsync(_packageName);
            }
            finally
            {
                _package = null;
            }
        }

        private static async Task AwaitOperationAsync(
            Task operationTask,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await AsyncUtility.WithCancellation(operationTask, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消只退出等待，迟到失败仍由 Observe 观察。
                _ = ObserveOperationAsync(operationTask);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        private static async Task ObserveOperationAsync(Task operationTask)
        {
            try
            {
                await operationTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private static Task ToTask(AsyncOperationBase operation)
        {
            if (operation.IsDone)
                return Task.CompletedTask;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            operation.Completed += _ => completion.TrySetResult(true);
            return completion.Task;
        }

        private static async Task WaitForHandleAsync(HandleBase handle)
        {
            await handle;
        }

        private sealed class YooAssetRuntime
        {
            // 只保护包表与引用计数，任何 await 都不允许放在这把锁内。
            private static readonly object Gate = new();
            private static readonly Dictionary<string, PackageEntry> Packages = new(StringComparer.Ordinal);
            private static int _systemReferences;
            private static bool _ownsSystem;

            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
            private static void Reset()
            {
                lock (Gate)
                {
                    Packages.Clear();
                    _systemReferences = 0;
                    _ownsSystem = false;
                }
            }

            public static async Task<ResourcePackage> AcquirePackageAsync(
                string packageName,
                CancellationToken cancellationToken)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Task? destruction;
                    lock (Gate)
                    {
                        if (Packages.TryGetValue(packageName, out var entry))
                        {
                            if (entry.Destruction != null)
                            {
                                destruction = entry.Destruction;
                            }
                            else
                            {
                                entry.References++;
                                return entry.Package;
                            }
                        }
                        else
                        {
                            var acquiredSystem = false;
                            try
                            {
                                if (!YooAssets.IsInitialized)
                                {
                                    YooAssets.Initialize();
                                    _ownsSystem = true;
                                    _systemReferences = 1;
                                }
                                else
                                {
                                    _systemReferences++;
                                }
                                acquiredSystem = true;

                                ResourcePackage package;
                                var ownsPackage = !YooAssets.TryGetPackage(packageName, out package);
                                if (ownsPackage)
                                    package = YooAssets.CreatePackage(packageName);
                                Packages.Add(packageName, new PackageEntry(package, ownsPackage));
                                return package;
                            }
                            catch
                            {
                                if (acquiredSystem)
                                    ReleaseSystemReference();
                                throw;
                            }
                        }
                    }

                    // 销毁中的包不能被新调用方重新收养，等待它结束后再重试获取。
                    await AsyncUtility.WithCancellation(destruction!, cancellationToken);
                }
            }

            public static async Task InitializePackageAsync(
                string packageName,
                Func<Task> initialize,
                CancellationToken cancellationToken)
            {
                Lazy<Task> initialization;
                lock (Gate)
                {
                    if (!Packages.TryGetValue(packageName, out var entry) || entry.Destruction != null)
                        throw new InvalidOperationException($"YooAsset package '{packageName}' is not available for initialization.");
                    // 同包共享一个初始化 Task，取消某个等待者不会取消官方初始化。
                    initialization = entry.Initialization ??= new Lazy<Task>(
                        () => InitializeEntryAsync(entry, initialize),
                        LazyThreadSafetyMode.ExecutionAndPublication);
                }

                await AsyncUtility.WithCancellation(initialization.Value, cancellationToken);
            }

            public static async Task ReleasePackageAsync(string packageName)
            {
                Task destruction;
                lock (Gate)
                {
                    if (!Packages.TryGetValue(packageName, out var entry))
                        return;
                    if (entry.Destruction != null)
                    {
                        destruction = entry.Destruction;
                    }
                    else
                    {
                        entry.References--;
                        if (entry.References > 0)
                            return;

                        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        // 先发布销毁 Task，防止销毁开始前有新的获取方插入。
                        entry.Destruction = completion.Task;
                        _ = DestroyEntryAsync(entry, completion);
                        destruction = completion.Task;
                    }
                }

                await destruction;
            }

            private static async Task InitializeEntryAsync(PackageEntry entry, Func<Task> initialize)
            {
                await initialize();
            }

            private static async Task DestroyEntryAsync(PackageEntry entry, TaskCompletionSource<bool> completion)
            {
                Exception? error = null;
                try
                {
                    if (entry.Initialization != null)
                    {
                        try
                        {
                            // 官方包仍在初始化时不能销毁，先等它自然结束。
                            await entry.Initialization.Value;
                        }
                        catch
                        {
                        }
                    }

                    if (entry.OwnsPackage && YooAssets.IsInitialized && YooAssets.ContainsPackage(entry.Package.PackageName))
                    {
                        if (entry.Package.InitializeStatus != EOperationStatus.None)
                        {
                            var destroy = entry.Package.DestroyPackageAsync();
                            await destroy;
                            EnsureSucceeded(destroy, $"destroy YooAsset package '{entry.Package.PackageName}'");
                        }
                        if (YooAssets.ContainsPackage(entry.Package.PackageName))
                            YooAssets.RemovePackage(entry.Package.PackageName);
                    }
                }
                catch (Exception exception)
                {
                    error = exception;
                }

                if (error == null)
                {
                    try
                    {
                        lock (Gate)
                        {
                            if (Packages.TryGetValue(entry.Package.PackageName, out var current) &&
                                ReferenceEquals(current, entry))
                            {
                                Packages.Remove(entry.Package.PackageName);
                            }
                            ReleaseSystemReference();
                        }
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                }

                // 销毁失败时保留登记，避免包仍注册在 YooAsset 中却失去引用跟踪。
                if (error == null)
                    completion.TrySetResult(true);
                else
                    completion.TrySetException(error);
            }

            private static void ReleaseSystemReference()
            {
                if (_systemReferences <= 0)
                    return;
                _systemReferences--;
                if (_systemReferences != 0)
                    return;

                var ownsSystem = _ownsSystem;
                _ownsSystem = false;
                if (ownsSystem && YooAssets.IsInitialized)
                    YooAssets.Destroy();
            }
        }

        private sealed class PackageEntry
        {
            public PackageEntry(ResourcePackage package, bool ownsPackage)
            {
                Package = package;
                OwnsPackage = ownsPackage;
            }

            public ResourcePackage Package { get; }
            public bool OwnsPackage { get; }
            public Lazy<Task>? Initialization { get; set; }
            public Task? Destruction { get; set; }
            public int References { get; set; } = 1;
        }

        private static async Task CleanupSceneAfterLoadFailureAsync(SceneHandle handle, string key)
        {
            if (!handle.IsValid)
                return;
            var scene = handle.SceneObject;
            if (scene.IsValid() && scene.isLoaded)
            {
                await UnloadSceneAsync(handle, scene, key);
                return;
            }
            handle.Release();
        }

        private static async Task UnloadSceneAsync(SceneHandle handle, Scene scene, string key)
        {
            if (!handle.IsValid)
                return;
            if (!scene.IsValid() || !scene.isLoaded)
            {
                handle.Release();
                return;
            }

            var unload = handle.UnloadSceneAsync();
            await unload;
            try
            {
                EnsureSucceeded(unload, $"unload YooAsset scene '{key}'");
            }
            catch
            {
                if (handle.IsValid)
                    handle.Release();
                throw;
            }
            if (handle.IsValid)
                handle.Release();
        }

        private static void EnsureSucceeded(AsyncOperationBase operation, string action)
        {
            if (operation.Status != EOperationStatus.Succeeded)
                throw new InvalidOperationException($"Failed to {action}: {operation.Error}");
        }

        private static void EnsureSucceeded(HandleBase handle, string action)
        {
            if (handle.Status != EOperationStatus.Succeeded)
                throw new InvalidOperationException($"Failed to {action}: {handle.Error}");
        }
    }
}
