#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class BootstrapPreparationTests
    {
        private ModuleCatalog? _catalog;
        private GameObject? _bootstrapObject;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            yield return StopKernel();
            RecordingExtension.Calls.Clear();
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            if (_bootstrapObject != null)
            {
                Object.DestroyImmediate(_bootstrapObject);
                _bootstrapObject = null;
            }
            yield return StopKernel();
            if (_catalog != null)
            {
                Object.DestroyImmediate(_catalog);
                _catalog = null;
            }
        }

        [Test]
        public async Task NoExtensionsPreservesBaseCatalog()
        {
            var module = Descriptor("Base", typeof(BaseModule));
            _catalog = CreateCatalog(module);

            var prepared = await BootstrapPreparation.PrepareAsync(_catalog);

            Assert.AreEqual(1, prepared.Count);
            Assert.AreSame(module, prepared[0]);
            Assert.AreEqual(1, _catalog.Modules.Count);
            Assert.IsEmpty(_catalog.BootstrapExtensions);
        }

        [Test]
        public async Task ExtensionsRunInOrderAndContributeWithoutMutatingCatalog()
        {
            var module = Descriptor("Base", typeof(BaseModule));
            _catalog = CreateCatalog(module);
            _catalog.BootstrapExtensions = new List<BootstrapExtensionDescriptor>
            {
                new() { Id = "Second", TypeName = typeof(SecondExtension).FullName!, AssemblyName = TestAssemblyName, Order = 20 },
                new() { Id = "First", TypeName = typeof(FirstExtension).FullName!, AssemblyName = TestAssemblyName, Order = 10 },
                new() { Id = "Recording", TypeName = typeof(RecordingExtension).FullName!, AssemblyName = TestAssemblyName, Order = 30 }
            };

            var prepared = await BootstrapPreparation.PrepareAsync(_catalog);

            CollectionAssert.AreEqual(new[] { "First", "Second", "RecordingExtension" }, RecordingExtension.Calls);
            CollectionAssert.AreEquivalent(new[] { "Base", "Contributed" }, prepared.Select(value => value.Id));
            Assert.AreEqual(1, _catalog.Modules.Count);
            Assert.IsEmpty(_catalog.Modules.Where(value => value.Id == "Contributed"));
        }

        [Test]
        public async Task DisabledExtensionDoesNotRun()
        {
            _catalog = CreateCatalog(Descriptor("Base", typeof(BaseModule)));
            _catalog.BootstrapExtensions.Add(new BootstrapExtensionDescriptor
            {
                Id = "Disabled",
                TypeName = typeof(RecordingExtension).FullName!,
                AssemblyName = TestAssemblyName,
                Enabled = false
            });

            var prepared = await BootstrapPreparation.PrepareAsync(_catalog);

            Assert.AreEqual(1, prepared.Count);
            Assert.IsEmpty(RecordingExtension.Calls);
        }

        [Test]
        public async Task DuplicateContributedIdIsRejected()
        {
            _catalog = CreateCatalog(Descriptor("Contributed", typeof(BaseModule)));
            _catalog.BootstrapExtensions.Add(Extension("Recording"));

            await AssertThrowsAsync<InvalidOperationException>(() => BootstrapPreparation.PrepareAsync(_catalog));
        }

        [Test]
        public async Task MissingContributedDependencyIsRejected()
        {
            _catalog = CreateCatalog();
            _catalog.BootstrapExtensions.Add(Extension("MissingDependency"));

            await AssertThrowsAsync<InvalidOperationException>(() => BootstrapPreparation.PrepareAsync(_catalog));
        }

        [Test]
        public async Task CrossLayerCycleIsRejected()
        {
            _catalog = CreateCatalog(Descriptor("Base", typeof(BaseModule), "Contributed"));
            _catalog.BootstrapExtensions.Add(Extension("DependsOnBase"));

            await AssertThrowsAsync<InvalidOperationException>(() => BootstrapPreparation.PrepareAsync(_catalog));
        }

        [Test]
        public async Task ExtensionFailurePropagates()
        {
            _catalog = CreateCatalog();
            _catalog.BootstrapExtensions.Add(Extension("Failure"));

            await AssertThrowsAsync<ApplicationException>(() => BootstrapPreparation.PrepareAsync(_catalog));
        }

        [Test]
        public async Task CanceledPreparationStopsBeforeExtensions()
        {
            _catalog = CreateCatalog();
            _catalog.BootstrapExtensions.Add(Extension("Recording"));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await AssertThrowsAsync<OperationCanceledException>(() => BootstrapPreparation.PrepareAsync(_catalog, cancellation.Token));
            Assert.IsEmpty(RecordingExtension.Calls);
        }

        [UnityTest]
        public IEnumerator PreparedDescriptorsAreReusedAcrossKernelRestart()
        {
            _catalog = CreateCatalog(Descriptor("Base", typeof(BaseModule)));
            _catalog.BootstrapExtensions.Add(Extension("Recording"));
            _bootstrapObject = new GameObject("BootstrapPreparationTests");
            var bootstrap = _bootstrapObject.AddComponent<CommonBootstrap>();
            bootstrap.SetCatalog(_catalog);
            typeof(CommonBootstrap).GetMethod("Start", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(bootstrap, null);

            var kernel = CommonKernel.Instance;
            var deadline = Time.realtimeSinceStartup + 5f;
            while (!kernel.IsRunning && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(kernel.IsRunning, $"Kernel state after bootstrap start: {kernel.State}; extension calls: {string.Join(", ", RecordingExtension.Calls)}.");
            Assert.AreEqual(1, RecordingExtension.Calls.Count);

            var prepared = (IReadOnlyList<ModuleDescriptor>)typeof(CommonBootstrap)
                .GetField("_preparedModules", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(bootstrap)!;
            yield return StopKernel();
            yield return Bootstrap(kernel, kernel.BootstrapAsync(prepared));

            Assert.IsTrue(kernel.IsRunning);
            Assert.AreEqual(1, RecordingExtension.Calls.Count);
        }

        private static ModuleCatalog CreateCatalog(params ModuleDescriptor[] modules)
        {
            var catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = new List<ModuleDescriptor>(modules);
            return catalog;
        }

        private static ModuleDescriptor Descriptor(string id, Type type, params string[] dependencies)
            => new()
            {
                Id = id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!,
                Dependencies = dependencies
            };

        private static BootstrapExtensionDescriptor Extension(string id)
            => new()
            {
                Id = id,
                TypeName = id switch
                {
                    "Recording" => typeof(RecordingExtension).FullName!,
                    "MissingDependency" => typeof(MissingDependencyExtension).FullName!,
                    "DependsOnBase" => typeof(DependsOnBaseExtension).FullName!,
                    "Failure" => typeof(FailureExtension).FullName!,
                    _ => throw new ArgumentOutOfRangeException(nameof(id))
                },
                AssemblyName = TestAssemblyName
            };

        private static string TestAssemblyName => typeof(BootstrapPreparationTests).Assembly.GetName().Name!;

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

        private static IEnumerator StopKernel()
        {
            var kernel = CommonKernel.Instance;
            if (kernel.State is KernelState.Running or KernelState.Stopping)
            {
                kernel.Shutdown();
                var deadline = Time.realtimeSinceStartup + 5f;
                while (kernel.State != KernelState.Stopped && Time.realtimeSinceStartup < deadline)
                    yield return null;
                Assert.AreEqual(KernelState.Stopped, kernel.State);
            }
        }

        private static IEnumerator Bootstrap(CommonKernel kernel, Task task)
        {
            var deadline = Time.realtimeSinceStartup + 5f;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(task.IsCompleted, "Kernel bootstrap did not complete within five seconds.");
            task.GetAwaiter().GetResult();
            Assert.IsTrue(kernel.IsRunning);
        }

        public sealed class BaseModule : ModuleBase
        {
            public override string Id => "Base";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        public sealed class ContributedModule : ModuleBase
        {
            public override string Id => "Contributed";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        public sealed class RecordingExtension : IBootstrapExtension
        {
            public static readonly List<string> Calls = new();

            public string Id => nameof(RecordingExtension);

            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Calls.Add(Id);
                return Task.FromResult(new BootstrapContribution(new[] { Descriptor("Contributed", typeof(ContributedModule)) }));
            }
        }

        public sealed class FirstExtension : IBootstrapExtension
        {
            public string Id => "First";
            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
            {
                RecordingExtension.Calls.Add(Id);
                return Task.FromResult(BootstrapContribution.Empty);
            }
        }

        public sealed class SecondExtension : IBootstrapExtension
        {
            public string Id => "Second";
            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
            {
                RecordingExtension.Calls.Add(Id);
                return Task.FromResult(BootstrapContribution.Empty);
            }
        }

        public sealed class MissingDependencyExtension : IBootstrapExtension
        {
            public string Id => nameof(MissingDependencyExtension);
            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
                => Task.FromResult(new BootstrapContribution(new[] { Descriptor("Contributed", typeof(ContributedModule), "Missing") }));
        }

        public sealed class DependsOnBaseExtension : IBootstrapExtension
        {
            public string Id => nameof(DependsOnBaseExtension);
            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
                => Task.FromResult(new BootstrapContribution(new[] { Descriptor("Contributed", typeof(ContributedModule), "Base") }));
        }

        public sealed class FailureExtension : IBootstrapExtension
        {
            public string Id => nameof(FailureExtension);
            public Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken)
                => throw new ApplicationException("Bootstrap extension failure.");
        }
    }
}
