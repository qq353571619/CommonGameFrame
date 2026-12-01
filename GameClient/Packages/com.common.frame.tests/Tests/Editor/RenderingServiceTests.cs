#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Rendering;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class RenderingServiceTests
    {
        [OneTimeSetUp]
        public void InitializeMainThread() => MainThread.Initialize();

        [Test]
        public void SwitchingCamerasPreservesGameObjectActivation()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);

                service.SetActive("b");

                Assert.IsTrue(firstObject.activeSelf);
                Assert.IsTrue(secondObject.activeSelf);
                Assert.IsFalse(first.enabled);
                Assert.IsTrue(second.enabled);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void RegisteringAnInactiveCameraDisablesIt()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);

                Assert.IsTrue(first.enabled);
                Assert.IsFalse(second.enabled);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void UnregisteringActiveCameraDisablesItBeforeSelectingFallback()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                service.SetActive("b");

                service.Unregister("b");

                Assert.AreEqual("a", service.ActiveCameraId);
                Assert.IsTrue(first.enabled);
                Assert.IsFalse(second.enabled);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void ReplacingActiveCameraDisablesPreviousCamera()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            var replacementObject = CreateCameraObject("Camera Replacement");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                var replacement = replacementObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                service.SetActive("b");

                service.Register("b", replacement);

                Assert.AreSame(replacement, service.MainCamera);
                Assert.IsTrue(replacement.enabled);
                Assert.IsFalse(second.enabled);
                Assert.IsFalse(first.enabled);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
                Object.DestroyImmediate(replacementObject);
            }
        }

        [Test]
        public void ReRegisteringTheActiveCameraReactivatesOnlyThatCamera()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                service.SetActive("b");
                second.enabled = false;

                service.Register("b", second);

                Assert.IsTrue(secondObject.activeSelf);
                Assert.IsTrue(second.enabled);
                Assert.IsFalse(first.enabled);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void UnregisteringTheLastCameraRestoresItsOriginalState()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var cameraObject = CreateCameraObject("Camera");
            try
            {
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = true;
                service.Register("main", camera);

                service.Unregister("main");

                Assert.IsTrue(camera.enabled);
                Assert.IsNull(service.MainCamera);
                Assert.AreEqual(string.Empty, service.ActiveCameraId);
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
            }
        }

        [Test]
        public void DisposingRestoresOriginalCameraStatesAndIsIdempotent()
        {
            using var events = new EventBus();
            var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                first.enabled = true;
                second.enabled = true;
                service.Register("a", first);
                service.Register("b", second);

                service.Dispose();
                service.Dispose();

                Assert.IsTrue(first.enabled);
                Assert.IsTrue(second.enabled);
                Assert.IsNull(service.MainCamera);
                Assert.AreEqual(0, service.RegisteredCameraCount);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void DestroyedActiveCameraFallsBackWithoutDestroyingGameObjects()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                service.SetActive("b");
                Object.DestroyImmediate(secondObject);

                Assert.AreSame(first, service.MainCamera);
                Assert.AreEqual("a", service.ActiveCameraId);
                Assert.IsTrue(firstObject.activeSelf);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                if (secondObject != null)
                    Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void LateUpdatePrunesDestroyedActiveCameras()
        {
            using var events = new EventBus();
            var ticks = new TickDispatcher();
            using var service = new CameraService(events, ticks);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                service.SetActive("b");
                Object.DestroyImmediate(secondObject);

                ticks.Dispatch(TickPhase.LateUpdate, 0f);

                Assert.AreEqual("a", service.ActiveCameraId);
                Assert.AreSame(first, service.MainCamera);
                Assert.AreEqual(1, service.RegisteredCameraCount);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                if (secondObject != null)
                    Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void ACameraCannotBeRegisteredUnderTwoIdentifiers()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var cameraObject = CreateCameraObject("Camera");
            try
            {
                var camera = cameraObject.GetComponent<Camera>();
                service.Register("a", camera);

                Assert.Throws<InvalidOperationException>(() => service.Register("b", camera));
                Assert.AreEqual(1, service.RegisteredCameraCount);
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
            }
        }

        [Test]
        public void CameraEventsArePublishedOnlyWhenTheActiveCameraChanges()
        {
            using var events = new EventBus();
            using var service = new CameraService(events);
            var firstObject = CreateCameraObject("Camera A");
            var secondObject = CreateCameraObject("Camera B");
            var changes = new List<ActiveCameraChanged>();
            using var subscription = events.Subscribe<ActiveCameraChanged>(changes.Add);
            try
            {
                var first = firstObject.GetComponent<Camera>();
                var second = secondObject.GetComponent<Camera>();
                service.Register("a", first);
                service.Register("b", second);
                changes.Clear();

                service.SetActive("b");
                service.SetActive("b");

                Assert.AreEqual(1, changes.Count);
                Assert.AreEqual("b", changes[0].CameraId);
                Assert.AreSame(second, changes[0].Camera);
            }
            finally
            {
                Object.DestroyImmediate(firstObject);
                Object.DestroyImmediate(secondObject);
            }
        }

        [Test]
        public void CameraOperationsThrowAfterDisposal()
        {
            using var events = new EventBus();
            var service = new CameraService(events);
            service.Dispose();

            Assert.Throws<ObjectDisposedException>(() => service.Get("main"));
            Assert.Throws<ObjectDisposedException>(() => service.SetActive("main"));
            Assert.Throws<ObjectDisposedException>(() => service.PruneDestroyedCameras());
        }

        [Test]
        public void DesktopPresetsSelectDesktopQualityLevels()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);

            service.ApplyPreset(RenderPreset.DesktopHigh);
            Assert.AreEqual(1, settings.QualityLevel);
            Assert.AreEqual(-1, settings.TargetFrameRate);
            Assert.AreEqual(1, settings.VSyncCount);

            service.ApplyPreset(RenderPreset.DesktopBalanced);
            Assert.AreEqual(1, settings.QualityLevel);
            Assert.AreEqual(60, settings.TargetFrameRate);
            Assert.AreEqual(0, settings.VSyncCount);
        }

        [Test]
        public void MobilePresetsSelectMobileQualityLevels()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);

            service.ApplyPreset(RenderPreset.MobileBalanced);
            Assert.AreEqual(0, settings.QualityLevel);
            Assert.AreEqual(60, settings.TargetFrameRate);
            Assert.AreEqual(0, settings.VSyncCount);

            service.ApplyPreset(RenderPreset.MobilePerformance);
            Assert.AreEqual(0, settings.QualityLevel);
            Assert.AreEqual(30, settings.TargetFrameRate);
            Assert.AreEqual(0, settings.VSyncCount);
        }

        [Test]
        public void NamedQualityLevelsArePreferredOverIndices()
        {
            var settings = new FakeRenderSettings("Low", "Medium", "High", "Ultra");
            using var service = new QualityService(settings);

            service.ApplyPreset(RenderPreset.DesktopHigh);
            Assert.AreEqual(3, settings.QualityLevel);

            service.ApplyPreset(RenderPreset.DesktopBalanced);
            Assert.AreEqual(1, settings.QualityLevel);

            service.ApplyPreset(RenderPreset.MobilePerformance);
            Assert.AreEqual(0, settings.QualityLevel);
        }

        [Test]
        public void TargetFrameRateCoordinatesVSync()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);

            service.SetTargetFrameRate(120);
            Assert.AreEqual(120, settings.TargetFrameRate);
            Assert.AreEqual(0, settings.VSyncCount);

            service.SetTargetFrameRate(-1);
            Assert.AreEqual(-1, settings.TargetFrameRate);
            Assert.AreEqual(1, settings.VSyncCount);
        }

        [Test]
        public void ResolutionUsesTheRequestedWindowMode()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);

            service.SetResolution(1280, 720, false);
            Assert.AreEqual(1280, settings.ScreenWidth);
            Assert.AreEqual(720, settings.ScreenHeight);
            Assert.AreEqual(FullScreenMode.Windowed, settings.FullScreenMode);

            service.SetResolution(1920, 1080, true);
            Assert.AreEqual(FullScreenMode.FullScreenWindow, settings.FullScreenMode);
        }

        [Test]
        public void InvalidQualityInputsDoNotMutateSettings()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);
            var before = settings.Capture();

            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetQualityLevel(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetQualityLevel(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetTargetFrameRate(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetTargetFrameRate(-2));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetResolution(0, 1080, true));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.SetResolution(1920, -1, false));
            Assert.Throws<ArgumentOutOfRangeException>(() => service.ApplyPreset((RenderPreset)99));

            Assert.AreEqual(before, settings.Capture());
        }

        [Test]
        public void FailedPresetRestoresThePreviousSettings()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            using var service = new QualityService(settings);
            var before = settings.Capture();
            settings.FailNextTargetFrameRateWrite = true;

            Assert.Throws<InvalidOperationException>(() => service.ApplyPreset(RenderPreset.DesktopHigh));

            Assert.AreEqual(before, settings.Capture());
        }

        [Test]
        public void QualityDisposeAndResetRestoreCapturedSettings()
        {
            var settings = new FakeRenderSettings("Mobile", "PC");
            var service = new QualityService(settings);
            var initial = settings.Capture();
            service.ApplyPreset(RenderPreset.MobilePerformance);
            service.SetResolution(1280, 720, false);

            service.Reset();
            Assert.AreEqual(initial, settings.Capture());

            service.ApplyPreset(RenderPreset.DesktopHigh);
            service.Dispose();
            service.Dispose();
            Assert.AreEqual(initial, settings.Capture());
        }

        [Test]
        public async Task RenderModuleShutdownDisposesResolvedCameraServiceEvenWhenCanceled()
        {
            using var events = new EventBus();
            using var services = new ServiceContainer();
            var ticks = new TickDispatcher();
            services.RegisterInstance<IEventBus>(events);
            services.RegisterInstance<ITickable>(ticks);
            services.RegisterFactory<TickDispatcher>(() => ticks);
            var module = new RenderModule();
            module.ConfigureServices(services);
            var cameras = (CameraService)services.Resolve<ICameraService>();
            var cameraObject = CreateCameraObject("Camera");
            try
            {
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = true;
                cameras.Register("main", camera);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();

                Assert.ThrowsAsync<OperationCanceledException>(() => module.ShutdownAsync(cancellation.Token));

                Assert.IsTrue(camera.enabled);
                Assert.Throws<ObjectDisposedException>(() => cameras.SetActive("main"));
            }
            finally
            {
                Object.DestroyImmediate(cameraObject);
            }
        }

        private static GameObject CreateCameraObject(string name)
        {
            var gameObject = new GameObject(name);
            gameObject.AddComponent<Camera>().enabled = false;
            return gameObject;
        }

        private sealed class FakeRenderSettings : IRenderSettings
        {
            private readonly string[] _qualityLevelNames;
            private int _screenWidth = 1920;
            private int _screenHeight = 1080;
            private int _targetFrameRate = -1;
            private bool _failNextTargetFrameRateWrite;

            public FakeRenderSettings(params string[] qualityLevelNames)
            {
                _qualityLevelNames = qualityLevelNames;
                QualityLevel = Math.Max(0, qualityLevelNames.Length - 1);
            }

            public IReadOnlyList<string> QualityLevelNames => _qualityLevelNames;
            public int QualityLevel { get; set; }
            public int TargetFrameRate
            {
                get => _targetFrameRate;
                set
                {
                    if (_failNextTargetFrameRateWrite)
                    {
                        _failNextTargetFrameRateWrite = false;
                        throw new InvalidOperationException("Simulated frame-rate write failure.");
                    }
                    _targetFrameRate = value;
                }
            }
            public int VSyncCount { get; set; } = 1;
            public int ScreenWidth => _screenWidth;
            public int ScreenHeight => _screenHeight;
            public FullScreenMode FullScreenMode { get; private set; } = FullScreenMode.FullScreenWindow;
            public bool FailNextTargetFrameRateWrite
            {
                get => _failNextTargetFrameRateWrite;
                set => _failNextTargetFrameRateWrite = value;
            }

            public RenderSettingsSnapshot Capture() => new(
                QualityLevel,
                TargetFrameRate,
                VSyncCount,
                ScreenWidth,
                ScreenHeight,
                FullScreenMode);

            public void SetResolution(int width, int height, FullScreenMode fullScreenMode)
            {
                _screenWidth = width;
                _screenHeight = height;
                FullScreenMode = fullScreenMode;
            }

            public void Restore(RenderSettingsSnapshot snapshot)
            {
                QualityLevel = snapshot.QualityLevel;
                TargetFrameRate = snapshot.TargetFrameRate;
                VSyncCount = snapshot.VSyncCount;
                SetResolution(snapshot.Width, snapshot.Height, snapshot.FullScreenMode);
            }
        }
    }
}
