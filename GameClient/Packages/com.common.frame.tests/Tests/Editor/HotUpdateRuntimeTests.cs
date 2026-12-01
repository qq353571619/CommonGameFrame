#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Performance;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Frame.Tests
{
    public sealed class HotUpdateRuntimeTests
    {
        private string? _temporaryDirectory;
        private string? _packageDirectory;
        private HotUpdatePackageStore? _store;

        [SetUp]
        public async Task SetUp()
        {
            if (CommonKernel.Instance.State is not (KernelState.Created or KernelState.Stopped))
                await CommonKernel.Instance.ShutdownAsync();
            _temporaryDirectory = Path.Combine(Path.GetTempPath(), "CommonFrameHotUpdateRuntimeTests", Guid.NewGuid().ToString("N"));
            _packageDirectory = Path.Combine(_temporaryDirectory, "package");
            Directory.CreateDirectory(_packageDirectory);
            _store = new HotUpdatePackageStore(Path.Combine(_temporaryDirectory, "store"));
        }

        [TearDown]
        public async Task TearDown()
        {
            if (CommonKernel.Instance.State is not (KernelState.Created or KernelState.Stopped))
                await CommonKernel.Instance.ShutdownAsync();
            if (_temporaryDirectory != null && Directory.Exists(_temporaryDirectory))
                Directory.Delete(_temporaryDirectory, recursive: true);
            _temporaryDirectory = null;
            _packageDirectory = null;
            _store = null;
        }

        [Test]
        public void ManifestRejectsUnknownFieldsAndUnsafeFileNames()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var manifestPath = Path.Combine(_packageDirectory!, HotUpdatePackagePaths.ManifestFileName);
            var json = File.ReadAllText(manifestPath);
            File.WriteAllText(manifestPath, json.Replace("\"SchemaVersion\": 1", "\"SchemaVersion\": 1,\n  \"Unexpected\": true"));
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));

            manifest.Assemblies[0].FileName = "../Frame.Tests.dll";
            WriteManifest(manifest);
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));
        }

        [Test]
        public void ManifestRejectsWrongSchemaTargetAndDuplicateDependencies()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var manifestPath = Path.Combine(_packageDirectory!, HotUpdatePackagePaths.ManifestFileName);
            manifest.SchemaVersion = 2;
            WriteManifest(manifest);
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));

            manifest.SchemaVersion = 1;
            manifest.Version = "1.2";
            WriteManifest(manifest);
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));

            manifest.Version = "1.0.0";
            manifest.Target = BuildTarget.iOS.ToString();
            WriteManifest(manifest);
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));

            manifest.Target = Application.platform.ToString();
            manifest.Assemblies = new[]
            {
                CreateAssembly("Frame.Tests", "RuntimeModule"),
                CreateAssembly("Game.Hot", "RuntimeModule")
            };
            manifest.Assemblies[0].Dependencies = new[] { "Game.Hot", "Game.Hot" };
            WriteManifest(manifest);
            Assert.Throws<InvalidDataException>(() => HotUpdateManifestReader.Read(manifestPath, Application.platform));
        }

        [Test]
        public void VerifierRejectsTamperedAssemblyBytes()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            File.WriteAllBytes(Path.Combine(_packageDirectory!, "Frame.Tests.dll"), new byte[] { 9, 9, 9 });

            Assert.Throws<InvalidDataException>(() => HotUpdatePackageVerifier.Verify(manifest, _packageDirectory!));
        }

        [Test]
        public void StoreRollbackRestoresPreviousAtomicPointer()
        {
            var first = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(first);
            var firstPackage = Commit(first);
            var second = CreateManifest("2.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(second);
            var secondPackage = Commit(second);
            Assert.AreEqual(secondPackage.PackageDirectory, _store!.GetActive("HotUpdate.Code")!.PackageDirectory);

            _store.Rollback("HotUpdate.Code", firstPackage);

            Assert.AreEqual(firstPackage.PackageDirectory, _store.GetActive("HotUpdate.Code")!.PackageDirectory);
        }

        [Test]
        public async Task ActivationKeepsPreviousPointerUntilKernelRestartSucceeds()
        {
            var first = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(first);
            var loader = new RecordingLoader();
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, loader);
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            var second = CreateManifest("2.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(second);
            string? activeDuringLoad = null;
            loader.BeforeLoad = _ => activeDuringLoad = _store!.GetActive("HotUpdate.Code")!.Manifest.Version;

            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            Assert.AreEqual("1.0.0", activeDuringLoad);
            Assert.AreEqual("2.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
        }

        [Test]
        public async Task RollbackFailureRestoresPointerAndPreservesActivationError()
        {
            var first = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(first);
            var loader = new RecordingLoader();
            var failRestore = false;
            var runtime = new HotUpdateRuntime(
                "HotUpdate.Code",
                () =>
                {
                    if (failRestore)
                        throw new InvalidOperationException("restore composition failed");
                    return new[] { BaseDescriptor() };
                },
                new HotUpdateRuntimeOptions
                {
                    FailurePolicy = HotUpdateFailurePolicy.FailFast,
                    AssemblyLoader = loader,
                    PackageStore = _store
                });
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            var second = CreateManifest("2.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(second);
            var activationFailure = new HotUpdateAssemblyLoadException("Frame.Tests", new InvalidOperationException("load failed"));
            loader.Failure = activationFailure;
            loader.BeforeLoad = _ => failRestore = true;
            AggregateException? caught = null;
            try
            {
                await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));
            }
            catch (AggregateException exception)
            {
                caught = exception;
            }

            Assert.IsNotNull(caught);
            CollectionAssert.Contains(caught!.InnerExceptions, activationFailure);
            Assert.That(caught.InnerExceptions.Select(exception => exception.Message), Has.Some.Contains("restore composition failed"));
            Assert.AreEqual("1.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
        }

        [Test]
        public void HybridClrLoaderFailureSnapshotIncludesAssembliesLoadedAfterFailure()
        {
            var failed = CreateAssembly("Game.Bad");
            var firstSafe = CreateAssembly("Frame.Performance");
            var secondSafe = CreateAssembly("Frame.Core");
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, failed, firstSafe, secondSafe);
            WriteManifest(manifest);
            var backend = new SelectiveBackend();
            backend.Failures.Add(failed.AssemblyName);
            var loader = new HybridClrAssemblyLoader(backend);

            var exception = Assert.Throws<HotUpdateAssemblyLoadException>(() => loader.LoadAsync(manifest, _packageDirectory!).GetAwaiter().GetResult());

            CollectionAssert.AreEquivalent(
                new[] { firstSafe.AssemblyName, secondSafe.AssemblyName },
                exception.LoadedAssemblies.Select(assembly => assembly.AssemblyName));
        }

        [Test]
        public async Task FailFastActivationRestoresRunningVersionAfterLoadFailure()
        {
            var first = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(first);
            var loader = new RecordingLoader();
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, loader);
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));
            Assert.IsTrue(CommonKernel.Instance.IsRunning);

            var second = CreateManifest("2.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(second);
            loader.Failure = new HotUpdateAssemblyLoadException("Frame.Tests", new InvalidOperationException("load failed"));

            await AssertThrowsAsync<HotUpdateAssemblyLoadException>(() => runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!)));

            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            Assert.AreEqual("1.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
            CollectionAssert.AreEquivalent(new[] { "RuntimeModule" }, runtime.Modules.Modules.Select(module => module.Id));
        }

        [Test]
        public async Task BundledFallbackLoadsBundledPackageWhenRemoteFails()
        {
            var bundledDirectory = Path.Combine(_temporaryDirectory!, "bundled");
            Directory.CreateDirectory(bundledDirectory);
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.BundledFallback, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest, bundledDirectory);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.BundledFallback, new RecordingLoader(), new HotUpdateDirectoryPackageSource(bundledDirectory));

            var result = await runtime.ActivateAsync(new FailingSource());

            Assert.IsTrue(result.Succeeded);
            Assert.IsFalse(result.Degraded);
            Assert.IsTrue(result.UsedBundledFallback);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            Assert.AreEqual("1.0.0", result.Package!.Manifest.Version);
        }

        [Test]
        public async Task ContinueWithoutOptionalFeaturesRemovesFailedModuleAndDependents()
        {
            var safe = CreateAssembly("Frame.Tests", "SafeModule", "DependentModule");
            var optional = CreateAssembly("Game.Optional", "OptionalModule");
            optional.Dependencies = new[] { "Frame.Tests" };
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures, safe, optional);
            manifest.Assemblies[0].Modules[1].Dependencies = new[] { "OptionalModule" };
            WriteManifest(manifest);
            var runtime = CreateRuntime(
                HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures,
                new RecordingLoader(new HotUpdateAssemblyLoadException(
                    "Game.Optional",
                    new InvalidOperationException("optional failed"),
                    new[] { new LoadedHotUpdateAssembly(safe.AssemblyName, safe.Sha256) })));

            var result = await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            Assert.IsTrue(result.Succeeded);
            Assert.IsTrue(result.Degraded);
            CollectionAssert.AreEquivalent(new[] { "SafeModule" }, runtime.Modules.Modules.Select(module => module.Id));
            CollectionAssert.Contains(result.RejectedModuleIds, "OptionalModule");
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            Assert.IsNull(_store!.GetActive("HotUpdate.Code"));
        }

        [Test]
        public async Task ContinueWithoutOptionalFeaturesDoesNotResurrectUnresolvedModules()
        {
            var assembly = CreateAssembly("Frame.Tests", "UnresolvedModule", "FailingOptionalModule");
            assembly.Modules[0].TypeName = "Missing.Type";
            assembly.Modules[1].TypeName = typeof(HotUpdateRuntimeTests).FullName + "+FailingOptionalModule";
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures, assembly);
            WriteManifest(manifest);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures, new RecordingLoader());

            var result = await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            Assert.IsTrue(result.Succeeded);
            Assert.IsTrue(result.Degraded);
            CollectionAssert.AreEquivalent(new[] { "UnresolvedModule", "FailingOptionalModule" }, result.RejectedModuleIds);
            Assert.IsEmpty(runtime.Modules.Modules);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            Assert.IsNull(_store!.GetActive("HotUpdate.Code"));
        }

        [Test]
        public async Task CancellationDoesNotChangeActiveVersion()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            await AssertThrowsAsync<OperationCanceledException>(() => runtime.ActivateAsync(new FailingSource(), new CancellationToken(canceled: true)));

            Assert.AreEqual("1.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
        }

        [Test]
        public async Task CancellationDuringAssemblyCopyDoesNotChangeActiveVersion()
        {
            var first = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(first);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            var second = CreateManifest("2.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(second);
            using var cancellation = new CancellationTokenSource();
            var source = new CancelDuringAssemblyCopySource(_packageDirectory!, cancellation);

            await AssertThrowsAsync<OperationCanceledException>(() => runtime.ActivateAsync(source, cancellation.Token));

            Assert.AreEqual("1.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            CollectionAssert.AreEquivalent(new[] { "RuntimeModule" }, runtime.Modules.Modules.Select(module => module.Id));
        }

        [Test]
        public async Task ActivationPublishesLifecycleEvents()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            await CommonKernel.Instance.BootstrapAsync(Array.Empty<ModuleDescriptor>());
            var events = CommonKernel.Instance.Resolve<IEventBus>();
            var names = new List<string>();
            using var checkStarted = events.Subscribe<HotUpdateCheckStarted>(_ => names.Add("check-started"));
            using var checkSucceeded = events.Subscribe<HotUpdateCheckSucceeded>(_ => names.Add("check-succeeded"));
            using var activationStarted = events.Subscribe<HotUpdateActivationStarted>(_ => names.Add("activation-started"));
            using var activationSucceeded = events.Subscribe<HotUpdateActivationSucceeded>(_ => names.Add("activation-succeeded"));
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());

            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            CollectionAssert.Contains(names, "check-started");
            CollectionAssert.Contains(names, "check-succeeded");
            CollectionAssert.Contains(names, "activation-started");
            CollectionAssert.Contains(names, "activation-succeeded");
        }

        [Test]
        public async Task CancellationAggregatesRollbackFailure()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var failRestore = false;
            var cancellation = new OperationCanceledException("cancelled");
            var loader = new RecordingLoader();
            loader.BeforeLoad = _ => failRestore = true;
            loader.Failure = cancellation;
            var runtime = new HotUpdateRuntime(
                "HotUpdate.Code",
                () =>
                {
                    if (failRestore)
                        throw new InvalidOperationException("restore composition failed");
                    return new[] { BaseDescriptor() };
                },
                new HotUpdateRuntimeOptions
                {
                    FailurePolicy = HotUpdateFailurePolicy.FailFast,
                    AssemblyLoader = loader,
                    PackageStore = _store
                });

            AggregateException caught = null;
            try
            {
                await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));
            }
            catch (AggregateException exception)
            {
                caught = exception;
            }

            Assert.IsNotNull(caught);
            CollectionAssert.Contains(caught.InnerExceptions, cancellation);
            Assert.That(
                caught.InnerExceptions.Select(exception => exception.Message),
                Has.Some.Contains("restore composition failed"));
            Assert.IsNull(_store!.GetActive("HotUpdate.Code"));
        }

        [Test]
        public void HybridClrLoaderLoadsMetadataFirstAndRejectsDifferentContentForLoadedName()
        {
            var metadataBytes = Encoding.UTF8.GetBytes("Aot.Metadata");
            var assembly = CreateAssembly("Frame.Tests", "RuntimeModule");
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, assembly);
            manifest.Metadata = new[]
            {
                new HotUpdateMetadataManifest
                {
                    AssemblyName = "Aot.Metadata",
                    FileName = "Aot.Metadata.dll",
                    Sha256 = HotUpdatePackagePaths.ComputeSha256(metadataBytes)
                }
            };
            WriteManifest(manifest);
            var assemblyPath = Path.Combine(_packageDirectory!, assembly.FileName);
            var originalAssemblyBytes = File.ReadAllBytes(assemblyPath);
            var backend = new RecordingBackend();
            var loader = new HybridClrAssemblyLoader(backend);

            var loaded = loader.LoadAsync(manifest, _packageDirectory!).GetAwaiter().GetResult();
            loader.LoadAsync(manifest, _packageDirectory!).GetAwaiter().GetResult();

            Assert.AreEqual(1, loaded.Count);
            Assert.AreEqual(new[] { "metadata:Aot.Metadata", "assembly:Frame.Tests" }, backend.Calls);
            var differentBytes = new byte[] { 4, 5, 6 };
            File.WriteAllBytes(assemblyPath, differentBytes);
            assembly.Sha256 = HotUpdatePackagePaths.ComputeSha256(differentBytes);
            Assert.Throws<HotUpdateAssemblyLoadException>(() => loader.LoadAsync(manifest, _packageDirectory!).GetAwaiter().GetResult());

            File.WriteAllBytes(assemblyPath, originalAssemblyBytes);
            assembly.Sha256 = HotUpdatePackagePaths.ComputeSha256(originalAssemblyBytes);
            var differentMetadataBytes = new byte[] { 7, 8, 9 };
            File.WriteAllBytes(Path.Combine(_packageDirectory!, manifest.Metadata[0].FileName), differentMetadataBytes);
            manifest.Metadata[0].Sha256 = HotUpdatePackagePaths.ComputeSha256(differentMetadataBytes);
            Assert.Throws<InvalidOperationException>(() => loader.LoadAsync(manifest, _packageDirectory!).GetAwaiter().GetResult());
        }

        [Test]
        public async Task ResumeLoadsActivePackageAfterKernelRestart()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());
            await runtime.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));
            await CommonKernel.Instance.ShutdownAsync();
            runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());

            var result = await runtime.ResumeAsync();

            Assert.IsNotNull(result);
            Assert.IsTrue(result!.Succeeded);
            Assert.AreEqual("1.0.0", result.Package!.Manifest.Version);
            Assert.IsTrue(CommonKernel.Instance.IsRunning);
            CollectionAssert.AreEquivalent(new[] { "RuntimeModule" }, runtime.Modules.Modules.Select(module => module.Id));
        }

        [Test]
        public async Task CorruptedActivePackageUsesBundledFallbackDuringBootstrap()
        {
            var bundledDirectory = Path.Combine(_temporaryDirectory!, "bundled");
            Directory.CreateDirectory(bundledDirectory);
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.BundledFallback, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest, bundledDirectory);
            CorruptActivePointer();
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("CorruptedHotUpdateBootstrapTests");
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(true, "HotUpdate.Code", HotUpdateFailurePolicy.BundledFallback, activateBundledPackage: true);
                bootstrap.AssemblyLoader = new RecordingLoader();
                bootstrap.PackageStore = _store;
                bootstrap.BundledPackageSource = new HotUpdateDirectoryPackageSource(bundledDirectory);

                await bootstrap.StartAsync();

                Assert.IsTrue(CommonKernel.Instance.IsRunning);
                Assert.AreEqual("1.0.0", _store!.GetActive("HotUpdate.Code")!.Manifest.Version);
                CollectionAssert.AreEquivalent(new[] { "Base", "RuntimeModule" }, bootstrap.PreparedModules.Concat(bootstrap.HotUpdateModules?.Modules ?? Array.Empty<ModuleDescriptor>()).Select(module => module.Id));
            }
            finally
            {
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task CorruptedActivePackageWithoutFallbackStillStartsBaseKernel()
        {
            CorruptActivePointer();
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("CorruptedOptionalHotUpdateBootstrapTests");
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(true, "HotUpdate.Code", HotUpdateFailurePolicy.ContinueWithoutOptionalFeatures, activateBundledPackage: false);
                bootstrap.AssemblyLoader = new RecordingLoader();
                bootstrap.PackageStore = _store;

                await bootstrap.StartAsync();

                Assert.IsTrue(CommonKernel.Instance.IsRunning);
                Assert.IsEmpty(bootstrap.HotUpdateModules?.Modules ?? Array.Empty<ModuleDescriptor>());
            }
            finally
            {
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task KernelStoppedHandlerCanRestartWithoutOldShutdownDisposingNewServices()
        {
            var kernel = CommonKernel.Instance;
            await kernel.BootstrapAsync(new[] { BaseDescriptor() });
            Task? restarted = null;
            using var subscription = kernel.Resolve<IEventBus>().Subscribe<KernelStopped>(_ =>
                restarted = kernel.BootstrapAsync(new[] { BaseDescriptor() }));

            await kernel.ShutdownAsync();
            Assert.IsNotNull(restarted);
            await restarted!;

            Assert.IsTrue(kernel.IsRunning);
            Assert.DoesNotThrow(() => kernel.Resolve<IServiceResolver>());
            Assert.IsNotNull(GameObject.Find("[Frame.Kernel]"));
        }

        [Test]
        public async Task DisabledBootstrapDoesNotConstructHotUpdateLoader()
        {
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("DisabledHotUpdateBootstrapTests");
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(false, "HotUpdate.Code", HotUpdateFailurePolicy.FailFast, activateBundledPackage: true);

                await bootstrap.StartAsync();

                Assert.IsTrue(CommonKernel.Instance.IsRunning, $"Kernel state after disabled bootstrap: {CommonKernel.Instance.State}.");
            }
            finally
            {
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task MissingHybridClrBackendFallsBackToBaseKernelWithoutDuplicateBootstrap()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.BundledFallback, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("MissingHybridClrBootstrapTests");
            var duplicateBootstrapErrors = new List<string>();
            void CaptureLog(string condition, string stackTrace, LogType type)
            {
                if (type == LogType.Exception && condition.Contains("Kernel cannot bootstrap"))
                    duplicateBootstrapErrors.Add(condition);
            }

            Application.logMessageReceived += CaptureLog;
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(true, "HotUpdate.Code", HotUpdateFailurePolicy.BundledFallback, activateBundledPackage: false);
                bootstrap.PackageStore = _store;
                bootstrap.PackageSource = new HotUpdateDirectoryPackageSource(_packageDirectory!);

                await bootstrap.StartAsync();

                Assert.IsTrue(CommonKernel.Instance.IsRunning);
                CollectionAssert.AreEquivalent(new[] { "Base" }, bootstrap.PreparedModules.Select(module => module.Id));
                Assert.IsEmpty(duplicateBootstrapErrors);
                Assert.IsNull(_store!.GetActive("HotUpdate.Code"));
            }
            finally
            {
                Application.logMessageReceived -= CaptureLog;
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task DestroyedBootstrapShutsDownKernelRecoveredAfterCancellation()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("DestroyedHotUpdateBootstrapTests");
            var loader = new BlockingLoader();
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(true, "HotUpdate.Code", HotUpdateFailurePolicy.FailFast, activateBundledPackage: false);
                bootstrap.AssemblyLoader = loader;
                bootstrap.PackageStore = _store;
                bootstrap.PackageSource = new HotUpdateDirectoryPackageSource(_packageDirectory!);
                var startup = bootstrap.StartAsync();
                await loader.Started.Task;

                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                typeof(CommonBootstrap).GetMethod("OnDestroy", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(bootstrap, null);
                loader.Release();
                await startup;

                Assert.IsFalse(CommonKernel.Instance.IsRunning);
                Assert.IsNull(_store!.GetActive("HotUpdate.Code"));
            }
            finally
            {
                loader.Release();
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                if (bootstrapObject != null)
                    UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task ConfiguredBootstrapActivatesHotPackageBeforeKernelStartup()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor> { BaseDescriptor() };
            var bootstrapObject = new GameObject("HotUpdateBootstrapTests");
            try
            {
                var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
                bootstrap.SetCatalog(catalog);
                bootstrap.ConfigureHotUpdate(true, "HotUpdate.Code", HotUpdateFailurePolicy.FailFast, activateBundledPackage: true);
                bootstrap.AssemblyLoader = new RecordingLoader();
                bootstrap.PackageStore = _store;
                bootstrap.PackageSource = new HotUpdateDirectoryPackageSource(_packageDirectory!);

                await bootstrap.StartAsync();

                Assert.IsTrue(CommonKernel.Instance.IsRunning);
                CollectionAssert.AreEquivalent(new[] { "Base", "RuntimeModule" }, bootstrap.PreparedModules.Concat(bootstrap.HotUpdateModules?.Modules ?? Array.Empty<ModuleDescriptor>()).Select(module => module.Id));
            }
            finally
            {
                if (CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                    await CommonKernel.Instance.ShutdownAsync();
                UnityEngine.Object.DestroyImmediate(bootstrapObject);
                UnityEngine.Object.DestroyImmediate(catalog);
            }
        }

        [Test]
        public async Task ActivationServicePersistsBaselineResultAndOutcome()
        {
            var manifest = CreateManifest("1.0.0", HotUpdateFailurePolicy.FailFast, CreateAssembly("Frame.Tests", "RuntimeModule"));
            WriteManifest(manifest);
            var runtime = CreateRuntime(HotUpdateFailurePolicy.FailFast, new RecordingLoader());
            var monitor = new RecordingMonitor();
            var reportDirectory = Path.Combine(_temporaryDirectory!, "reports");
            var service = new HotUpdateActivationService(runtime, monitor, new JsonPerformanceReporter(reportDirectory));

            var result = await service.ActivateAsync(new HotUpdateDirectoryPackageSource(_packageDirectory!));

            Assert.IsTrue(result.Succeeded);
            Assert.AreEqual(2, monitor.CaptureCount);
            var reportPath = Directory.GetFiles(reportDirectory, "*.json").Single();
            var snapshot = JsonUtility.FromJson<HotUpdatePerformanceSnapshot>(File.ReadAllText(reportPath));
            Assert.IsNotNull(snapshot.Baseline);
            Assert.IsNotNull(snapshot.Result);
            Assert.AreEqual("1.0.0", snapshot.Version);
            Assert.AreEqual(1, snapshot.BuildNumber);
            Assert.IsTrue(snapshot.Succeeded);
            Assert.AreEqual(1, snapshot.LoadedAssemblyCount);
            Assert.GreaterOrEqual(snapshot.DurationMilliseconds, 0d);
        }

        private static async Task AssertThrowsAsync<TException>(Func<Task> action) where TException : Exception
        {
            try
            {
                await action();
            }
            catch (TException)
            {
                return;
            }

            Assert.Fail($"Expected {typeof(TException).Name}.");
        }

        private HotUpdateRuntime CreateRuntime(
            HotUpdateFailurePolicy policy,
            IHotUpdateAssemblyLoader loader,
            IHotUpdatePackageSource? bundledSource = null)
            => new(
                "HotUpdate.Code",
                () => new[] { BaseDescriptor() },
                new HotUpdateRuntimeOptions
                {
                    FailurePolicy = policy,
                    AssemblyLoader = loader,
                    BundledPackageSource = bundledSource,
                    PackageStore = _store
                });

        private HotUpdateActivatedPackage Commit(HotUpdateManifest manifest)
        {
            var staged = _store!.CreateStagedPackage(manifest.CodePackageName);
            using (staged)
            {
                File.Copy(Path.Combine(_packageDirectory!, HotUpdatePackagePaths.ManifestFileName), staged.ManifestPath, overwrite: true);
                foreach (var file in manifest.Assemblies.Select(assembly => assembly.FileName).Concat(manifest.Metadata.Select(metadata => metadata.FileName)))
                    File.Copy(Path.Combine(_packageDirectory!, file), Path.Combine(staged.DirectoryPath, file), overwrite: true);
                return _store.Commit(staged, manifest);
            }
        }

        private void CorruptActivePointer()
        {
            var packageRoot = Path.Combine(_temporaryDirectory!, "store", "HotUpdate.Code");
            Directory.CreateDirectory(packageRoot);
            File.WriteAllText(Path.Combine(packageRoot, "active-package.txt"), "missing-version-b1");
        }

        private HotUpdateManifest CreateManifest(string version, HotUpdateFailurePolicy policy, params HotUpdateAssemblyManifest[] assemblies)
            => new()
            {
                SchemaVersion = 1,
                Version = version,
                BuildNumber = 1,
                Target = Application.platform.ToString(),
                CodePackageName = "HotUpdate.Code",
                FailurePolicy = policy.ToString(),
                Assemblies = assemblies,
                Metadata = Array.Empty<HotUpdateMetadataManifest>()
            };

        private static HotUpdateAssemblyManifest CreateAssembly(string assemblyName, params string[] moduleIds)
        {
            var bytes = Encoding.UTF8.GetBytes(assemblyName + string.Join(",", moduleIds));
            return new HotUpdateAssemblyManifest
            {
                AssemblyName = assemblyName,
                FileName = assemblyName + ".dll",
                Sha256 = HotUpdatePackagePaths.ComputeSha256(bytes),
                Dependencies = Array.Empty<string>(),
                Modules = moduleIds.Select(id => new ModuleDescriptor
                {
                    Id = id,
                    TypeName = id switch
                    {
                        "SafeModule" => typeof(HotUpdateRuntimeTests).FullName + "+SafeModule",
                        "RuntimeModule" => typeof(HotUpdateRuntimeTests).FullName + "+RuntimeModule",
                        _ => "Missing.Type"
                    },
                    AssemblyName = assemblyName,
                    Dependencies = Array.Empty<string>()
                }).ToArray()
            };
        }

        private void WriteManifest(HotUpdateManifest manifest, string? directory = null)
        {
            directory ??= _packageDirectory!;
            foreach (var assembly in manifest.Assemblies)
                File.WriteAllBytes(Path.Combine(directory, assembly.FileName), Encoding.UTF8.GetBytes(assembly.AssemblyName + string.Join(",", assembly.Modules.Select(module => module.Id))));
            foreach (var metadata in manifest.Metadata)
                File.WriteAllBytes(Path.Combine(directory, metadata.FileName), Encoding.UTF8.GetBytes(metadata.AssemblyName));
            File.WriteAllText(Path.Combine(directory, HotUpdatePackagePaths.ManifestFileName), JsonUtility.ToJson(manifest, prettyPrint: true));
        }

        private static ModuleDescriptor BaseDescriptor()
            => new()
            {
                Id = "Base",
                TypeName = typeof(HotUpdateRuntimeTests).FullName + "+BaseModule",
                AssemblyName = typeof(HotUpdateRuntimeTests).Assembly.GetName().Name
            };

        private sealed class BaseModule : ModuleBase
        {
            public override string Id => "Base";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class RuntimeModule : ModuleBase
        {
            public override string Id => "RuntimeModule";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class SafeModule : ModuleBase
        {
            public override string Id => "SafeModule";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class FailingOptionalModule : ModuleBase
        {
            public override string Id => "FailingOptionalModule";
            public override void ConfigureServices(IServiceRegistry services) { }

            public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
                => throw new InvalidOperationException("optional module initialization failed");
        }

        private sealed class RecordingLoader : IHotUpdateAssemblyLoader
        {
            private Exception? _failure;

            public Exception? Failure
            {
                get => _failure;
                set => _failure = value;
            }

            public Action<HotUpdateManifest>? BeforeLoad { get; set; }

            public RecordingLoader(Exception? failure = null) => _failure = failure;

            public Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
                HotUpdateManifest manifest,
                string packageDirectory,
                CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BeforeLoad?.Invoke(manifest);
                if (_failure != null)
                    throw _failure;
                return Task.FromResult<IReadOnlyList<LoadedHotUpdateAssembly>>(
                    manifest.Assemblies.Select(assembly => new LoadedHotUpdateAssembly(assembly.AssemblyName, assembly.Sha256)).ToArray());
            }
        }

        private sealed class BlockingLoader : IHotUpdateAssemblyLoader
        {
            private readonly TaskCompletionSource<IReadOnlyList<LoadedHotUpdateAssembly>> _completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<IReadOnlyList<LoadedHotUpdateAssembly>> LoadAsync(
                HotUpdateManifest manifest,
                string packageDirectory,
                CancellationToken cancellationToken = default)
            {
                Started.TrySetResult(true);
                return _completion.Task;
            }

            public void Release()
                => _completion.TrySetResult(Array.Empty<LoadedHotUpdateAssembly>());
        }

        private sealed class CancelDuringAssemblyCopySource : IHotUpdatePackageSource
        {
            private readonly string _packageDirectory;
            private readonly CancellationTokenSource _cancellation;

            public CancelDuringAssemblyCopySource(string packageDirectory, CancellationTokenSource cancellation)
            {
                _packageDirectory = packageDirectory;
                _cancellation = cancellation;
            }

            public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
            {
                File.Copy(Path.Combine(_packageDirectory, HotUpdatePackagePaths.ManifestFileName), destinationPath, overwrite: true);
                return Task.CompletedTask;
            }

            public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
            {
                var bytes = File.ReadAllBytes(Path.Combine(_packageDirectory, fileName));
                using var stream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write);
                var midpoint = bytes.Length / 2;
                stream.Write(bytes, 0, midpoint);
                _cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                stream.Write(bytes, midpoint, bytes.Length - midpoint);
                return Task.CompletedTask;
            }
        }

        private sealed class RecordingBackend : IHybridClrLoadBackend
        {
            public List<string> Calls { get; } = new();
            public void LoadMetadata(byte[] bytes, string assemblyName) => Calls.Add("metadata:" + assemblyName);
            public Assembly LoadAssembly(byte[] bytes, string assemblyName)
            {
                Calls.Add("assembly:" + assemblyName);
                return typeof(HotUpdateRuntimeTests).Assembly;
            }
        }

        private sealed class SelectiveBackend : IHybridClrLoadBackend
        {
            public HashSet<string> Failures { get; } = new(StringComparer.OrdinalIgnoreCase);
            public void LoadMetadata(byte[] bytes, string assemblyName) { }
            public Assembly LoadAssembly(byte[] bytes, string assemblyName)
            {
                if (Failures.Contains(assemblyName))
                    throw new InvalidOperationException("selective load failure");
                return assemblyName switch
                {
                    "Frame.Performance" => typeof(HotUpdateActivationService).Assembly,
                    "Frame.Core" => typeof(CommonKernel).Assembly,
                    _ => throw new InvalidOperationException($"Unexpected test assembly '{assemblyName}'.")
                };
            }
        }

        private sealed class RecordingMonitor : IPerformanceMonitor
        {
            public int CaptureCount { get; private set; }
            public FrameMetrics Current => default;
            public PerformanceSnapshot Capture()
            {
                CaptureCount++;
                return new PerformanceSnapshot { Metrics = Current };
            }
            public void SetBudget(PerformanceBudget budget) { }
        }

        private sealed class FailingSource : IHotUpdatePackageSource
        {
            public Task CopyManifestAsync(string destinationPath, CancellationToken cancellationToken = default)
                => throw new InvalidDataException("Remote package unavailable.");

            public Task CopyFileAsync(string fileName, string destinationPath, CancellationToken cancellationToken = default)
                => throw new InvalidDataException("Remote package unavailable.");
        }
    }
}
