#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using Frame.Resources.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class ResourceUpdateTests
    {
        private const string VersionManifestUrl = "https://example.invalid/resource-version.json";
        private const string RemoteContentBaseUrl = "https://example.invalid/content/";

        private ResourceUpdateTestProvider _provider = null!;
        private ResourceService _resources = null!;
        private ResourceUpdateService _updates = null!;
        private ResourceUpdateTestAsset _asset = null!;
        private string _packageName = string.Empty;
        private string _statePath = string.Empty;

        [SetUp]
        public void SetUp()
        {
            _packageName = $"UpdateTests_{Guid.NewGuid():N}";
            _statePath = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).StatePath;
            _asset = ScriptableObject.CreateInstance<ResourceUpdateTestAsset>();
            _provider = new ResourceUpdateTestProvider(_packageName, _asset);
            _resources = new ResourceService(_provider);
            _updates = new ResourceUpdateService(_resources, _provider, CreateConfig());
        }

        [TearDown]
        public async Task TearDown()
        {
            if (_updates != null)
                await _updates.DisposeAsync();
            if (_resources != null)
                await _resources.DisposeAsync();
            if (_asset != null)
                Object.DestroyImmediate(_asset);

            var directory = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }

        [TestCase("0.0.0", true)]
        [TestCase("1.2.3", true)]
        [TestCase("2147483647.0.0", true)]
        [TestCase("", false)]
        [TestCase("1.2", false)]
        [TestCase("1.2.3.4", false)]
        [TestCase("01.2.3", false)]
        [TestCase("1.02.3", false)]
        [TestCase("1.2.03", false)]
        [TestCase("-1.2.3", false)]
        [TestCase("1.2.3-beta", false)]
        [TestCase(" 1.2.3", false)]
        [TestCase("١.٢.٣", false)]
        public void SemanticVersionParsingIsStrict(string value, bool expected)
        {
            Assert.AreEqual(expected, ResourceVersion.TryParse(value, out _));
        }

        [Test]
        public void ReleaseOrderingUsesRevisionThenBuildThenSemanticVersion()
        {
            var baseline = CreateManifest(version: "9.0.0", buildNumber: 1, revision: 1);
            var higherRevision = CreateManifest(version: "1.0.0", buildNumber: 1, revision: 2);
            var higherBuild = CreateManifest(version: "1.0.0", buildNumber: 2, revision: 1);
            var higherVersion = CreateManifest(version: "9.0.1", buildNumber: 1, revision: 1);

            Assert.IsTrue(higherRevision.IsNewerThan(baseline));
            Assert.IsTrue(higherBuild.IsNewerThan(baseline));
            Assert.IsTrue(higherVersion.IsNewerThan(baseline));
            Assert.IsFalse(baseline.IsNewerThan(higherRevision));
        }

        [Test]
        public void ManifestReaderEnforcesImmutableIdentityAndSafeContentPath()
        {
            var manifest = CreateManifest();
            ResourceVersionManifestReader.Validate(
                manifest, ResourceBackend.YooAsset, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false);

            manifest.ContentPath = "../escape";
            Assert.Throws<InvalidDataException>(() => ResourceVersionManifestReader.Validate(
                manifest, ResourceBackend.YooAsset, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false));

            manifest = CreateManifest();
            manifest.NativeVersion = "1.0.0";
            Assert.Throws<InvalidDataException>(() => ResourceVersionManifestReader.Validate(
                manifest, ResourceBackend.YooAsset, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false));
        }

        [Test]
        public void AddressablesManifestRequiresVersionedCatalogName()
        {
            var manifest = CreateManifest(ResourceBackend.Addressables);
            manifest.MetadataFileName = "catalog.json";
            manifest.ManifestSha256 = new string('a', 64);

            Assert.Throws<InvalidDataException>(() => ResourceVersionManifestReader.Validate(
                manifest, ResourceBackend.Addressables, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false));
        }

        [Test]
        public void SameContentIgnoresPublicationTimeButNotFileHash()
        {
            var left = CreateManifest();
            var right = CreateManifest();
            right.PublishedAtUtcTicks += 1;
            Assert.IsTrue(left.SameContent(right));

            right.Files[0].Sha256 = new string('b', 64);
            right.ManifestSha256 = right.Files[0].Sha256;
            Assert.IsFalse(left.SameContent(right));
        }

        [Test]
        public void ManifestCloneDeepCopiesFileEntries()
        {
            var manifest = CreateManifest();
            var clone = manifest.Clone();

            clone.Files[0].Sha256 = new string('b', 64);

            Assert.IsFalse(ReferenceEquals(manifest, clone));
            Assert.IsFalse(ReferenceEquals(manifest.Files[0], clone.Files[0]));
            Assert.AreEqual(new string('a', 64), manifest.Files[0].Sha256);
        }

        [Test]
        public async Task CallerMutationDuringPreparationCannotChangeTheStoredRelease()
        {
            var target = CreateManifest(revision: 2);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _provider.PrepareHandler = async _ =>
            {
                entered.TrySetResult(true);
                await release.Task;
            };
            await _updates.InitializeAsync();

            var download = _updates.DownloadAsync(target);
            await entered.Task;
            target.Revision = 99;
            target.Files[0].Sha256 = new string('b', 64);
            release.TrySetResult(true);
            var result = await download;
            result.Manifest.Revision = 98;

            Assert.AreEqual(2, _provider.Prepared.Single().Revision);
            Assert.AreEqual(2, _updates.Snapshot.Available!.Revision);
            Assert.AreEqual(new string('a', 64), _updates.Snapshot.Available!.Files[0].Sha256);
        }

        [Test]
        public async Task CheckResultMutationCannotChangeTheKnownRelease()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateMutation_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ResourceVersionManifest.ManifestFileName);
            var target = CreateManifest();
            File.WriteAllText(path, target.ToJson());
            var config = CreateConfig();
            config.VersionManifestUrl = new Uri(path).AbsoluteUri;
            await using var updates = new ResourceUpdateService(_resources, _provider, config);
            try
            {
                var check = await updates.CheckForUpdatesAsync();
                check.Manifest!.Revision = 99;
                check.Manifest.Files[0].Sha256 = new string('b', 64);

                await updates.DownloadAsync();

                Assert.AreEqual(1, _provider.Prepared.Single().Revision);
                Assert.AreEqual(new string('a', 64), _provider.Prepared.Single().Files[0].Sha256);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void ManifestReaderRejectsExcessiveJsonNesting()
        {
            var json = "{\"Files\":" + new string('[', 20) + "null" + new string(']', 20) + "}";

            var exception = Assert.Throws<InvalidDataException>(() => ResourceVersionManifestReader.Read(
                json, ResourceBackend.YooAsset, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false));

            Assert.IsTrue(exception!.Message.Contains("nesting", StringComparison.Ordinal));
        }

        [Test]
        public void UpdateConfigClonePreservesTransferLimits()
        {
            var config = CreateConfig();
            config.MaximumMetadataBytes = 32 * 1024 * 1024;
            config.MaximumDownloadBytes = 2L * 1024 * 1024 * 1024;

            var clone = config.Clone();

            Assert.IsFalse(ReferenceEquals(config, clone));
            Assert.AreEqual(config.MaximumMetadataBytes, clone.MaximumMetadataBytes);
            Assert.AreEqual(config.MaximumDownloadBytes, clone.MaximumDownloadBytes);
        }

        [Test]
        public void EditorUpdatePlatformMatchesActiveBuildTarget()
        {
            Assert.AreEqual(
                ResourceUpdatePlatform.FromBuildTarget(EditorUserBuildSettings.activeBuildTarget),
                ResourceUpdatePlatform.Current);
        }

        [Test]
        public void BuiltinFileUrlsPreserveAndroidJarPaths()
        {
            var root = ResourceUpdateHttp.AppendPath("jar:file:///data/app/base.apk!/assets", "yoo");
            var path = ResourceUpdateHttp.AppendPath(root, "PackageVersion.bin");

            Assert.AreEqual("jar:file:///data/app/base.apk!/assets/yoo/PackageVersion.bin", path);
            Assert.AreEqual(path, ResourceUpdateHttp.FileUrl(path));
        }

        [Test]
        public void RedirectsCannotDowngradeHttpsToHttp()
        {
            var current = new Uri("https://example.invalid/start");

            var next = ResourceUpdateHttp.ResolveRedirect(current, "/next");
            Assert.AreEqual("https://example.invalid/next", next.AbsoluteUri);
            Assert.Throws<InvalidDataException>(() => ResourceUpdateHttp.ResolveRedirect(current, "http://example.invalid/next"));
        }

        [TestCase(1024, 1048576L, true)]
        [TestCase(536870912, 68719476736L, true)]
        [TestCase(0, 1048576L, false)]
        [TestCase(1024, 1048575L, false)]
        [TestCase(536870913, 1048576L, false)]
        [TestCase(1024, 68719476737L, false)]
        public void UpdateConfigValidatesTransferLimitBoundaries(int metadataBytes, long downloadBytes, bool expected)
        {
            var config = CreateConfig();
            config.MaximumMetadataBytes = metadataBytes;
            config.MaximumDownloadBytes = downloadBytes;

            if (expected)
                config.Validate();
            else
                Assert.Throws<InvalidOperationException>(config.Validate);
        }

        [TestCase("unknown")]
        [TestCase("duplicate")]
        [TestCase("escapedDuplicate")]
        [TestCase("leadingZero")]
        [TestCase("trailing")]
        public void ManifestReaderRejectsNonCanonicalJson(string mutation)
        {
            var json = CreateManifest().ToJson();
            json = mutation switch
            {
                "unknown" => "{\"Unexpected\":1," + json.Substring(1),
                "duplicate" => "{\"SchemaVersion\":1," + json.Substring(1),
                "escapedDuplicate" => "{\"Schema\\u0056ersion\":1," + json.Substring(1),
                "leadingZero" => json.Replace("\"BuildNumber\": 1", "\"BuildNumber\": 01"),
                _ => json + " {}"
            };

            Assert.Throws<InvalidDataException>(() => ResourceVersionManifestReader.Read(
                json, ResourceBackend.YooAsset, _packageName, ResourceUpdatePlatform.Current, string.Empty,
                checkApplicationCompatibility: false));
        }

        [Test]
        public async Task ActivationFailureRestoresBackendAndPersistedState()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);
            _provider.ActivateHandler = manifest =>
            {
                if (manifest.Revision == 2)
                    throw new InvalidOperationException("Activation probe failed.");
                return _provider.ActivateCoreAsync(manifest);
            };

            await _updates.InitializeAsync();
            await _updates.ActivateAsync(first);
            var activatedState = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsTrue(activatedState.Active!.SameContent(first));
            Assert.IsNull(activatedState.Previous);
            Assert.ThrowsAsync<InvalidOperationException>(() => _updates.ActivateAsync(second));

            Assert.IsTrue(first.SameContent(_provider.ActiveManifest!));
            Assert.IsTrue(first.SameContent(_provider.RollbackManifest!));
            var state = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsTrue(state.Active!.SameContent(first));
            Assert.IsNull(state.Previous);
            Assert.AreEqual(ResourceUpdateErrorCode.Activation, _updates.Snapshot.Error!.ErrorCode);
        }

        [Test]
        public async Task BackendRollbackFailurePreservesTargetIntentAndAggregatesErrors()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);
            _provider.ActivateHandler = manifest => manifest.Revision == 2
                ? Task.FromException(new InvalidOperationException("Activation probe failed."))
                : _provider.ActivateCoreAsync(manifest);
            _provider.RollbackHandler = _ => Task.FromException(new InvalidOperationException("Rollback probe failed."));

            await _updates.InitializeAsync();
            await _updates.ActivateAsync(first);
            Assert.ThrowsAsync<AggregateException>(() => _updates.ActivateAsync(second));

            var state = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsTrue(state.Active!.SameContent(second));
            Assert.IsTrue(state.Previous!.SameContent(first));
            Assert.IsTrue(state.PendingActivation!.SameContent(second));
            Assert.IsTrue(first.SameContent(_provider.ActiveManifest!));
            Assert.AreEqual(ResourceUpdateErrorCode.Activation, _updates.Snapshot.Error!.ErrorCode);
        }

        [Test]
        public async Task IdempotentActivationPreservesPreviousAndSkipsPrepare()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);

            await _updates.InitializeAsync();
            await _updates.ActivateAsync(first);
            await _updates.ActivateAsync(second);
            var prepareCount = _provider.Prepared.Count;
            var result = await _updates.ActivateAsync(second);

            Assert.IsFalse(result.Activated);
            Assert.AreEqual(prepareCount, _provider.Prepared.Count);
            Assert.IsTrue(first.SameContent(_updates.Snapshot.Previous!));
            Assert.IsTrue(second.SameContent(_updates.Snapshot.Active!));
        }

        [Test]
        public async Task RollbackCanMoveBackToPreviousRelease()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);

            await _updates.InitializeAsync();
            await _updates.ActivateAsync(first);
            await _updates.ActivateAsync(second);
            var result = await _updates.RollbackAsync();

            Assert.IsTrue(first.SameContent(result.Manifest));
            Assert.IsTrue(first.SameContent(_provider.ActiveManifest!));
            Assert.IsTrue(second.SameContent(_updates.Snapshot.Previous!));
            Assert.IsTrue(first.SameContent(_updates.Snapshot.Active!));
        }

        [Test]
        public async Task ExplicitDownloadProtectsAvailableCacheDuringCleanup()
        {
            var target = CreateManifest(revision: 2);
            await _updates.InitializeAsync();
            await _updates.DownloadAsync(target);
            await _updates.ClearCacheAsync();

            Assert.IsTrue(_provider.CacheKnown.Any(manifest => manifest.SameContent(target)));
            Assert.IsTrue(_provider.CacheProtected.Any(manifest => manifest.SameContent(target)));
            Assert.IsNull(_updates.Snapshot.Active);
            Assert.IsTrue(target.SameContent(_updates.Snapshot.Available!));
        }

        [Test]
        public async Task ReleaseAboveDownloadLimitIsRejectedBeforePreparation()
        {
            var target = CreateManifest();
            target.Files[0].SizeBytes = 1048577;
            target.DownloadSizeBytes = 1048577;
            var config = CreateConfig();
            config.MaximumDownloadBytes = 1048576;
            await using var updates = new ResourceUpdateService(_resources, _provider, config);
            await updates.InitializeAsync();

            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => updates.DownloadAsync(target));

            Assert.AreEqual(ResourceUpdateErrorCode.Download, exception!.ErrorCode);
            Assert.AreEqual(0, _provider.Prepared.Count);
        }

        [Test]
        public async Task ActiveHandleBlocksActivationBeforePersistingIntent()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);
            await _updates.InitializeAsync();
            await _updates.ActivateAsync(first);
            using var handle = await _resources.LoadAssetAsync<ResourceUpdateTestAsset>("asset");

            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => _updates.ActivateAsync(second));
            Assert.AreEqual(ResourceUpdateErrorCode.ActiveResources, exception!.ErrorCode);
            Assert.IsTrue(first.SameContent(_provider.ActiveManifest!));
            var persisted = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsTrue(persisted.Active!.SameContent(first));
        }

        [Test]
        public async Task PendingLoadCancellationRestoresLoadingGate()
        {
            var target = CreateManifest();
            var pendingAsset = new TaskCompletionSource<ResourceUpdateTestAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
            var prepareReached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _provider.PendingAsset = pendingAsset;
            _provider.PrepareHandler = manifest =>
            {
                prepareReached.TrySetResult(true);
                return Task.CompletedTask;
            };
            using var cancellation = new CancellationTokenSource();

            await _updates.InitializeAsync();
            var load = _resources.LoadAssetAsync<ResourceUpdateTestAsset>("pending");
            var activation = _updates.ActivateAsync(target, cancellation.Token);
            await prepareReached.Task;
            Assert.IsFalse(activation.IsCompleted);
            cancellation.Cancel();
            try
            {
                await activation;
                Assert.Fail("Activation did not observe cancellation.");
            }
            catch (OperationCanceledException)
            {
            }

            pendingAsset.SetResult(_asset);
            using var handle = await load;
            using var nextHandle = await _resources.LoadAssetAsync<ResourceUpdateTestAsset>("next");
            Assert.IsNull(_provider.ActiveManifest);
        }

        [Test]
        public async Task RejectedConcurrentActivationDoesNotReleaseTheFirstGate()
        {
            var pendingAsset = new TaskCompletionSource<ResourceUpdateTestAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _provider.PendingAsset = pendingAsset;
            _provider.PendingLoadStarted = loadStarted;
            await _updates.InitializeAsync();

            var load = _resources.LoadAssetAsync<ResourceUpdateTestAsset>("pending");
            await loadStarted.Task;
            var firstActivation = _resources.BeginActivationAsync(CancellationToken.None);
            var secondActivation = _resources.BeginActivationAsync(CancellationToken.None);
            try
            {
                await secondActivation;
                Assert.Fail("Concurrent activation was not rejected.");
            }
            catch (InvalidOperationException)
            {
            }
            Assert.ThrowsAsync<ResourceUpdateInProgressException>(() => _resources.LoadAssetAsync<ResourceUpdateTestAsset>("blocked"));

            pendingAsset.TrySetResult(_asset);
            using (var handle = await load)
            {
            }
            var activation = await firstActivation;
            Assert.ThrowsAsync<ResourceUpdateInProgressException>(() => _resources.LoadAssetAsync<ResourceUpdateTestAsset>("still-blocked"));
            activation.Dispose();
            using var nextHandle = await _resources.LoadAssetAsync<ResourceUpdateTestAsset>("next");
        }

        [Test]
        public async Task PersistedStateFailureDoesNotActivateBackend()
        {
            Directory.CreateDirectory(_statePath);
            var target = CreateManifest();

            await _updates.InitializeAsync();
            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => _updates.ActivateAsync(target));

            Assert.AreEqual(ResourceUpdateErrorCode.StatePersistence, exception!.ErrorCode);
            Assert.IsTrue(exception.InnerException is IOException);
            Assert.IsNull(_provider.ActiveManifest);
            Assert.IsNull(_updates.Snapshot.Active);
        }

        [Test]
        public async Task PersistedActiveReleaseIsRestoredOnNextInitialization()
        {
            var target = CreateManifest();
            await _updates.InitializeAsync();
            await _updates.ActivateAsync(target);

            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());
            await restored.InitializeAsync();

            Assert.IsTrue(_provider.RestoredManifest!.SameContent(target));
            Assert.IsTrue(restored.Snapshot.Active!.SameContent(target));
        }

        [Test]
        public async Task PendingActivationRestoresPreviousReleaseInsteadOfFailedTarget()
        {
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);
            var store = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName);
            store.Save(new ResourceUpdateState { Active = second, Previous = first, PendingActivation = second });
            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());

            await restored.InitializeAsync();

            Assert.IsTrue(_provider.RestoredManifest!.SameContent(first));
            Assert.IsTrue(restored.Snapshot.Active!.SameContent(first));
            var persisted = store.Load();
            Assert.IsTrue(persisted.Active!.SameContent(first));
            Assert.IsNull(persisted.Previous);
            Assert.IsNull(persisted.PendingActivation);
        }

        [Test]
        public async Task StartupRestoreRejectsNewLoadsUntilItCompletes()
        {
            var target = CreateManifest();
            new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Save(
                new ResourceUpdateState { Active = target });
            var restoreEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseRestore = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _provider.RestoreHandler = (_, _) =>
            {
                restoreEntered.TrySetResult(true);
                return releaseRestore.Task;
            };
            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());

            var initialization = restored.InitializeAsync();
            await restoreEntered.Task;
            Assert.ThrowsAsync<ResourceUpdateInProgressException>(() => _resources.LoadAssetAsync<ResourceUpdateTestAsset>("blocked"));
            releaseRestore.TrySetResult(true);
            await initialization;
            using var handle = await _resources.LoadAssetAsync<ResourceUpdateTestAsset>("restored");

            Assert.IsTrue(_provider.ActiveManifest!.SameContent(target));
            Assert.IsTrue(restored.Snapshot.Active!.SameContent(target));
        }

        [Test]
        public async Task StartupRestoreFailureRollsBackPartialActivation()
        {
            var target = CreateManifest();
            new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Save(
                new ResourceUpdateState { Active = target });
            _provider.RestoreHandler = (_, _) => Task.FromException(new InvalidOperationException("Restore probe failed."));
            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());

            await restored.InitializeAsync();

            Assert.IsNull(_provider.RollbackManifest);
            Assert.IsNull(_provider.ActiveManifest);
            Assert.IsNull(restored.Snapshot.Active);
            var persisted = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsNull(persisted.Active);
            Assert.IsNull(persisted.Previous);
            Assert.IsNull(persisted.PendingActivation);
        }

        [Test]
        public async Task StartupRestoreAndRollbackFailuresAreAggregated()
        {
            var target = CreateManifest();
            new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Save(
                new ResourceUpdateState { Active = target });
            _provider.RestoreHandler = (_, _) => Task.FromException(new InvalidOperationException("Restore probe failed."));
            _provider.RollbackHandler = _ => Task.FromException(new InvalidOperationException("Rollback probe failed."));
            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());

            var exception = Assert.ThrowsAsync<AggregateException>(() => restored.InitializeAsync());

            Assert.AreEqual(2, exception!.InnerExceptions.Count);
            Assert.IsTrue(exception.InnerExceptions[0] is InvalidOperationException);
            Assert.IsTrue(exception.InnerExceptions[1] is InvalidOperationException);
        }

        [Test]
        public async Task CanceledStartupRestoreRollsBackPartialActivation()
        {
            var target = CreateManifest();
            new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Save(
                new ResourceUpdateState { Active = target });
            var restoreEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _provider.RestoreHandler = async (_, cancellationToken) =>
            {
                restoreEntered.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            };
            await using var restored = new ResourceUpdateService(_resources, _provider, CreateConfig());
            using var cancellation = new CancellationTokenSource();

            var initialization = restored.InitializeAsync(cancellation.Token);
            await restoreEntered.Task;
            cancellation.Cancel();
            try
            {
                await initialization;
                Assert.Fail("Startup restore did not observe cancellation.");
            }
            catch (OperationCanceledException)
            {
            }

            Assert.IsNull(_provider.RollbackManifest);
            Assert.IsNull(_provider.ActiveManifest);
            var persisted = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName).Load();
            Assert.IsTrue(persisted.Active!.SameContent(target));
            Assert.IsNull(persisted.Previous);
            Assert.IsNull(persisted.PendingActivation);
        }

        [Test]
        public async Task SameIdentityWithDifferentContentIsRejected()
        {
            var known = CreateManifest(hashCharacter: 'a');
            var conflicting = CreateManifest(hashCharacter: 'b');
            await _updates.InitializeAsync();
            await _updates.DownloadAsync(known);

            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => _updates.ActivateAsync(conflicting));

            Assert.AreEqual(ResourceUpdateErrorCode.InvalidManifest, exception!.ErrorCode);
            Assert.IsNull(_provider.ActiveManifest);
        }

        [Test]
        public async Task InvalidUpdateConfigurationFailsBeforeProviderInitialization()
        {
            var config = new ResourceUpdateConfig { Enabled = true };
            await using var updates = new ResourceUpdateService(_resources, _provider, config);

            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => updates.InitializeAsync());

            Assert.AreEqual(ResourceUpdateErrorCode.ConfigurationInvalid, exception!.ErrorCode);
            Assert.AreEqual(0, _provider.InitializeCount);
        }

        [Test]
        public async Task DisabledUpdatesRejectCheckWithoutNetworkAccess()
        {
            var config = CreateConfig();
            config.Enabled = false;
            await using var updates = new ResourceUpdateService(_resources, _provider, config);
            await updates.InitializeAsync();

            var exception = Assert.ThrowsAsync<ResourceUpdateException>(() => updates.CheckForUpdatesAsync());

            Assert.AreEqual(ResourceUpdateErrorCode.Disabled, exception!.ErrorCode);
            Assert.AreEqual(1, _provider.InitializeCount);
        }

        [Test]
        public async Task LocalFileCheckDoesNotProtectAnUnpreparedCacheEntry()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateCheck_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ResourceVersionManifest.ManifestFileName);
            File.WriteAllText(path, CreateManifest().ToJson());
            var config = CreateConfig();
            config.VersionManifestUrl = new Uri(path).AbsoluteUri;
            await using var updates = new ResourceUpdateService(_resources, _provider, config);
            try
            {
                var result = await updates.CheckForUpdatesAsync();

                Assert.IsTrue(result.HasUpdate);
                Assert.IsNull(updates.Snapshot.Available);
                await updates.ClearCacheAsync();
                Assert.AreEqual(0, _provider.CacheProtected.Count);
                Assert.IsTrue(_provider.CacheKnown.Any(manifest => manifest.SameContent(result.Manifest!)));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public async Task OversizedLocalManifestIsRejectedBeforeParsing()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateLimit_{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ResourceVersionManifest.ManifestFileName);
            File.WriteAllText(path, CreateManifest().ToJson() + new string(' ', 2048));
            var config = CreateConfig();
            config.VersionManifestUrl = new Uri(path).AbsoluteUri;
            config.MaximumManifestBytes = 1024;
            await using var updates = new ResourceUpdateService(_resources, _provider, config);
            try
            {
                var exception = Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckForUpdatesAsync());

                Assert.IsTrue(exception != null);
                Assert.AreEqual(ResourceUpdateErrorCode.InvalidManifest, updates.Snapshot.Error!.ErrorCode);
                Assert.IsNull(updates.Snapshot.Available);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void StateStoreRoundTripsNullManifestPointers()
        {
            var store = new ResourceUpdateStateStore(ResourceBackend.YooAsset, _packageName);
            var first = CreateManifest(revision: 1);
            var second = CreateManifest(revision: 2);
            store.Save(new ResourceUpdateState { Active = first });

            var initial = store.Load();
            Assert.IsTrue(initial.Active!.SameContent(first));
            Assert.IsNull(initial.Previous);

            store.Save(new ResourceUpdateState { Active = second, Previous = first });
            var rollback = store.Load();
            Assert.IsTrue(rollback.Active!.SameContent(second));
            Assert.IsTrue(rollback.Previous!.SameContent(first));

            store.Save(new ResourceUpdateState { Active = second, Previous = first, PendingActivation = second });
            var pending = store.Load();
            Assert.IsTrue(pending.PendingActivation!.SameContent(second));

            store.Save(new ResourceUpdateState());
            var empty = store.Load();
            Assert.IsNull(empty.Active);
            Assert.IsNull(empty.Previous);
        }

        [TestCase("../escape")]
        [TestCase("nested/package")]
        [TestCase("..")]
        public void ProviderRegistryRejectsUnsafePackageNames(string packageName)
        {
            Assert.Throws<ArgumentException>(() => ResourceProviderRegistry.Create(ResourceBackend.YooAsset, packageName));
            Assert.Throws<ArgumentException>(() => ResourceProviderRegistry.Create(ResourceBackend.Addressables, packageName));
        }

        [Test]
        public void StateStoreRejectsPackagePathTraversal()
        {
            Assert.Throws<ArgumentException>(() => new ResourceUpdateStateStore(ResourceBackend.YooAsset, "../escape"));
        }

        [Test]
        public void PublishMovesFlatStagingToImmutableReleaseAndRefusesOverwrite()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdatePublish_{Guid.NewGuid():N}");
            var staging = Path.Combine(root, ".staging", "release");
            Directory.CreateDirectory(staging);
            File.WriteAllBytes(Path.Combine(staging, "package_1.0.0-b1-r1.json"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(staging, "bundle_alpha.bundle"), new byte[] { 4, 5, 6, 7 });
            var context = new ResourceUpdateBuildContext(
                ResourceBackend.YooAsset, _packageName, BuildTarget.StandaloneWindows64,
                "1.0.0", 1, 1, root, managedUpdates: true);
            try
            {
                var result = ResourceUpdateManifestGenerator.Publish(context, staging, "package_1.0.0-b1-r1.json");
                var release = Path.Combine(root, context.ContentPath);
                Assert.IsTrue(Directory.Exists(release));
                Assert.IsFalse(Directory.Exists(staging));
                Assert.IsFalse(File.Exists(Path.Combine(release, ResourceVersionManifest.ManifestFileName)));
                Assert.IsTrue(File.Exists(result.ManifestPath));
                Assert.IsTrue(File.Exists(Path.Combine(release, "bundle_alpha.bundle")));

                var manifest = ResourceVersionManifestReader.Read(
                    File.ReadAllText(result.ManifestPath), ResourceBackend.YooAsset, _packageName,
                    RuntimePlatform.WindowsPlayer, string.Empty, checkApplicationCompatibility: false);
                Assert.AreEqual(context.NativeVersion, manifest.NativeVersion);
                Assert.AreEqual(context.ContentPath, manifest.ContentPath);
                Assert.AreEqual(7, manifest.DownloadSizeBytes);
                CollectionAssert.AreEqual(
                    new[] { "bundle_alpha.bundle", "package_1.0.0-b1-r1.json" },
                    manifest.Files.Select(file => file.FileName).ToArray());

                var currentBeforeOverwrite = File.ReadAllBytes(result.ManifestPath);
                var secondStaging = Path.Combine(root, ".staging", "replacement");
                Directory.CreateDirectory(secondStaging);
                File.WriteAllBytes(Path.Combine(secondStaging, "package_1.0.0-b1-r1.json"), new byte[] { 9 });
                Assert.Throws<InvalidOperationException>(() => ResourceUpdateManifestGenerator.Publish(
                    context, secondStaging, "package_1.0.0-b1-r1.json"));
                CollectionAssert.AreEqual(currentBeforeOverwrite, File.ReadAllBytes(result.ManifestPath));
                Assert.IsTrue(Directory.Exists(secondStaging));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void PublishRejectsNestedFilesWithoutMovingStaging()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateNested_{Guid.NewGuid():N}");
            var staging = Path.Combine(root, ".staging", "release");
            var nested = Path.Combine(staging, "nested");
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(Path.Combine(staging, "package_1.0.0-b1-r1.json"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(nested, "bundle.bundle"), new byte[] { 2 });
            var context = new ResourceUpdateBuildContext(
                ResourceBackend.YooAsset, _packageName, BuildTarget.StandaloneWindows64,
                "1.0.0", 1, 1, root, managedUpdates: true);
            try
            {
                Assert.Throws<InvalidDataException>(() => ResourceUpdateManifestGenerator.Publish(
                    context, staging, "package_1.0.0-b1-r1.json"));
                Assert.IsTrue(Directory.Exists(staging));
                Assert.IsFalse(Directory.Exists(Path.Combine(root, context.ContentPath)));
                Assert.IsFalse(File.Exists(Path.Combine(root, ResourceVersionManifest.ManifestFileName)));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void WriteVersionManifestUsesRealFileHashesAndFullIdentity()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateHashes_{Guid.NewGuid():N}");
            var output = Path.Combine(root, "output");
            Directory.CreateDirectory(output);
            var metadata = new byte[] { 10, 20, 30 };
            var bundle = new byte[] { 40, 50 };
            File.WriteAllBytes(Path.Combine(output, "package_1.2.3-b4-r5.json"), metadata);
            File.WriteAllBytes(Path.Combine(output, "bundle.bundle"), bundle);
            var context = new ResourceUpdateBuildContext(
                ResourceBackend.YooAsset, _packageName, BuildTarget.StandaloneWindows64,
                "1.2.3", 4, 5, root, managedUpdates: true);
            try
            {
                var manifest = ResourceUpdateManifestGenerator.WriteVersionManifest(
                    context, output, "package_1.2.3-b4-r5.json");
                Assert.AreEqual("1.2.3-b4-r5", manifest.NativeVersion);
                Assert.AreEqual("1.2.3-b4-r5", manifest.ContentPath);
                Assert.AreEqual(5, manifest.DownloadSizeBytes);
                Assert.AreEqual(
                    ResourceVersionManifest.ComputeSha256(metadata),
                    manifest.Files.Single(file => file.FileName.EndsWith(".json", StringComparison.Ordinal)).Sha256);
                Assert.AreEqual(
                    ResourceVersionManifest.ComputeSha256(bundle),
                    manifest.Files.Single(file => file.FileName == "bundle.bundle").Sha256);
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        [Test]
        public void PublishCurrentManifestRejectsMismatchedBackend()
        {
            var root = Path.Combine(Application.temporaryCachePath, $"CGF_UpdateBackend_{Guid.NewGuid():N}");
            var output = Path.Combine(root, "output");
            Directory.CreateDirectory(output);
            File.WriteAllBytes(Path.Combine(output, "package_1.0.0-b1-r1.json"), new byte[] { 1 });
            var context = new ResourceUpdateBuildContext(
                ResourceBackend.YooAsset, _packageName, BuildTarget.StandaloneWindows64,
                "1.0.0", 1, 1, root, managedUpdates: true);
            try
            {
                var manifest = ResourceUpdateManifestGenerator.WriteVersionManifest(
                    context, output, "package_1.0.0-b1-r1.json");
                var addressablesContext = new ResourceUpdateBuildContext(
                    ResourceBackend.Addressables, _packageName, BuildTarget.StandaloneWindows64,
                    "1.0.0", 1, 1, root, managedUpdates: true);
                Assert.Throws<InvalidDataException>(() => ResourceUpdateManifestGenerator.PublishCurrentManifest(
                    addressablesContext, manifest));
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
        }

        private ResourceUpdateConfig CreateConfig() => new()
        {
            Enabled = true,
            VersionManifestUrl = VersionManifestUrl,
            RemoteContentBaseUrl = RemoteContentBaseUrl
        };

        private ResourceVersionManifest CreateManifest(
            ResourceBackend backend = ResourceBackend.YooAsset,
            string version = "1.0.0",
            int buildNumber = 1,
            int revision = 1,
            char hashCharacter = 'a')
        {
            var nativeVersion = ResourceVersionManifest.CreateNativeVersion(version, buildNumber, revision);
            var metadataFileName = backend == ResourceBackend.Addressables
                ? $"catalog_{nativeVersion}.json"
                : $"package_{nativeVersion}.json";
            var hash = new string(hashCharacter, 64);
            return new ResourceVersionManifest
            {
                Backend = backend.ToString(),
                PackageName = _packageName,
                Target = ResourceUpdatePlatform.Current.ToString(),
                Version = version,
                BuildNumber = buildNumber,
                Revision = revision,
                NativeVersion = nativeVersion,
                ContentPath = ResourceVersionManifest.CreateContentPath(version, buildNumber, revision),
                PublishedAtUtcTicks = DateTime.UtcNow.Ticks,
                MetadataFileName = metadataFileName,
                ManifestSha256 = hash,
                DownloadSizeBytes = 1,
                FileCount = 1,
                Files = new[]
                {
                    new ResourceVersionFile { FileName = metadataFileName, SizeBytes = 1, Sha256 = hash }
                }
            };
        }

        private sealed class ResourceUpdateTestAsset : ScriptableObject { }

        private sealed class ResourceUpdateTestProvider : IResourceProvider, IResourceUpdateProvider
        {
            private readonly Object _asset;

            public ResourceUpdateTestProvider(string packageName, Object asset)
            {
                PackageName = packageName;
                _asset = asset;
            }

            public string PackageName { get; }
            public ResourceBackend Backend => ResourceBackend.YooAsset;
            public int InitializeCount { get; private set; }
            public TaskCompletionSource<ResourceUpdateTestAsset>? PendingAsset { get; set; }
            public TaskCompletionSource<bool>? PendingLoadStarted { get; set; }
            public Func<ResourceVersionManifest, Task>? PrepareHandler { get; set; }
            public Func<ResourceVersionManifest, Task>? ActivateHandler { get; set; }
            public Func<ResourceVersionManifest, CancellationToken, Task>? RestoreHandler { get; set; }
            public Func<ResourceVersionManifest?, Task>? RollbackHandler { get; set; }
            public ResourceUpdateConfig? ConfiguredUpdate { get; private set; }
            public List<ResourceVersionManifest> Prepared { get; } = new();
            public List<ResourceVersionManifest> Activated { get; } = new();
            public ResourceVersionManifest? ActiveManifest { get; private set; }
            public ResourceVersionManifest? RollbackManifest { get; private set; }
            public ResourceVersionManifest? RestoredManifest { get; private set; }
            public List<ResourceVersionManifest> CacheKnown { get; private set; } = new();
            public List<ResourceVersionManifest> CacheProtected { get; private set; } = new();

            public void Configure(ResourceUpdateConfig config) => ConfiguredUpdate = config;

            public Task InitializeAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                InitializeCount++;
                return Task.CompletedTask;
            }

            public Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RestoredManifest = manifest;
                ActiveManifest = manifest;
                return RestoreHandler?.Invoke(manifest, cancellationToken) ?? Task.CompletedTask;
            }

            public Task PrepareAsync(
                ResourceVersionManifest manifest,
                IProgress<ResourceUpdateProgress>? progress,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Prepared.Add(manifest);
                return PrepareHandler?.Invoke(manifest) ?? Task.CompletedTask;
            }

            public Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ActivateHandler?.Invoke(manifest) ?? ActivateCoreAsync(manifest);
            }

            public Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RollbackManifest = manifest;
                return RollbackHandler?.Invoke(manifest) ?? SetActiveAsync(manifest);
            }

            public Task ClearCacheAsync(
                IReadOnlyList<ResourceVersionManifest> knownManifests,
                IReadOnlyList<ResourceVersionManifest> protectedManifests,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CacheKnown = knownManifests.ToList();
                CacheProtected = protectedManifests.ToList();
                return Task.CompletedTask;
            }

            public Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (typeof(T) != typeof(ResourceUpdateTestAsset))
                    throw new InvalidOperationException("Unsupported test asset type.");
                if (PendingAsset != null)
                    return CompletePendingAssetAsync<T>();
                return Task.FromResult(new ResourceAssetLease<T>((T)_asset, () => { }));
            }

            public Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
                => throw new NotSupportedException();

            public ValueTask DisposeAsync() => default;

            private async Task<ResourceAssetLease<T>> CompletePendingAssetAsync<T>() where T : Object
            {
                PendingLoadStarted?.TrySetResult(true);
                var asset = (T)(Object)await PendingAsset!.Task;
                return new ResourceAssetLease<T>(asset, () => { });
            }

            public Task ActivateCoreAsync(ResourceVersionManifest manifest)
            {
                Activated.Add(manifest);
                ActiveManifest = manifest;
                return Task.CompletedTask;
            }

            private Task SetActiveAsync(ResourceVersionManifest? manifest)
            {
                ActiveManifest = manifest;
                return Task.CompletedTask;
            }
        }
    }
}
