#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class ResourceProviderTests
    {
        [Test]
        public async Task AssetHandleUsesProviderAndReleasesOnce()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            var service = new ResourceService(provider);
            try
            {
                var handle = await service.LoadAssetAsync<TestAsset>("asset");
                Assert.AreSame(asset, handle.Asset);
                Assert.AreEqual(1, service.Stats.ActiveAssetHandles);
                Assert.AreEqual(1, provider.InitializeCount);

                handle.Dispose();
                handle.Dispose();

                Assert.IsTrue(handle.IsReleased);
                Assert.AreEqual(1, provider.ReleaseCount);
                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
            }
            finally
            {
                await service.DisposeAsync();
                Object.DestroyImmediate(asset);
            }
            Assert.AreEqual(1, provider.DisposeCount);
        }

        [Test]
        public async Task PreloadLoadsDistinctKeysAndReleasesEveryLease()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            await using var service = new ResourceService(provider);
            try
            {
                await service.PreloadAsync(new[] { "first", "first", "second" });

                Assert.AreEqual(2, provider.Keys.Count);
                Assert.AreEqual(2, provider.ReleaseCount);
                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task DisposalWaitsForPendingLoadAndCleansProvider()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            provider.PendingAsset = new TaskCompletionSource<TestAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new ResourceService(provider);
            try
            {
                var load = service.LoadAssetAsync<TestAsset>("pending");

                var disposal = service.DisposeAsync().AsTask();
                Assert.IsFalse(disposal.IsCompleted);

                provider.PendingAsset.SetResult(provider.Asset);
                try
                {
                    await load;
                    Assert.Fail("Loading after disposal should fail.");
                }
                catch (ObjectDisposedException)
                {
                }
                await disposal;

                Assert.AreEqual(1, provider.ReleaseCount);
                Assert.AreEqual(1, provider.DisposeCount);
                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task InitializationFailureCanBeRetried()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset) { InitializeFailures = 1 };
            await using var service = new ResourceService(provider);
            try
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => service.InitializeAsync());
                await service.InitializeAsync();

                Assert.AreEqual(2, provider.InitializeCount);
                Assert.IsTrue(service.Stats.IsInitialized);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void PreCanceledInitializationDoesNotStartProvider()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            using var service = new ResourceService(provider);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            Assert.CatchAsync<OperationCanceledException>(() => service.InitializeAsync(cancellation.Token));
            Assert.AreEqual(0, provider.InitializeCount);

            Object.DestroyImmediate(asset);
        }

        [Test]
        public async Task ConcurrentInitializationSharesOneProviderCall()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset)
            {
                PendingInitialization = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            await using var service = new ResourceService(provider);
            try
            {
                var first = service.InitializeAsync();
                var second = service.InitializeAsync();

                Assert.AreEqual(1, provider.InitializeCount);
                provider.PendingInitialization.SetResult(true);
                await Task.WhenAll(first, second);

                Assert.AreEqual(1, provider.InitializeCount);
                Assert.IsTrue(service.Stats.IsInitialized);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task DisposalAfterInitializationFailureStillDisposesProvider()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset) { InitializeFailures = 1 };
            var service = new ResourceService(provider);
            try
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => service.InitializeAsync());
                await service.DisposeAsync();

                Assert.AreEqual(1, provider.DisposeCount);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task DisposalWithoutInitializationStillDisposesProvider()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            var service = new ResourceService(provider);
            try
            {
                await service.DisposeAsync();
                await service.DisposeAsync();

                Assert.AreEqual(1, provider.DisposeCount);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void InitializationAfterDisposalDoesNotStartProvider()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            var service = new ResourceService(provider);
            service.DisposeAsync().GetAwaiter().GetResult();

            Assert.Throws<ObjectDisposedException>(() => service.InitializeAsync());
            Assert.AreEqual(0, provider.InitializeCount);

            Object.DestroyImmediate(asset);
        }

        [Test]
        public async Task InvalidAssetLeaseIsRejectedWithoutTracking()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset) { ReturnInvalidAssetLease = true };
            await using var service = new ResourceService(provider);
            try
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => service.LoadAssetAsync<TestAsset>("invalid"));

                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
                Assert.AreEqual(0, service.Stats.PendingLoads);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task DisposalReleasesActiveHandlesInReverseAcquisitionOrder()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            var service = new ResourceService(provider);
            try
            {
                var first = await service.LoadAssetAsync<TestAsset>("first");
                var second = await service.LoadAssetAsync<TestAsset>("second");
                var third = await service.LoadAssetAsync<TestAsset>("third");

                await service.DisposeAsync();

                CollectionAssert.AreEqual(new[] { "third", "second", "first" }, provider.ReleasedKeys);
                Assert.IsTrue(first.IsReleased);
                Assert.IsTrue(second.IsReleased);
                Assert.IsTrue(third.IsReleased);
                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task SceneUnloadIsSharedAndMarksHandleReleasedImmediately()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset)
            {
                PendingSceneUnload = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
            };
            await using var service = new ResourceService(provider);
            try
            {
                var handle = await service.LoadSceneAsync("scene", LoadSceneMode.Additive);
                var first = handle.UnloadAsync();
                var second = handle.UnloadAsync();

                Assert.AreSame(first, second);
                Assert.IsTrue(handle.IsReleased);
                Assert.AreEqual(1, provider.SceneUnloadCount);

                provider.PendingSceneUnload.SetResult(true);
                await Task.WhenAll(first, second);

                Assert.AreEqual(1, provider.SceneUnloadCount);
                Assert.AreEqual(0, service.Stats.ActiveSceneHandles);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task InvalidSceneLeaseIsRejectedWithoutTracking()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset) { ReturnInvalidSceneLease = true };
            await using var service = new ResourceService(provider);
            try
            {
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    service.LoadSceneAsync("scene", LoadSceneMode.Additive));

                Assert.AreEqual(0, service.Stats.ActiveSceneHandles);
                Assert.AreEqual(0, service.Stats.PendingLoads);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public async Task LoadStatisticsTrackSuccessFailureAndCancellation()
        {
            var asset = ScriptableObject.CreateInstance<TestAsset>();
            var provider = new FakeProvider(asset);
            await using var service = new ResourceService(provider);
            try
            {
                using (var cancellation = new CancellationTokenSource())
                {
                    cancellation.Cancel();
                    Assert.CatchAsync<OperationCanceledException>(() =>
                        service.LoadAssetAsync<TestAsset>("canceled", cancellation.Token));
                }

                var first = await service.LoadAssetAsync<TestAsset>("asset");
                var second = await service.LoadAssetAsync<TestAsset>("asset");
                Assert.ThrowsAsync<InvalidCastException>(() => service.LoadAssetAsync<AudioClip>("wrong-type"));

                Assert.AreEqual(4, service.Stats.TotalLoads);
                Assert.AreEqual(1, service.Stats.CacheHits);
                Assert.AreEqual(2, service.Stats.CacheMisses);
                Assert.AreEqual(1, service.Stats.FailedLoads);
                Assert.AreEqual(1, service.Stats.CanceledLoads);
                Assert.AreEqual(0, service.Stats.PendingLoads);
                Assert.AreEqual(2, service.Stats.ActiveAssetHandles);

                first.Dispose();
                second.Dispose();
                Assert.AreEqual(0, service.Stats.ActiveAssetHandles);
            }
            finally
            {
                Object.DestroyImmediate(asset);
            }
        }

        [Test]
        public void RegistryCreatesEveryCompiledBackend()
        {
            foreach (var backend in ResourceProviderRegistry.AvailableBackends)
            {
                var provider = ResourceProviderRegistry.Create(backend, "TestPackage");
                Assert.AreEqual(backend, provider.Backend);
                provider.DisposeAsync().GetAwaiter().GetResult();
            }
        }

        [Test]
        public void DefaultProviderUsesConfiguredBackend()
        {
            var config = ResourceProviderConfig.Load();
            var configuredBackend = config?.Backend;
            if (configuredBackend is not { } backend || !ResourceProviderRegistry.AvailableBackends.Contains(backend))
            {
                Assert.Ignore("No compiled provider matches the project's resource backend configuration.");
                return;
            }

            var provider = ResourceProviderRegistry.CreateDefault();
            try
            {
                Assert.AreEqual(backend, provider.Backend);
            }
            finally
            {
                provider.DisposeAsync().GetAwaiter().GetResult();
            }
        }

        [Test]
        public void RegistryRejectsUnknownBackend()
        {
            Assert.Throws<InvalidOperationException>(() =>
                ResourceProviderRegistry.Create((ResourceBackend)int.MaxValue, "TestPackage"));
        }

        private sealed class TestAsset : ScriptableObject { }

        private sealed class FakeProvider : IResourceProvider
        {
            private readonly Object _asset;

            public FakeProvider(Object asset) => _asset = asset;
            public TestAsset Asset => (TestAsset)_asset;
            public TaskCompletionSource<TestAsset>? PendingAsset { get; set; }
            public TaskCompletionSource<bool>? PendingInitialization { get; set; }
            public TaskCompletionSource<bool>? PendingSceneUnload { get; set; }
            public List<string> Keys { get; } = new();
            public List<string> ReleasedKeys { get; } = new();
            public int InitializeFailures { get; set; }
            public int InitializeCount { get; private set; }
            public int ReleaseCount { get; private set; }
            public int DisposeCount { get; private set; }
            public int SceneUnloadCount { get; private set; }
            public bool ReturnInvalidAssetLease { get; set; }
            public bool ReturnInvalidSceneLease { get; set; }
            public ResourceBackend Backend => ResourceBackend.YooAsset;

            public Task InitializeAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InitializeCount++;
                if (InitializeFailures > 0)
                {
                    InitializeFailures--;
                    return Task.FromException(new InvalidOperationException("Probe initialization failed."));
                }
                return PendingInitialization?.Task ?? Task.CompletedTask;
            }

            public Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
            {
                Keys.Add(key);
                if (ReturnInvalidAssetLease && typeof(T) == typeof(TestAsset))
                    return Task.FromResult(default(ResourceAssetLease<T>));
                if (typeof(T) == typeof(TestAsset) && PendingAsset != null)
                    return CompletePendingAsync<T>();
                return Task.FromResult(CreateLease<T>(key));
            }

            public Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
            {
                if (key != "scene")
                    throw new InvalidOperationException("Unknown scene.");
                if (ReturnInvalidSceneLease)
                    return Task.FromResult(default(ResourceSceneLease));
                return Task.FromResult(new ResourceSceneLease(SceneManager.GetActiveScene(), async () =>
                {
                    SceneUnloadCount++;
                    if (PendingSceneUnload != null)
                        await PendingSceneUnload.Task;
                }));
            }

            public ValueTask DisposeAsync()
            {
                DisposeCount++;
                return default;
            }

            private ResourceAssetLease<T> CreateLease<T>(string key) where T : Object
                => new((T)_asset, () =>
                {
                    ReleaseCount++;
                    ReleasedKeys.Add(key);
                });

            private async Task<ResourceAssetLease<T>> CompletePendingAsync<T>() where T : Object
            {
                var asset = (T)(Object)await PendingAsset!.Task;
                return CreateLease<T>(Keys[^1]);
            }
        }
    }
}
