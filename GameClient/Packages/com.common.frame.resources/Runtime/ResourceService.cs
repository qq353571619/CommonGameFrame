#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    public sealed class ResourceService : IResourceService, IDisposable, IAsyncDisposable
    {
        private readonly object _gate = new();
        private readonly LinkedList<IResourceHandle> _handleOrder = new();
        private readonly Dictionary<IResourceHandle, LinkedListNode<IResourceHandle>> _activeHandles = new();
        private readonly HashSet<Task> _pendingLoads = new();
        private readonly HashSet<Task> _pendingUpdates = new();
        private readonly Dictionary<(string Key, Type Type), int> _references = new();
        private readonly IResourceProvider _provider;
        private readonly Lazy<Task> _disposeTask;
        private Task? _initializationTask;
        private bool _providerInitialized;
        private bool _loadingSuspended;
        private int _disposed;

        public ResourceServiceStats Stats { get; } = new();

        internal IResourceProvider Provider => _provider;

        public ResourceService()
            : this(ResourceProviderRegistry.CreateDefault())
        {
        }

        public ResourceService(IResourceProvider provider)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object
            => RunTrackedLoadAsync(() => LoadAssetCoreAsync<T>(key, cancellationToken));

        public Task<IObjectHandle<GameObject>> InstantiateAsync(string key, Transform? parent = null, CancellationToken cancellationToken = default)
            => RunTrackedLoadAsync(() => InstantiateCoreAsync(key, parent, cancellationToken));

        public Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default)
            => RunTrackedLoadAsync(() => LoadSceneCoreAsync(key, mode, cancellationToken));

        public async Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
        {
            if (keys == null)
                throw new ArgumentNullException(nameof(keys));

            foreach (var key in keys.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var handle = await LoadAssetAsync<Object>(key, cancellationToken);
            }
        }

        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task initialization;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (_providerInitialized)
                    return Task.CompletedTask;

                if (_initializationTask == null || _initializationTask.IsFaulted)
                    _initializationTask = InitializeProviderAsync();
                initialization = _initializationTask;
            }
            return AsyncUtility.WithCancellation(initialization, cancellationToken);
        }

        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        public void Dispose() => _ = ObserveAsync(DisposeAsync().AsTask());

        private async Task<IAssetHandle<T>> LoadAssetCoreAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);
            var cacheKey = (key, typeof(T));
            lock (_gate)
            {
                if (_references.TryGetValue(cacheKey, out var count) && count > 0)
                    Stats.CacheHits++;
                else
                    Stats.CacheMisses++;
            }

            var lease = await _provider.LoadAssetAsync<T>(key, cancellationToken);
            if (lease.Release == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned an asset lease without a release callback for '{key}'.");
            if (lease.Asset == null)
            {
                lease.Release();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' did not produce a {typeof(T).Name} for '{key}'.");
            }

            var assetHandle = new AssetHandle<T>(this, key, lease);
            if (!Track(assetHandle, typeof(T), isAsset: true))
            {
                lease.Release();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return assetHandle;
        }

        private async Task<IObjectHandle<GameObject>> InstantiateCoreAsync(string key, Transform? parent, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);

            var lease = await _provider.InstantiateAsync(key, parent, cancellationToken);
            if (lease.Release == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned an instance lease without a release callback for '{key}'.");
            if (lease.Asset == null)
            {
                lease.Release();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' did not produce a GameObject for '{key}'.");
            }

            var instanceHandle = new InstanceHandle(this, key, lease);
            if (!Track(instanceHandle, typeof(GameObject), isAsset: true))
            {
                lease.Release();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return instanceHandle;
        }

        private async Task<ISceneHandle> LoadSceneCoreAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);

            var lease = await _provider.LoadSceneAsync(key, mode, cancellationToken);
            if (lease.Unload == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned a scene lease without an unload callback for '{key}'.");
            if (!lease.Scene.IsValid())
            {
                await lease.Unload();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' produced an invalid scene for '{key}'.");
            }

            var sceneHandle = new SceneHandle(this, key, lease);
            if (!Track(sceneHandle, typeof(Scene), isAsset: false))
            {
                await sceneHandle.UnloadAsync();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return sceneHandle;
        }

        private Task<T> RunTrackedLoadAsync<T>(Func<Task<T>> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(ResourceService)));
                    return completion.Task;
                }
                if (_loadingSuspended)
                {
                    completion.SetException(new ResourceUpdateInProgressException());
                    return completion.Task;
                }
                _pendingLoads.Add(completion.Task);
                Stats.TotalLoads++;
                Stats.PendingLoads = _pendingLoads.Count;
            }

            _ = CompleteTrackedLoadAsync(operation(), completion);
            return completion.Task;
        }

        private async Task CompleteTrackedLoadAsync<T>(Task<T> operation, TaskCompletionSource<T> completion)
        {
            try
            {
                var result = await operation;
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                }
                completion.SetResult(result);
            }
            catch (OperationCanceledException exception)
            {
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                    Stats.CanceledLoads++;
                }
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                    Stats.FailedLoads++;
                }
                completion.SetException(exception);
            }
        }

        internal Task<T> RunUpdateAsync<T>(Func<Task<T>> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(ResourceService)));
                    return completion.Task;
                }
                _pendingUpdates.Add(completion.Task);
            }

            _ = CompleteUpdateAsync(operation(), completion);
            return completion.Task;
        }

        internal async Task<IDisposable> BeginActivationAsync(CancellationToken cancellationToken)
        {
            await InitializeAsync(cancellationToken);
            Task[] pendingLoads;
            var activationStarted = false;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (_loadingSuspended)
                        throw new InvalidOperationException("Another resource activation is already in progress.");
                    _loadingSuspended = true;
                    activationStarted = true;
                    pendingLoads = _pendingLoads.ToArray();
                }

                if (pendingLoads.Length > 0)
                    await AsyncUtility.WithCancellation(Task.WhenAll(pendingLoads), cancellationToken);

                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (_activeHandles.Count != 0)
                        throw new ResourceUpdateException(
                            ResourceUpdateErrorCode.ActiveResources,
                            $"Release all {_activeHandles.Count} active resource handles before activating content.");
                }
                return new ActivationScope(this);
            }
            catch
            {
                if (activationStarted)
                {
                    lock (_gate)
                        _loadingSuspended = false;
                }
                throw;
            }
        }

        private async Task CompleteUpdateAsync<T>(Task<T> operation, TaskCompletionSource<T> completion)
        {
            try
            {
                completion.SetResult(await operation);
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            finally
            {
                lock (_gate)
                    _pendingUpdates.Remove(completion.Task);
            }
        }

        private async Task DisposeCoreAsync()
        {
            Task? initialization;
            Task[] pendingLoads;
            Task[] pendingUpdates;
            lock (_gate)
            {
                _disposed = 1;
                initialization = _initializationTask;
                pendingLoads = _pendingLoads.ToArray();
                pendingUpdates = _pendingUpdates.ToArray();
            }

            if (initialization != null)
            {
                try
                {
                    await initialization;
                }
                catch
                {
                    // Initialization failures are reported to their callers.
                }
            }

            if (pendingLoads.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pendingLoads);
                }
                catch
                {
                    // Load failures are reported to their callers; awaiting them here observes every task.
                }
            }

            if (pendingUpdates.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pendingUpdates);
                }
                catch
                {
                    // Update failures are reported to their callers; awaiting observes every task.
                }
            }

            IResourceHandle[] handles;
            lock (_gate)
                handles = _handleOrder.Reverse().ToArray();

            var errors = new List<Exception>();
            foreach (var handle in handles)
            {
                try
                {
                    if (handle is ISceneHandle sceneHandle)
                        await sceneHandle.UnloadAsync();
                    else
                        handle.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                await _provider.DisposeAsync();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            lock (_gate)
            {
                _references.Clear();
                _pendingLoads.Clear();
                _pendingUpdates.Clear();
                Stats.PendingLoads = 0;
                Stats.IsInitialized = false;
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more resources failed during disposal.", errors);
        }

        internal bool Track(IResourceHandle handle, Type assetType, bool isAsset)
        {
            lock (_gate)
            {
                if (_disposed != 0)
                    return false;
                _activeHandles.Add(handle, _handleOrder.AddLast(handle));
                if (isAsset)
                {
                    var cacheKey = (handle.Key, assetType);
                    _references[cacheKey] = _references.TryGetValue(cacheKey, out var count) ? count + 1 : 1;
                    Stats.ActiveAssetHandles++;
                    if (handle is IObjectHandle<GameObject>)
                        Stats.ActiveObjectHandles++;
                }
                else if (handle is ISceneHandle)
                {
                    Stats.ActiveSceneHandles++;
                }
                return true;
            }
        }

        internal void Untrack(IResourceHandle handle, Type assetType)
        {
            lock (_gate)
            {
                if (!_activeHandles.Remove(handle, out var node))
                    return;
                _handleOrder.Remove(node);
                if (handle is ISceneHandle)
                {
                    Stats.ActiveSceneHandles = Math.Max(0, Stats.ActiveSceneHandles - 1);
                    return;
                }

                var cacheKey = (handle.Key, assetType);
                if (_references.TryGetValue(cacheKey, out var count))
                {
                    if (count <= 1)
                        _references.Remove(cacheKey);
                    else
                        _references[cacheKey] = count - 1;
                }
                Stats.ActiveAssetHandles = Math.Max(0, Stats.ActiveAssetHandles - 1);
                if (handle is IObjectHandle<GameObject>)
                    Stats.ActiveObjectHandles = Math.Max(0, Stats.ActiveObjectHandles - 1);
            }
        }

        internal static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private async Task InitializeProviderAsync()
        {
            await _provider.InitializeAsync(CancellationToken.None);
            lock (_gate)
            {
                _providerInitialized = true;
                Stats.IsInitialized = true;
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ResourceService));
        }

        private static void ValidateKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("A resource key is required.", nameof(key));
        }

        private sealed class ActivationScope : IDisposable
        {
            private readonly ResourceService _owner;
            private int _disposed;

            public ActivationScope(ResourceService owner) => _owner = owner;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                lock (_owner._gate)
                    _owner._loadingSuspended = false;
            }
        }

        private sealed class AssetHandle<T> : IAssetHandle<T> where T : Object
        {
            private readonly ResourceService _owner;
            private readonly ResourceAssetLease<T> _lease;
            private int _released;

            public AssetHandle(ResourceService owner, string key, ResourceAssetLease<T> lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            public string Key { get; }
            public T Asset => _lease.Asset;
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                try
                {
                    _lease.Release();
                }
                finally
                {
                    _owner.Untrack(this, typeof(T));
                }
            }
        }

        private sealed class InstanceHandle : IObjectHandle<GameObject>
        {
            private readonly ResourceService _owner;
            private readonly ResourceAssetLease<GameObject> _lease;
            private int _released;

            public InstanceHandle(ResourceService owner, string key, ResourceAssetLease<GameObject> lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            public string Key { get; }
            public GameObject Instance => _lease.Asset;
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                try
                {
                    _lease.Release();
                }
                finally
                {
                    _owner.Untrack(this, typeof(GameObject));
                }
            }
        }

        private sealed class SceneHandle : ISceneHandle
        {
            private readonly ResourceService _owner;
            private readonly ResourceSceneLease _lease;
            private readonly object _gate = new();
            private Task? _unloadTask;
            private int _released;

            public SceneHandle(ResourceService owner, string key, ResourceSceneLease lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            public string Key { get; }
            public Scene Scene => _lease.Scene;
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            public Task UnloadAsync()
            {
                lock (_gate)
                {
                    if (_unloadTask != null)
                        return _unloadTask;
                    Volatile.Write(ref _released, 1);
                    _unloadTask = UnloadCoreAsync();
                    return _unloadTask;
                }
            }

            public void Dispose() => _ = ResourceService.ObserveAsync(UnloadAsync());

            private async Task UnloadCoreAsync()
            {
                try
                {
                    await _lease.Unload();
                }
                finally
                {
                    _owner.Untrack(this, typeof(Scene));
                }
            }
        }
    }
}
