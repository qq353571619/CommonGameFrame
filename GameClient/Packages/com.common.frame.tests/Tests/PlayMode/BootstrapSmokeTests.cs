#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Audio;
using Frame.Core;
using Frame.Rendering;
using Frame.Resources;
using Frame.UI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class BootstrapSmokeTests
    {
        private ModuleCatalog? _catalog;
        private float _originalTimeScale = 1f;

        [UnityTest]
        public IEnumerator DefaultInfrastructureBootsTicksAndShutsDown()
        {
            _originalTimeScale = Time.timeScale;
            _catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            var catalog = _catalog;
            catalog.Modules = new()
            {
                Module("Frame.Resources", "Frame.Resources", "Frame.Resources.ResourceModule"),
                Module("Frame.Scenes", "Frame.Scenes", "Frame.Scenes.SceneModule", "Frame.Resources"),
                Module("Frame.UI", "Frame.UI", "Frame.UI.UIModule", "Frame.Resources"),
                Module("Frame.Audio", "Frame.Audio", "Frame.Audio.AudioModule", "Frame.Resources"),
                Module("Frame.Input", "Frame.Input", "Frame.Input.InputModule"),
                Module("Frame.Data", "Frame.Data", "Frame.Data.DataModule"),
                Module("Frame.Net", "Frame.Net", "Frame.Net.NetworkModule"),
                Module("Frame.Localization", "Frame.Localization", "Frame.Localization.LocalizationModule"),
                Module("Frame.Gameplay", "Frame.Gameplay", "Frame.Gameplay.GameplayModule"),
                Module("Frame.Rendering", "Frame.Rendering", "Frame.Rendering.RenderModule"),
                Module("Frame.Performance", "Frame.Performance", "Frame.Performance.PerformanceModule")
            };

            var kernel = CommonKernel.Instance;
            var bootstrap = kernel.BootstrapAsync(catalog);
            while (!bootstrap.IsCompleted)
                yield return null;
            bootstrap.GetAwaiter().GetResult();

            Assert.IsTrue(kernel.IsRunning);
            Assert.IsNotNull(GameObject.Find("[Frame.Kernel]"));
            var audio = kernel.Resolve<IAudioService>();
            Assert.IsNotNull(audio);
            Assert.AreEqual(0, audio.ActiveVoices);
            var cameras = kernel.Resolve<ICameraService>();
            var quality = kernel.Resolve<IQualityService>();
            Assert.IsNotNull(cameras);
            Assert.IsNotNull(quality);
            Assert.IsNull(cameras.MainCamera);

            yield return null;
            Assert.Greater(kernel.Clock.UnscaledTime, 0d);

            kernel.Clock.SetTimeScale(1.5f);
            var scaledTime = kernel.Clock.TotalTime;
            var unscaledTime = kernel.Clock.UnscaledTime;
            kernel.Clock.SetPaused(true);
            yield return new WaitForSecondsRealtime(0.05f);
            Assert.AreEqual(scaledTime, kernel.Clock.TotalTime, 0.0001);
            Assert.Greater(kernel.Clock.UnscaledTime, unscaledTime);

            kernel.Shutdown();
            yield return WaitForStopped(kernel);
            Assert.IsFalse(kernel.Clock.IsPaused);
            Assert.AreEqual(1.5f, Time.timeScale, 0.0001f);
            Assert.AreEqual(0, audio.ActiveVoices);

            var restartedBootstrap = kernel.BootstrapAsync(catalog);
            while (!restartedBootstrap.IsCompleted)
                yield return null;
            restartedBootstrap.GetAwaiter().GetResult();
            Assert.IsTrue(kernel.IsRunning);
            Assert.AreNotSame(audio, kernel.Resolve<IAudioService>());
            Assert.AreNotSame(cameras, kernel.Resolve<ICameraService>());
            Assert.AreNotSame(quality, kernel.Resolve<IQualityService>());
            yield return null;
            Assert.Greater(kernel.Clock.TotalTime, 0d);
            Assert.AreEqual(1.5f, Time.timeScale, 0.0001f);
        }

        [Test]
        public void UiPushCompletingAfterDisposalReleasesItsLease()
        {
            using var events = new EventBus();
            var backend = new PendingBackend();
            using var ui = new UIService(events, backend);
            var lease = new FakeLease("UI/TestPanel");

            var push = ui.PushAsync<TestPanel>("UI/TestPanel");
            ui.Dispose();
            backend.Complete(lease);

            Assert.ThrowsAsync<ObjectDisposedException>(() => push);
            Assert.IsTrue(lease.IsReleased);
            Assert.IsNull(ui.CurrentPanel);
        }

        [UnityTearDown]
        public IEnumerator TearDown()
        {
            var kernel = CommonKernel.Instance;
            kernel.Clock.SetPaused(false);
            if (kernel.State is not (KernelState.Created or KernelState.Stopped))
            {
                kernel.Shutdown();
                yield return WaitForStopped(kernel);
            }
            Assert.IsTrue(kernel.State is KernelState.Created or KernelState.Stopped);
            Time.timeScale = _originalTimeScale;
            if (_catalog != null)
                UnityEngine.Object.DestroyImmediate(_catalog);
        }

        private static IEnumerator WaitForStopped(CommonKernel kernel)
        {
            var deadline = Time.realtimeSinceStartup + 5f;
            while (kernel.State != KernelState.Stopped && Time.realtimeSinceStartup < deadline)
                yield return null;
            Assert.AreEqual(KernelState.Stopped, kernel.State);
        }

        private static ModuleDescriptor Module(string id, string assembly, string typeName, params string[] dependencies)
            => new()
            {
                Id = id,
                AssemblyName = assembly,
                TypeName = typeName,
                Dependencies = dependencies
            };

        private sealed class TestPanel : UIPanel
        {
        }

        private sealed class PendingBackend : IUIBackend
        {
            private readonly TaskCompletionSource<IUIViewLease> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly FakeHost _pool = new("[Pool]");

            public string Id => "Fake";
            public string DefaultPanelLayer => "Default";
            public string DefaultWidgetLayer => "HUD";
            public IUIViewHost PoolRoot => _pool;

            public Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
                => _pending.Task;

            public IUIViewLease CreateHost(string name, string layerId) => throw new NotSupportedException();
            public void Complete(IUIViewLease lease) => _pending.SetResult(lease);
            public void Dispose() { }
        }

        private sealed class FakeLease : IUIViewLease
        {
            private int _released;

            public FakeLease(string name) => Host = new FakeHost(name);

            public IUIViewHost Host { get; }
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            public void Dispose() => Interlocked.Exchange(ref _released, 1);
        }

        private sealed class FakeHost : IUIViewHost
        {
            public FakeHost(string name) => Name = name;

            public object Native => this;
            public string Name { get; set; }
            public IUIViewHost? FindChild(string path) => null;
            public void SetParent(IUIViewHost? parent) { }
            public void SetActive(bool active) { }
            public void SetVisible(bool visible) { }
            public void SetInteractable(bool interactable) { }
            public void SetLayer(string layerId, int siblingOrder) { }
            public void SetLocalPosition(Vector2 position) { }
            public void SetWorldPosition(Vector3 position) { }
            public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset) { }
        }
    }
}
