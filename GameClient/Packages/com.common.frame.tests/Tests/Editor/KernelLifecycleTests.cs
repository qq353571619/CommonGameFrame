#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class KernelLifecycleTests
    {
        private ModuleCatalog? _catalog;

        [UnitySetUp]
        public IEnumerator SetUp()
        {
            var kernel = CommonKernel.Instance;
            kernel.Clock.SetPaused(false);
            if (kernel.State is KernelState.Running or KernelState.Stopping)
            {
                kernel.Shutdown();
                yield return WaitForStopped(kernel);
            }
            Assert.IsTrue(kernel.State is KernelState.Created or KernelState.Stopped);
            FailureModule.Last = null;
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            var kernel = CommonKernel.Instance;
            kernel.Clock.SetPaused(false);
            if (kernel.State is KernelState.Running or KernelState.Stopping)
            {
                kernel.Shutdown();
                yield return WaitForStopped(kernel);
            }
            Assert.IsTrue(kernel.State is KernelState.Created or KernelState.Stopped);
            FailureModule.Last = null;
            if (_catalog != null)
            {
                Object.DestroyImmediate(_catalog);
                _catalog = null;
            }
        }

        [Test]
        public void TopologicalSortOrdersDependencyLayersStably()
        {
            var descriptors = new[]
            {
                Descriptor("D", typeof(DModule), 20, "B"),
                Descriptor("A", typeof(AModule), 0, "B"),
                Descriptor("C", typeof(CModule), 10),
                Descriptor("B", typeof(BModule), 10)
            };

            var modules = ModuleGraph.Resolve(descriptors);

            Assert.AreEqual(new[] { "B", "C", "A", "D" }, modules.Select(module => module.Id).ToArray());
        }

        [Test]
        public void GameClockRestoresPausedTimeScaleAndUsesUpdatedResumeValue()
        {
            var originalTimeScale = Time.timeScale;
            var clock = new GameClock();
            try
            {
                Time.timeScale = 2.5f;
                clock.SetTimeScale(2.5f);
                clock.SetPaused(true);
                clock.SetPaused(true);

                Assert.IsTrue(clock.IsPaused);
                Assert.AreEqual(0f, Time.timeScale);

                clock.SetTimeScale(3.5f);
                Assert.AreEqual(0f, Time.timeScale);
                clock.SetPaused(false);

                Assert.IsFalse(clock.IsPaused);
                Assert.AreEqual(3.5f, Time.timeScale);
                clock.SetPaused(false);
                Assert.AreEqual(3.5f, Time.timeScale);
            }
            finally
            {
                Time.timeScale = originalTimeScale;
            }
        }

        [UnityTest]
        public IEnumerator BootstrapPumpsMainThreadWhileInitializing()
        {
            var kernel = CommonKernel.Instance;
            var catalog = CreateCatalog(Descriptor("Core.Tests.MainThreadInitialization", typeof(MainThreadInitializationModule)));
            var bootstrap = kernel.BootstrapAsync(catalog);

            yield return WaitForCompletion(bootstrap, "Bootstrap");
            bootstrap.GetAwaiter().GetResult();

            Assert.IsTrue(kernel.IsRunning);
            Assert.AreEqual(42, kernel.Resolve<InitializationProbe>().Result);
        }

        [UnityTest]
        public IEnumerator BootstrapFailureRethrowsOriginalExceptionAfterCleanup()
        {
            LogAssert.Expect(LogType.Exception, new Regex("One or more modules failed during shutdown"));
            LogAssert.Expect(LogType.Exception, new Regex("Original startup failure"));
            var kernel = CommonKernel.Instance;
            var catalog = CreateCatalog(Descriptor("Core.Tests.Failure", typeof(FailureModule)));
            var bootstrap = kernel.BootstrapAsync(catalog);

            yield return WaitForCompletion(bootstrap, "Failed bootstrap");
            Exception? caught = null;
            try
            {
                bootstrap.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                caught = exception;
            }

            var module = FailureModule.Last;
            Assert.IsNotNull(module);
            Assert.AreSame(module!.StartupException, caught);
            StringAssert.Contains("InitializeAsync", caught!.StackTrace);
            Assert.IsTrue(module.ShutdownAttempted);
            Assert.AreEqual(KernelState.Stopped, kernel.State);
        }

        [UnityTest]
        public IEnumerator KernelStoppedIsPublishedBeforeServicesAreDisposed()
        {
            var kernel = CommonKernel.Instance;
            var catalog = CreateCatalog(Descriptor("Core.Tests.Stopped", typeof(StoppedModule)));
            var bootstrap = kernel.BootstrapAsync(catalog);

            yield return WaitForCompletion(bootstrap, "Bootstrap");
            bootstrap.GetAwaiter().GetResult();
            var probe = kernel.Resolve<StopProbe>();

            var shutdown = kernel.ShutdownAsync();
            Assert.IsTrue(shutdown.IsCompleted);
            shutdown.GetAwaiter().GetResult();

            Assert.AreEqual(1, probe.EventCount);
            Assert.IsTrue(probe.ServiceAvailableDuringEvent);
            Assert.IsTrue(probe.IsDisposed);
            Assert.Throws<ObjectDisposedException>(() => kernel.Resolve<StopProbe>());
        }

        [UnityTest]
        public IEnumerator ShutdownStartsWithoutBlockingAndFinishesAsynchronously()
        {
            var kernel = CommonKernel.Instance;
            var catalog = CreateCatalog(Descriptor("Core.Tests.AsyncShutdown", typeof(AsyncShutdownModule)));
            var bootstrap = kernel.BootstrapAsync(catalog);

            yield return WaitForCompletion(bootstrap, "Bootstrap");
            bootstrap.GetAwaiter().GetResult();
            var probe = kernel.Resolve<AsyncShutdownProbe>();

            var stopwatch = Stopwatch.StartNew();
            kernel.Shutdown();
            stopwatch.Stop();

            Assert.Less(stopwatch.Elapsed, TimeSpan.FromSeconds(1f));
            Assert.AreEqual(KernelState.Stopping, kernel.State);
            Assert.IsTrue(probe.ShutdownEntered);
            Assert.IsFalse(probe.ShutdownCompleted);
            Assert.IsNotNull(GameObject.Find("[Frame.Kernel]"));
            Assert.DoesNotThrow(kernel.Shutdown);

            var deadline = Time.realtimeSinceStartup + 5f;
            while (kernel.State != KernelState.Stopped && Time.realtimeSinceStartup < deadline)
                yield return null;

            Assert.AreEqual(KernelState.Stopped, kernel.State);
            Assert.IsTrue(probe.ShutdownCompleted);
        }

        private ModuleCatalog CreateCatalog(params ModuleDescriptor[] descriptors)
        {
            _catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            _catalog.Modules = new List<ModuleDescriptor>(descriptors);
            return _catalog;
        }

        private static ModuleDescriptor Descriptor(string id, Type type, int order = 0, params string[] dependencies)
            => new()
            {
                Id = id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!,
                InitializeOrder = order,
                Dependencies = dependencies
            };

        private static IEnumerator WaitForCompletion(Task task, string operation)
        {
            var deadline = Time.realtimeSinceStartup + 5f;
            while (!task.IsCompleted && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.IsTrue(task.IsCompleted, $"{operation} did not complete within five seconds.");
        }

        private static IEnumerator WaitForStopped(CommonKernel kernel)
        {
            var deadline = Time.realtimeSinceStartup + 5f;
            while (kernel.State != KernelState.Stopped && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.AreEqual(KernelState.Stopped, kernel.State);
        }

        private sealed class InitializationProbe
        {
            public int Result { get; set; }
        }

        private sealed class MainThreadInitializationModule : ModuleBase
        {
            public override string Id => "Core.Tests.MainThreadInitialization";
            public override void ConfigureServices(IServiceRegistry services)
                => services.RegisterInstance(new InitializationProbe());

            public override async Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
            {
                var probe = services.Resolve<InitializationProbe>();
                probe.Result = await MainThread.RunAsync(() => Task.FromResult(42));
            }
        }

        private sealed class FailureModule : ModuleBase
        {
            public static FailureModule? Last { get; set; }

            public FailureModule() => Last = this;

            public override string Id => "Core.Tests.Failure";
            public Exception StartupException { get; } = new InvalidOperationException("Original startup failure.");
            public Exception ShutdownException { get; } = new ApplicationException("Shutdown cleanup failure.");
            public bool ShutdownAttempted { get; private set; }
            public override void ConfigureServices(IServiceRegistry services) { }

            public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
                => throw StartupException;

            public override Task ShutdownAsync(CancellationToken cancellationToken)
            {
                ShutdownAttempted = true;
                throw ShutdownException;
            }
        }

        private sealed class StopProbe : IDisposable
        {
            public int EventCount { get; set; }
            public bool ServiceAvailableDuringEvent { get; set; }
            public bool IsDisposed { get; private set; }
            public void Dispose() => IsDisposed = true;
        }

        private sealed class StoppedModule : ModuleBase
        {
            private readonly StopProbe _probe = new();

            public override string Id => "Core.Tests.Stopped";
            public override void ConfigureServices(IServiceRegistry services)
                => services.RegisterInstance(_probe);

            public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
            {
                services.Resolve<IEventBus>().Subscribe<KernelStopped>(_ =>
                {
                    var resolved = services.Resolve<StopProbe>();
                    _probe.EventCount++;
                    _probe.ServiceAvailableDuringEvent = ReferenceEquals(resolved, _probe) && !_probe.IsDisposed;
                });
                return Task.CompletedTask;
            }
        }

        private sealed class AsyncShutdownProbe
        {
            public bool ShutdownEntered { get; set; }
            public bool ShutdownCompleted { get; set; }
        }

        private sealed class AsyncShutdownModule : ModuleBase
        {
            private readonly AsyncShutdownProbe _probe = new();

            public override string Id => "Core.Tests.AsyncShutdown";
            public override void ConfigureServices(IServiceRegistry services)
                => services.RegisterInstance(_probe);

            public override async Task ShutdownAsync(CancellationToken cancellationToken)
            {
                _probe.ShutdownEntered = true;
                await MainThread.RunAsync(() => Task.FromResult(true));
                _probe.ShutdownCompleted = true;
            }
        }

        private sealed class AModule : ModuleBase
        {
            public override string Id => "A";
            public override int InitializeOrder => 0;
            public override IReadOnlyList<string> Dependencies => new[] { "B" };
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class BModule : ModuleBase
        {
            public override string Id => "B";
            public override int InitializeOrder => 10;
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class CModule : ModuleBase
        {
            public override string Id => "C";
            public override int InitializeOrder => 10;
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        private sealed class DModule : ModuleBase
        {
            public override string Id => "D";
            public override int InitializeOrder => 20;
            public override IReadOnlyList<string> Dependencies => new[] { "B" };
            public override void ConfigureServices(IServiceRegistry services) { }
        }
    }
}
