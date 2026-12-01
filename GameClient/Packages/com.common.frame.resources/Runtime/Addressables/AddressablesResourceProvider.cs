#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.Exceptions;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using UnityAddressables = UnityEngine.AddressableAssets.Addressables;
using Object = UnityEngine.Object;
using ValueTask = System.Threading.Tasks.ValueTask;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Frame.Resources.Addressables
{
    [UnityEngine.Scripting.Preserve]
    [ResourceProviderFactory(ResourceBackend.Addressables)]
    public sealed class AddressablesResourceProviderFactory : IResourceProviderFactory
    {
        public IResourceProvider Create(string packageName) => new AddressablesResourceProvider(packageName);
    }

    [UnityEngine.Scripting.Preserve]
    public sealed partial class AddressablesResourceProvider : IResourceProvider, IResourceUpdateProvider
    {
        private readonly string _packageName;

        public ResourceBackend Backend => ResourceBackend.Addressables;
        public string PackageName => _packageName;

        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Concurrent callers get the same handle without an extra reference, so this provider holds its own.
            var operation = UnityAddressables.InitializeAsync();
            UnityAddressables.ResourceManager.Acquire(operation);
            try
            {
                await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, "initialize Addressables");
                ConfigureUpdateCallbacks();
                if (_updateConfig.Enabled)
                    UnityEngine.ResourceManagement.WebRequestQueue.SetMaxConcurrentRequests(_updateConfig.MaximumConcurrency);
                lock (_updateGate)
                {
                    _initialized = true;
                    _initialState ??= new CatalogState
                    {
                        Routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Locators = GetContentLocatorInfos(null)
                    };
                }
            }
            finally
            {
                if (operation.IsValid())
                    UnityAddressables.Release(operation);
            }
        }

        public async Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            AsyncOperationHandle<T> operation = default;
            try
            {
                operation = UnityAddressables.LoadAssetAsync<T>(key);
                var asset = await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"load Addressables asset '{key}'");
                if (asset == null)
                    throw new OperationException($"Addressables returned a null asset for '{key}'.");
                var released = 0;
                return new ResourceAssetLease<T>(asset, () =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        UnityAddressables.Release(operation);
                });
            }
            catch
            {
                if (operation.IsValid())
                {
                    if (operation.IsDone)
                        UnityAddressables.Release(operation);
                    else
                        TrackLateOperation(operation, () => UnityAddressables.Release(operation));
                }
                throw;
            }
        }

        public async Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken)
        {
            AsyncOperationHandle<GameObject> operation = default;
            try
            {
                operation = UnityAddressables.InstantiateAsync(key, parent, instantiateInWorldSpace: false);
                var instance = await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"instantiate Addressables asset '{key}'");
                if (instance == null)
                    throw new OperationException($"Addressables returned a null instance for '{key}'.");
                var released = 0;
                return new ResourceAssetLease<GameObject>(instance, () =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        UnityAddressables.ReleaseInstance(operation);
                });
            }
            catch
            {
                if (operation.IsValid())
                {
                    if (operation.IsDone)
                        UnityAddressables.ReleaseInstance(operation);
                    else
                        TrackLateOperation(operation, () => UnityAddressables.ReleaseInstance(operation));
                }
                throw;
            }
        }

        public async Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            var operation = UnityAddressables.LoadSceneAsync(key, mode, activateOnLoad: true);
            try
            {
                await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"load Addressables scene '{key}'");
                var unloadStarted = 0;
                return new ResourceSceneLease(operation.Result.Scene, async () =>
                {
                    if (!operation.IsValid() || Interlocked.Exchange(ref unloadStarted, 1) != 0)
                        return;
                    try
                    {
                        await UnloadSceneAsync(operation, key);
                    }
                    catch
                    {
                        if (operation.IsValid())
                            UnityAddressables.Release(operation);
                        throw;
                    }
                });
            }
            catch (Exception loadException)
            {
                if (operation.IsValid())
                {
                    try
                    {
                        await UnloadSceneAsync(operation, key);
                    }
                    catch (Exception releaseException)
                    {
                        throw new AggregateException($"Failed to clean up Addressable scene '{key}'.", loadException, releaseException);
                    }
                }
                throw;
            }
        }

        private static async Task UnloadSceneAsync(AsyncOperationHandle<SceneInstance> operation, string key)
        {
            var unload = UnityAddressables.UnloadSceneAsync(operation, autoReleaseHandle: false);
            // 手动释放，确保卸载失败也不会泄漏场景句柄。
            try
            {
                await unload.Task;
                EnsureSucceeded(unload, $"unload Addressables scene '{key}'");
            }
            finally
            {
                if (unload.IsValid())
                    UnityAddressables.Release(unload);
                if (operation.IsValid())
                    UnityAddressables.Release(operation);
            }
        }

        public ValueTask DisposeAsync() => new(_updateDisposeTask.Value);

        private static void EnsureSucceeded(AsyncOperationHandle operation, string action)
        {
            if (!operation.IsValid())
                throw new OperationException($"Failed to {action}: the operation handle is invalid.");
            if (operation.Status != AsyncOperationStatus.Succeeded)
                throw new OperationException($"Failed to {action}.", operation.OperationException);
        }
    }
}
