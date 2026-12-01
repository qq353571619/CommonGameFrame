#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using Frame.UI;
using Frame.UI.UGUI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Frame.Tests
{
    public sealed class UIArchitectureTests
    {
        [Test]
        public async Task NestedLifecycleIsParentFirstAndChildFirst()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var trace = new List<string>();
            var panelLease = new FakeLease("Panel");
            var childHost = new FakeHost("Child");
            childHost.AddChild("Grandchild", new FakeHost("Grandchild"));
            ((FakeHost)panelLease.Host).AddChild("Child", childHost);
            backend.Enqueue(panelLease);
            backend.Enqueue(new FakeLease("Cover"));
            var options = new UIPanelOptions { Factory = _ => new LifecyclePanel(trace) };

            var panel = await ui.PushAsync<LifecyclePanel>("Panel", options);
            await ui.PushAsync<TestPanel>("Cover");
            await ui.PopAsync();

            CollectionAssert.AreEqual(new[]
            {
                "create:panel", "create:child", "create:grandchild",
                "enable:panel", "enable:child", "enable:grandchild",
                "disable:grandchild", "disable:child", "disable:panel",
                "enable:panel", "enable:child", "enable:grandchild"
            }, trace);

            await ui.CloseAsync(panel);
            CollectionAssert.AreEqual(new[]
            {
                "disable:grandchild", "disable:child", "disable:panel",
                "destroy:grandchild", "destroy:child", "destroy:panel"
            }, trace.TakeLast(6));
            Assert.IsTrue(panel.IsDestroyed);
        }

        [Test]
        public async Task ChildActivationWaitsForItsParent()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("Panel");
            var childHost = new FakeHost("Child");
            childHost.AddChild("Grandchild", new FakeHost("Grandchild"));
            ((FakeHost)lease.Host).AddChild("Child", childHost);
            backend.Enqueue(lease);
            var trace = new List<string>();
            var panel = await ui.PushAsync<LifecyclePanel>("Panel", new UIPanelOptions
            {
                Factory = _ => new LifecyclePanel(trace)
            });
            var child = panel.Children.Single();

            panel.SetActive(false);
            child.SetActive(true);
            Assert.IsFalse(child.IsActive);

            panel.SetActive(true);
            Assert.IsTrue(child.IsActive);
            Assert.AreEqual("enable:child", trace[^2]);
            await ui.CloseAsync(panel);
        }

        [Test]
        public async Task LifecycleFailuresDoNotPreventDestructionOrLeaseRelease()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("Throwing");
            ((FakeHost)lease.Host).AddChild("Child", new FakeHost("Child"));
            backend.Enqueue(lease);
            var trace = new List<string>();
            var panel = await ui.PushAsync<ThrowingLifecyclePanel>("Throwing", new UIPanelOptions
            {
                Factory = _ => new ThrowingLifecyclePanel(trace)
            });

            Assert.ThrowsAsync<AggregateException>(async () => await ui.CloseAsync(panel));
            CollectionAssert.Contains(trace, "disable:child");
            CollectionAssert.Contains(trace, "disable:panel");
            CollectionAssert.Contains(trace, "destroy:child");
            CollectionAssert.Contains(trace, "destroy:panel");
            Assert.IsTrue(panel.IsDestroyed);
            Assert.IsTrue(panel.Child.IsDestroyed);
            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.IsEmpty(ui.PanelStack);
        }

        [Test]
        public async Task PoolRecycleFailureDestroysInstanceInsteadOfCachingIt()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var firstLease = new FakeLease("PoolFailure");
            var secondLease = new FakeLease("PoolFailure");
            backend.Enqueue(firstLease);
            backend.Enqueue(secondLease);
            var first = await ui.PushAsync<ThrowingPoolPanel>("PoolFailure");

            Assert.ThrowsAsync<InvalidOperationException>(async () => await ui.CloseAsync(first));
            Assert.IsTrue(first.IsDestroyed);
            Assert.AreEqual(1, firstLease.ReleaseCount);

            var second = await ui.PushAsync<ThrowingPoolPanel>("PoolFailure", new UIPanelOptions
            {
                CachePolicy = UICachePolicy.DestroyOnClose
            });
            Assert.AreNotSame(first, second);
            Assert.AreEqual(2, backend.InstantiateCount);
            await ui.CloseAsync(second);
        }

        [Test]
        public async Task WidgetRecycleFailureStillReleasesItsLease()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("WidgetFailure");
            backend.Enqueue(lease);
            var widget = await ui.Widgets.SpawnAsync<ThrowingWidget>("WidgetFailure", new object(), new UIWidgetOptions
            {
                CachePolicy = UICachePolicy.PoolInstance
            });

            Assert.Throws<InvalidOperationException>(() => ui.Widgets.Release(widget));
            Assert.IsTrue(widget.IsDestroyed);
            Assert.AreEqual(1, lease.ReleaseCount);
        }

        [Test]
        public async Task PoolPolicyReusesOneRealInstanceUntilEviction()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("Pool");
            backend.Enqueue(lease);
            var created = new List<PoolPanel>();

            await ui.PushAsync<PoolPanel>("Pool", new UIPanelOptions { Factory = _ => CreatePoolPanel(created) });
            var first = created.Single();
            await ui.CloseAsync(first);

            Assert.AreEqual(1, first.CreateCount);
            Assert.AreEqual(1, first.RecycleCount);
            Assert.AreEqual(0, first.DestroyCount);
            Assert.AreEqual(0, lease.ReleaseCount);
            Assert.IsTrue(first.IsRecycled);

            var reused = await ui.PushAsync<PoolPanel>("Pool", new UIPanelOptions { Factory = _ => CreatePoolPanel(created) });
            Assert.AreSame(first, reused);
            Assert.AreEqual(1, backend.InstantiateCount);
            Assert.AreEqual(2, reused.EnableCount);
            Assert.IsFalse(reused.IsRecycled);

            await ui.CloseAsync(reused);
            ui.ClearCache();
            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.AreEqual(1, first.DestroyCount);
        }

        [Test]
        public async Task NestedPoolComponentsRecycleOnEveryReuse()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("NestedPool");
            ((FakeHost)lease.Host).AddChild("Child", new FakeHost("Child"));
            backend.Enqueue(lease);

            var first = await ui.PushAsync<NestedPoolPanel>("NestedPool");
            var child = first.Child;
            await ui.CloseAsync(first);
            Assert.AreEqual(1, child.RecycleCount);

            var reused = await ui.PushAsync<NestedPoolPanel>("NestedPool");
            Assert.AreSame(first, reused);
            Assert.AreSame(child, reused.Child);
            Assert.IsFalse(child.IsRecycled);
            Assert.IsFalse(child.IsActive);
            await ui.CloseAsync(reused);
            Assert.AreEqual(2, child.RecycleCount);

            ui.ClearCache();
            Assert.AreEqual(1, child.DestroyCount);
        }

        [Test]
        public async Task CachePolicyCanBeOverriddenPerOpen()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var lease = new FakeLease("Cached");
            backend.Enqueue(lease);
            var options = new UIPanelOptions { CachePolicy = UICachePolicy.CacheInstance };

            var panel = await ui.PushAsync<TestPanel>("Cached", options);
            await ui.CloseAsync(panel);
            Assert.AreEqual(0, lease.ReleaseCount);

            var reused = await ui.PushAsync<TestPanel>("Cached", options);
            Assert.AreSame(panel, reused);
            Assert.AreEqual(1, backend.InstantiateCount);
            await ui.CloseAsync(reused);
        }

        [Test]
        public async Task FactorySubclassUsesStableCacheKey()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            backend.Enqueue(new FakeLease("Factory"));
            var options = new UIPanelOptions
            {
                CachePolicy = UICachePolicy.CacheInstance,
                Factory = _ => new DerivedFactoryPanel()
            };

            var first = await ui.PushAsync<FactoryPanel>("Factory", options);
            await ui.CloseAsync(first);
            var reused = await ui.PushAsync<FactoryPanel>("Factory", options);

            Assert.AreSame(first, reused);
            Assert.AreEqual(1, backend.InstantiateCount);
            await ui.CloseAsync(reused);
        }

        [Test]
        public async Task ExpiredIdleInstanceIsDestroyedBeforeReuse()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend, new UIServiceOptions
            {
                IdleExpiration = TimeSpan.FromMilliseconds(10)
            });
            var firstLease = new FakeLease("Expired");
            backend.Enqueue(firstLease);
            backend.Enqueue(new FakeLease("Expired"));
            var options = new UIPanelOptions { CachePolicy = UICachePolicy.CacheInstance };

            var first = await ui.PushAsync<TestPanel>("Expired", options);
            await ui.CloseAsync(first);
            await Task.Delay(20);
            var second = await ui.PushAsync<TestPanel>("Expired", options);

            Assert.AreNotSame(first, second);
            Assert.IsTrue(first.IsDestroyed);
            Assert.AreEqual(1, firstLease.ReleaseCount);
            Assert.AreEqual(2, backend.InstantiateCount);
            await ui.CloseAsync(second);
        }

        [Test]
        public async Task ModalPushDoesNotMutateCallerOptions()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            backend.Enqueue(new FakeLease("ModalOptions"));
            var options = new UIPanelOptions();

            await ui.PushModalAsync<TestPanel>("ModalOptions", options);

            Assert.IsFalse(options.IsModal);
        }

        [Test]
        public async Task ModalPushKeepsPreviousVisibleButBlocksInteraction()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            backend.Enqueue(new FakeLease("First"));
            backend.Enqueue(new FakeLease("Modal"));

            var first = await ui.PushAsync<CoverPanel>("First");
            await ui.PushModalAsync<TestPanel>("Modal");

            Assert.IsTrue(first.IsActive);
            Assert.AreEqual(1, first.CoverCount);
            Assert.IsFalse(((FakeHost)first.Host).IsInteractable);

            await ui.PopAsync();
            Assert.IsTrue(first.IsActive);
            Assert.IsTrue(((FakeHost)first.Host).IsInteractable);
            Assert.AreEqual(1, first.RevealCount);
        }

        [Test]
        public async Task WidgetsFollowOwnersAndReleaseWithoutLeakingExternalHosts()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            await using var ui = new UIService(events, backend);
            var owner = new object();
            var lease = new FakeLease("HealthBar");
            backend.Enqueue(lease);
            var position = Vector3.zero;
            var visible = true;
            var widget = await ui.Widgets.SpawnAsync<TestWidget>("HealthBar", owner, new UIWidgetOptions
            {
                WorldPosition = () => position,
                Visibility = () => visible
            });

            position = new Vector3(1f, 2f, 3f);
            visible = false;
            ui.Widgets.Tick();
            var host = (FakeHost)widget.Host;
            Assert.AreEqual(position, host.WorldPosition);
            Assert.IsFalse(host.IsVisible);

            ui.Widgets.ReleaseByOwner(owner);
            Assert.AreEqual(1, lease.ReleaseCount);
            Assert.IsTrue(widget.IsDestroyed);

            var externalHost = new FakeHost("External");
            var external = ui.Widgets.Bind<TestWidget>(externalHost, owner);
            ui.Widgets.ReleaseByOwner(owner);
            Assert.IsTrue(external.IsDestroyed);
            Assert.IsFalse(externalHost.IsDestroyed);
        }

        [Test]
        public async Task ViewModelBindingRefreshesAndCommandSerializesExecution()
        {
            var viewModel = new TestViewModel();
            var applied = new List<int>();
            using var binding = new UIViewModelBinding<int>(viewModel, nameof(TestViewModel.Coins), value => applied.Add(value));
            viewModel.Coins = 5;
            CollectionAssert.AreEqual(new[] { 0, 5 }, applied);

            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var command = new UICommand(() => release.Task);
            var execution = command.ExecuteAsync();
            Assert.IsFalse(command.CanExecute(null));
            Assert.IsFalse(command.CanExecute(null));
            release.SetResult(true);
            await execution;
            Assert.IsTrue(command.CanExecute(null));
        }

        [Test]
        public void BackendSettingsValidateConfiguredDefaultLayers()
        {
            var settings = new UIBackendSettings
            {
                DefaultPanelLayer = "Panels",
                DefaultWidgetLayer = "Widgets",
                Layers = new[] { new UILayerDefinition { Id = "Panels" } }
            };

            var exception = Assert.Throws<ArgumentException>(() => settings.Validate());
            Assert.AreEqual(nameof(UIBackendSettings.DefaultWidgetLayer), exception!.ParamName);

            settings.Layers = new[]
            {
                new UILayerDefinition { Id = "Panels" },
                new UILayerDefinition { Id = "Widgets" }
            };
            Assert.DoesNotThrow(() => settings.Validate());
        }

        [Test]
        public async Task ConfiguredDefaultLayersDrivePanelsAndWidgets()
        {
            using var events = new EventBus();
            var backend = new FakeBackend
            {
                DefaultPanelLayer = "Panels",
                DefaultWidgetLayer = "Widgets"
            };
            backend.Enqueue(new FakeLease("Panel"));
            backend.Enqueue(new FakeLease("Widget"));
            await using var ui = new UIService(events, backend);

            var panel = await ui.PushAsync<TestPanel>("Panel");
            var widget = await ui.Widgets.SpawnAsync<TestWidget>("Widget", new object());

            Assert.AreEqual("Panels", ((FakeHost)panel.Host).Layer);
            Assert.AreEqual("Widgets", ((FakeHost)widget.Host).Layer);
        }

        [Test]
        public void BackendRegistryExposesExactlyOneUguiFactory()
        {
            var backends = UIBackendRegistry.AvailableBackends;
            CollectionAssert.Contains(backends, UIBackendKind.UGUI);
            Assert.AreEqual(1, backends.Count(backend => backend == UIBackendKind.UGUI));
        }

        [Test]
        public void UguiHostRecreatesCanvasGroupAndIgnoresUpdatesAfterDestruction()
        {
            var settings = new UIBackendSettings
            {
                DefaultPanelLayer = "Game",
                DefaultWidgetLayer = "Game",
                Layers = new[] { new UILayerDefinition { Id = "Game" } }
            };
            using var backend = new UGUIBackend(new UnusedResourceService(), settings);
            using var lease = backend.CreateHost("Game.Sample", backend.DefaultPanelLayer);
            var native = (GameObject)lease.Host.Native;
            lease.Host.SetVisible(true);
            var original = native.GetComponent<CanvasGroup>();
            Assert.IsNotNull(original);

            UnityEngine.Object.DestroyImmediate(original);
            Assert.DoesNotThrow(() => lease.Host.SetInteractable(false));
            var replacement = native.GetComponent<CanvasGroup>();
            Assert.IsNotNull(replacement);
            Assert.IsFalse(replacement.interactable);

            lease.Dispose();
            Assert.IsTrue(native == null);
            Assert.DoesNotThrow(() => lease.Host.SetVisible(false));
            Assert.DoesNotThrow(() => lease.Host.SetInteractable(true));
        }

        private static PoolPanel CreatePoolPanel(ICollection<PoolPanel> created)
        {
            var panel = new PoolPanel();
            created.Add(panel);
            return panel;
        }

        public sealed class LifecyclePanel : UIPanel
        {
            private readonly List<string>? _trace;

            public LifecyclePanel()
            {
            }

            public LifecyclePanel(List<string> trace) => _trace = trace;

            protected override void OnCreate()
            {
                _trace?.Add("create:panel");
                BindComponent<LifecycleComponent>("Child", () => new LifecycleComponent(_trace!));
            }

            protected override void OnEnable() => _trace?.Add("enable:panel");
            protected override void OnDisable() => _trace?.Add("disable:panel");
            protected override void OnDestroy() => _trace?.Add("destroy:panel");
        }

        public sealed class ThrowingLifecyclePanel : UIPanel
        {
            private readonly List<string> _trace;

            public ThrowingLifecyclePanel(List<string> trace) => _trace = trace;

            public ThrowingLifecycleComponent Child { get; private set; } = null!;

            protected override void OnCreate()
            {
                Child = BindComponent<ThrowingLifecycleComponent>("Child", () => new ThrowingLifecycleComponent(_trace));
            }

            protected override void OnDisable()
            {
                _trace.Add("disable:panel");
                throw new InvalidOperationException("Panel disable failed.");
            }

            protected override void OnDestroy()
            {
                _trace.Add("destroy:panel");
                throw new InvalidOperationException("Panel destroy failed.");
            }
        }

        public sealed class ThrowingLifecycleComponent : UIComponent
        {
            private readonly List<string> _trace;

            public ThrowingLifecycleComponent(List<string> trace) => _trace = trace;

            protected override void OnDisable()
            {
                _trace.Add("disable:child");
                throw new InvalidOperationException("Child disable failed.");
            }

            protected override void OnDestroy()
            {
                _trace.Add("destroy:child");
                throw new InvalidOperationException("Child destroy failed.");
            }
        }

        [UICachePolicy(UICachePolicy.PoolInstance)]
        public sealed class ThrowingPoolPanel : UIPanel
        {
            protected override void OnRecycle() => throw new InvalidOperationException("Recycle failed.");
        }

        public sealed class ThrowingWidget : UIComponent
        {
            protected override void OnRecycle() => throw new InvalidOperationException("Recycle failed.");
        }

        public sealed class LifecycleComponent : UIComponent
        {
            private readonly List<string>? _trace;

            public LifecycleComponent()
            {
            }

            public LifecycleComponent(List<string> trace) => _trace = trace;

            protected override void OnCreate()
            {
                _trace?.Add("create:child");
                BindComponent<LifecycleGrandchildComponent>("Grandchild", () => new LifecycleGrandchildComponent(_trace!));
            }

            protected override void OnEnable() => _trace?.Add("enable:child");
            protected override void OnDisable() => _trace?.Add("disable:child");
            protected override void OnDestroy() => _trace?.Add("destroy:child");
        }

        public sealed class LifecycleGrandchildComponent : UIComponent
        {
            private readonly List<string>? _trace;

            public LifecycleGrandchildComponent()
            {
            }

            public LifecycleGrandchildComponent(List<string> trace) => _trace = trace;

            protected override void OnCreate() => _trace?.Add("create:grandchild");
            protected override void OnEnable() => _trace?.Add("enable:grandchild");
            protected override void OnDisable() => _trace?.Add("disable:grandchild");
            protected override void OnDestroy() => _trace?.Add("destroy:grandchild");
        }

        [UICachePolicy(UICachePolicy.PoolInstance)]
        public sealed class PoolPanel : UIPanel
        {
            public int CreateCount { get; private set; }
            public int EnableCount { get; private set; }
            public int RecycleCount { get; private set; }
            public int DestroyCount { get; private set; }

            protected override void OnCreate() => CreateCount++;
            protected override void OnEnable() => EnableCount++;
            protected override void OnRecycle() => RecycleCount++;
            protected override void OnDestroy() => DestroyCount++;
        }

        [UICachePolicy(UICachePolicy.PoolInstance)]
        public sealed class NestedPoolPanel : UIPanel
        {
            public NestedPoolComponent Child { get; private set; } = null!;

            protected override void OnCreate()
            {
                Child = BindComponent<NestedPoolComponent>("Child");
            }
        }

        public sealed class NestedPoolComponent : UIComponent
        {
            public int RecycleCount { get; private set; }
            public int DestroyCount { get; private set; }

            protected override void OnRecycle()
            {
                RecycleCount++;
                SetActive(false);
            }

            protected override void OnDestroy() => DestroyCount++;
        }

        public sealed class CoverPanel : UIPanel
        {
            public int CoverCount { get; private set; }
            public int RevealCount { get; private set; }

            protected override void OnCover() => CoverCount++;
            protected override Task OnRevealAsync()
            {
                RevealCount++;
                return Task.CompletedTask;
            }
        }

        public class FactoryPanel : UIPanel
        {
        }

        public sealed class DerivedFactoryPanel : FactoryPanel
        {
        }

        public sealed class TestPanel : UIPanel
        {
        }

        public sealed class TestWidget : UIComponent
        {
        }

        public sealed class TestViewModel : UIViewModel
        {
            private int _coins;

            public int Coins
            {
                get => _coins;
                set => SetProperty(ref _coins, value);
            }
        }

        private sealed class UnusedResourceService : IResourceService
        {
            public ResourceServiceStats Stats { get; } = new();

            public Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : UnityEngine.Object
                => throw new NotSupportedException();

            public Task<IObjectHandle<GameObject>> InstantiateAsync(
                string key, Transform? parent = null, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }

        private sealed class FakeBackend : IUIBackend
        {
            private readonly Queue<IUIViewLease> _leases = new();

            public FakeBackend() => Root = new FakeHost("Root");

            public string Id => "Fake";
            public string DefaultPanelLayer { get; set; } = "Default";
            public string DefaultWidgetLayer { get; set; } = "HUD";
            public IUIViewHost PoolRoot { get; } = new FakeHost("[Pool]");
            public FakeHost Root { get; }
            public int InstantiateCount { get; private set; }

            public void Enqueue(IUIViewLease lease) => _leases.Enqueue(lease);

            public Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
            {
                InstantiateCount++;
                return Task.FromResult(_leases.Dequeue());
            }

            public IUIViewLease CreateHost(string name, string layerId) => new FakeLease(name);
            public void Dispose() { }
        }

        private sealed class FakeLease : IUIViewLease
        {
            private int _released;

            public FakeLease(string name) => Host = new FakeHost(name);

            public IUIViewHost Host { get; }
            public int ReleaseCount => Volatile.Read(ref _released);
            public bool IsReleased => ReleaseCount != 0;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                    ((FakeHost)Host).IsDestroyed = true;
            }
        }

        private sealed class FakeHost : IUIViewHost
        {
            private readonly Dictionary<string, IUIViewHost> _children = new();

            public FakeHost(string name) => Name = name;

            public object Native => this;
            public string Name { get; set; }
            public bool IsActive { get; private set; } = true;
            public bool IsVisible { get; private set; } = true;
            public bool IsInteractable { get; private set; } = true;
            public bool IsDestroyed { get; internal set; }
            public string Layer { get; private set; } = string.Empty;
            public Vector3 WorldPosition { get; private set; }

            public void AddChild(string path, IUIViewHost child) => _children[path] = child;

            public IUIViewHost? FindChild(string path)
            {
                if (_children.TryGetValue(path, out var child))
                    return child;
                var separator = path.IndexOf('/');
                return separator > 0 && _children.TryGetValue(path[..separator], out var parent)
                    ? parent.FindChild(path[(separator + 1)..])
                    : null;
            }

            public void SetParent(IUIViewHost? parent) { }
            public void SetActive(bool active) => IsActive = active;
            public void SetVisible(bool visible) => IsVisible = visible;
            public void SetInteractable(bool interactable) => IsInteractable = interactable;
            public void SetLayer(string layerId, int siblingOrder) => Layer = layerId;
            public void SetLocalPosition(Vector2 position) { }
            public void SetWorldPosition(Vector3 position) => WorldPosition = position;
            public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset) { }
        }
    }
}
