#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.UI;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Frame.Tests
{
    public sealed class UIProductionHardeningTests
    {
        [Test]
        public async Task DisposeAsyncWaitsForPendingPushBeforeCompleting()
        {
            using var events = new EventBus();
            var load = new TaskCompletionSource<IUIViewLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new FakeBackend((_, _, _) =>
            {
                started.SetResult(true);
                return load.Task;
            });
            var ui = new UIService(events, backend);
            var lease = new FakeLease("Pending");

            try
            {
                var push = ui.PushAsync<TestPanel>("Pending");
                await started.Task;
                var disposal = ui.DisposeAsync();

                Assert.IsFalse(disposal.IsCompleted);
                load.SetResult(lease);
                await AssertThrowsAsync<ObjectDisposedException>(() => push);
                await disposal;

                Assert.AreEqual(1, lease.ReleaseCount);
                Assert.IsNull(ui.CurrentPanel);
                Assert.IsEmpty(ui.PanelStack);
            }
            finally
            {
                load.TrySetResult(lease);
                await ui.DisposeAsync();
            }
        }

        [Test]
        public async Task DisposeAsyncWaitsForPendingCloseBeforeCompleting()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            var lease = new FakeLease("Closing");
            backend.Enqueue(lease);
            var panel = await ui.PushAsync<TestPanel>("Closing");
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            panel.CloseCompletion = completion.Task;

            try
            {
                var close = ui.CloseAsync(panel);
                var disposal = ui.DisposeAsync();

                Assert.IsFalse(disposal.IsCompleted);
                completion.SetResult(true);
                await AssertThrowsAsync<ObjectDisposedException>(() => close);
                await disposal;

                Assert.AreEqual(1, lease.ReleaseCount);
                Assert.IsNull(ui.CurrentPanel);
                Assert.IsEmpty(ui.PanelStack);
            }
            finally
            {
                completion.TrySetResult(true);
                await ui.DisposeAsync();
            }
        }

        [Test]
        public async Task DisposeAsyncWaitsForPendingWidgetSpawnBeforeCompleting()
        {
            using var events = new EventBus();
            var load = new TaskCompletionSource<IUIViewLease>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new FakeBackend((_, _, _) =>
            {
                started.SetResult(true);
                return load.Task;
            });
            var ui = new UIService(events, backend);
            var lease = new FakeLease("PendingWidget");

            try
            {
                var spawn = ui.Widgets.SpawnAsync<TestWidget>("PendingWidget", new object());
                await started.Task;
                var disposal = ui.DisposeAsync();

                Assert.IsFalse(disposal.IsCompleted);
                load.SetResult(lease);
                await AssertThrowsAsync<ObjectDisposedException>(() => spawn);
                await disposal;

                Assert.AreEqual(1, lease.ReleaseCount);
            }
            finally
            {
                load.TrySetResult(lease);
                await ui.DisposeAsync();
            }
        }

        [Test]
        public async Task CommandExecutionIsAtomicAndSubscriberFailuresDoNotStickState()
        {
            var suppressLogs = !UIValidationRunner.IsRunning;
            var ignoreFailingMessages = suppressLogs && LogAssert.ignoreFailingMessages;
            if (suppressLogs)
                LogAssert.ignoreFailingMessages = true;
            try
            {
                var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var starts = 0;
                var notifications = 0;
                var command = new UICommand(async () =>
                {
                    Interlocked.Increment(ref starts);
                    await release.Task;
                });
                command.CanExecuteChanged += (_, _) => throw new InvalidOperationException("Subscriber failed.");
                command.CanExecuteChanged += (_, _) => Interlocked.Increment(ref notifications);

                var first = command.ExecuteAsync();
                var second = command.ExecuteAsync();
                try
                {
                    Assert.AreEqual(1, starts);
                    Assert.IsFalse(command.CanExecute(null));
                }
                finally
                {
                    release.TrySetResult(true);
                    await ObserveAsync(first);
                    await ObserveAsync(second);
                }

                Assert.IsTrue(command.CanExecute(null));
                Assert.GreaterOrEqual(notifications, 2);
            }
            finally
            {
                if (suppressLogs)
                    LogAssert.ignoreFailingMessages = ignoreFailingMessages;
            }
        }

        [Test]
        public async Task CommandPredicateFailureDoesNotLeaveCommandRunning()
        {
            var suppressLogs = !UIValidationRunner.IsRunning;
            var ignoreFailingMessages = suppressLogs && LogAssert.ignoreFailingMessages;
            if (suppressLogs)
                LogAssert.ignoreFailingMessages = true;
            try
            {
                var failPredicate = true;
                var starts = 0;
                var command = new UICommand(
                    () =>
                    {
                        starts++;
                        return Task.CompletedTask;
                    },
                    () =>
                    {
                        if (!failPredicate)
                            return true;
                        failPredicate = false;
                        throw new InvalidOperationException("Predicate failed.");
                    });

                await command.ExecuteAsync();
                Assert.IsTrue(command.CanExecute(null));
                await command.ExecuteAsync();
                Assert.AreEqual(1, starts);
            }
            finally
            {
                if (suppressLogs)
                    LogAssert.ignoreFailingMessages = ignoreFailingMessages;
            }
        }

        [Test]
        public void PresenterAttachFailureRollsBackAndDisposesTrackedSubscriptions()
        {
            var presenter = new TestPresenter { FailAttach = true };

            Assert.Throws<InvalidOperationException>(() => presenter.Attach(new TestView()));
            Assert.IsTrue(presenter.Subscriptions[0].IsDisposed);
            Assert.IsTrue(presenter.Subscriptions[1].IsDisposed);
            Assert.IsFalse(presenter.IsAttached);

            presenter.FailAttach = false;
            Assert.DoesNotThrow(() => presenter.Attach(new TestView()));
            presenter.Dispose();

            Assert.IsTrue(presenter.Subscriptions[2].IsDisposed);
            Assert.IsTrue(presenter.Subscriptions[3].IsDisposed);
            Assert.IsFalse(presenter.IsAttached);
        }

        [Test]
        public void PresenterDisposeAggregatesFailuresAndDisposesEverySubscription()
        {
            var presenter = new TestPresenter { FailDetach = true };
            presenter.Attach(new TestView());

            var exception = Assert.Throws<AggregateException>(() => presenter.Dispose());

            Assert.AreEqual(3, exception!.InnerExceptions.Count);
            Assert.IsTrue(presenter.Subscriptions[0].IsDisposed);
            Assert.IsTrue(presenter.Subscriptions[1].IsDisposed);
            Assert.IsFalse(presenter.IsAttached);
            Assert.DoesNotThrow(() => presenter.Dispose());
        }

        [Test]
        public void ControllerAttachFailureRollsBackAndDisposesTrackedSubscriptions()
        {
            var controller = new TestController { FailAttach = true };

            Assert.Throws<InvalidOperationException>(() => controller.Attach(new TestView()));
            Assert.IsTrue(controller.Subscriptions[0].IsDisposed);
            Assert.IsTrue(controller.Subscriptions[1].IsDisposed);
            Assert.IsFalse(controller.IsAttached);

            controller.FailAttach = false;
            Assert.DoesNotThrow(() => controller.Attach(new TestView()));
            controller.Dispose();

            Assert.IsTrue(controller.Subscriptions[2].IsDisposed);
            Assert.IsTrue(controller.Subscriptions[3].IsDisposed);
            Assert.IsFalse(controller.IsAttached);
        }

        [Test]
        public void ControllerDisposeAggregatesFailuresAndDisposesEverySubscription()
        {
            var controller = new TestController { FailDetach = true };
            controller.Attach(new TestView());

            var exception = Assert.Throws<AggregateException>(() => controller.Dispose());

            Assert.AreEqual(3, exception!.InnerExceptions.Count);
            Assert.IsTrue(controller.Subscriptions[0].IsDisposed);
            Assert.IsTrue(controller.Subscriptions[1].IsDisposed);
            Assert.IsFalse(controller.IsAttached);
            Assert.DoesNotThrow(() => controller.Dispose());
        }

        [Test]
        public void ViewModelBindingInitialApplyFailureUnsubscribes()
        {
            var viewModel = new TestViewModel();
            var calls = 0;

            Assert.Throws<InvalidOperationException>(() => new UIViewModelBinding<int>(
                viewModel,
                nameof(TestViewModel.Value),
                _ =>
                {
                    calls++;
                    throw new InvalidOperationException("Initial apply failed.");
                }));

            Assert.DoesNotThrow(() => viewModel.Value = 1);
            Assert.AreEqual(1, calls);
        }

        [Test]
        public async Task WidgetTickAllowsVisibilityCallbackToReleaseItsWidget()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            var firstLease = new FakeLease("FirstWidget");
            var secondLease = new FakeLease("SecondWidget");
            backend.Enqueue(firstLease);
            backend.Enqueue(secondLease);
            TestWidget? firstWidget = null;
            var releaseOnTick = false;
            var options = new UIWidgetOptions
            {
                CachePolicy = UICachePolicy.DestroyOnClose,
                Visibility = () =>
                {
                    if (releaseOnTick)
                    {
                        releaseOnTick = false;
                        ui.Widgets.Release(firstWidget!);
                    }
                    return true;
                }
            };

            firstWidget = await ui.Widgets.SpawnAsync<TestWidget>("FirstWidget", new object(), options);
            await ui.Widgets.SpawnAsync<TestWidget>("SecondWidget", new object(), new UIWidgetOptions
            {
                CachePolicy = UICachePolicy.DestroyOnClose
            });
            releaseOnTick = true;

            Assert.DoesNotThrow(() => ui.Widgets.Tick());
            Assert.IsTrue(firstWidget.IsDestroyed);
            Assert.AreEqual(1, firstLease.ReleaseCount);
            Assert.AreEqual(0, secondLease.ReleaseCount);
        }

        [Test]
        public async Task WidgetSynchronousOperationsRejectUseAfterDisposal()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var ui = new UIService(events, backend);
            backend.Enqueue(new FakeLease("Widget"));
            var widget = await ui.Widgets.SpawnAsync<TestWidget>("Widget", new object());

            await ui.DisposeAsync();

            Assert.Throws<ObjectDisposedException>(() => ui.Widgets.Release(widget));
            Assert.Throws<ObjectDisposedException>(() => ui.Widgets.Tick());
        }

        [Test]
        public void UiOptionsValidateLimits()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();

            Assert.Throws<ArgumentOutOfRangeException>(() => new UIService(events, backend, new UIServiceOptions
            {
                CapacityPerKey = 0
            }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new UIService(events, backend, new UIServiceOptions
            {
                MaxIdleInstances = 0
            }));
            Assert.Throws<ArgumentOutOfRangeException>(() => new UIService(events, backend, new UIServiceOptions
            {
                IdleExpiration = TimeSpan.FromSeconds(-1)
            }));
        }

        [Test]
        public async Task UiOptionsAreSnapshottedAtConstruction()
        {
            using var events = new EventBus();
            var backend = new FakeBackend();
            var options = new UIServiceOptions { MaxIdleInstances = 1 };
            var ui = new UIService(events, backend, options);
            options.MaxIdleInstances = 10;
            var firstLease = new FakeLease("First");
            var secondLease = new FakeLease("Second");
            backend.Enqueue(firstLease);
            backend.Enqueue(secondLease);

            var first = await ui.PushAsync<TestPanel>("First", new UIPanelOptions
            {
                CachePolicy = UICachePolicy.CacheInstance
            });
            await ui.CloseAsync(first);
            var second = await ui.PushAsync<TestPanel>("Second", new UIPanelOptions
            {
                CachePolicy = UICachePolicy.CacheInstance
            });
            await ui.CloseAsync(second);

            Assert.AreEqual(1, firstLease.ReleaseCount);
            Assert.AreEqual(0, secondLease.ReleaseCount);
        }

        [Test]
        public void AddingChildRecomputesActivationAndChildrenCannotBeMutated()
        {
            var parent = new TestView();
            parent.Attach(new FakeHost("Parent"));
            var child = new TestView();
            child.Attach(new FakeHost("Child"));
            child.Activate();
            parent.SetActive(false);

            parent.AddChild(child);

            Assert.IsFalse(child.IsActive);
            child.SetActive(true);
            Assert.IsFalse(child.IsActive);
            parent.SetActive(true);
            Assert.IsTrue(child.IsActive);
            Assert.Throws<NotSupportedException>(() => ((IList<UIView>)parent.Children).Clear());
        }

        [Test]
        public void AddingInvalidChildDoesNotAttachIt()
        {
            var parent = new TestView();
            parent.Attach(new FakeHost("Parent"));
            var destroyed = new TestView();
            destroyed.Attach(new FakeHost("Destroyed"));
            destroyed.DestroyView();

            Assert.Throws<InvalidOperationException>(() => parent.AddChild(new TestView()));
            Assert.Throws<InvalidOperationException>(() => parent.AddChild(destroyed));
            Assert.IsEmpty(parent.Children);
        }

        [Test]
        public void BackendDiscoveryResultsAreCached()
        {
            var first = UIBackendRegistry.AvailableBackends;
            var second = UIBackendRegistry.AvailableBackends;

            Assert.AreSame(first, second);
        }

        private static async Task AssertThrowsAsync<T>(Func<Task> action) where T : Exception
        {
            Exception? caught = null;
            try
            {
                await action();
            }
            catch (Exception exception)
            {
                caught = exception;
            }
            Assert.That(caught, Is.TypeOf<T>());
        }

        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task;
            }
            catch
            {
            }
        }

        public sealed class TestPanel : UIPanel
        {
            public Task? CloseCompletion { get; set; }

            protected override Task OnCloseAsync() => CloseCompletion ?? Task.CompletedTask;
        }

        public sealed class TestWidget : UIComponent
        {
        }

        public sealed class TestView : UIView
        {
        }

        public sealed class TestViewModel : UIViewModel
        {
            private int _value;

            public int Value
            {
                get => _value;
                set => SetProperty(ref _value, value);
            }
        }

        private sealed class TestPresenter : MVPPresenter<TestView>
        {
            public List<TrackingDisposable> Subscriptions { get; } = new();
            public bool FailAttach { get; set; }
            public bool FailDetach { get; set; }
            public bool IsAttached => !ReferenceEquals(View, null);

            protected override void OnAttach()
            {
                Subscriptions.Add(TrackSubscription());
                Subscriptions.Add(TrackSubscription());
                if (FailAttach)
                    throw new InvalidOperationException("Attach failed.");
            }

            protected override void OnDetach()
            {
                if (FailDetach)
                    throw new InvalidOperationException("Detach failed.");
            }

            private TrackingDisposable TrackSubscription()
            {
                var subscription = new TrackingDisposable { ThrowOnDispose = FailDetach };
                Track(subscription);
                return subscription;
            }
        }

        private sealed class TestController : UIController<TestView>
        {
            public List<TrackingDisposable> Subscriptions { get; } = new();
            public bool FailAttach { get; set; }
            public bool FailDetach { get; set; }
            public bool IsAttached => !ReferenceEquals(View, null);

            protected override void OnAttach()
            {
                Subscriptions.Add(TrackSubscription());
                Subscriptions.Add(TrackSubscription());
                if (FailAttach)
                    throw new InvalidOperationException("Attach failed.");
            }

            protected override void OnDetach()
            {
                if (FailDetach)
                    throw new InvalidOperationException("Detach failed.");
            }

            private TrackingDisposable TrackSubscription()
            {
                var subscription = new TrackingDisposable { ThrowOnDispose = FailDetach };
                Track(subscription);
                return subscription;
            }
        }

        private sealed class TrackingDisposable : IDisposable
        {
            public bool ThrowOnDispose { get; set; }
            public bool IsDisposed { get; private set; }

            public void Dispose()
            {
                IsDisposed = true;
                if (ThrowOnDispose)
                    throw new InvalidOperationException("Dispose failed.");
            }
        }

        private sealed class FakeBackend : IUIBackend
        {
            private readonly Queue<IUIViewLease> _leases = new();
            private readonly Func<string, string, CancellationToken, Task<IUIViewLease>>? _loader;

            public FakeBackend(Func<string, string, CancellationToken, Task<IUIViewLease>>? loader = null)
                => _loader = loader;

            public string Id => "Fake";
            public string DefaultPanelLayer => "Default";
            public string DefaultWidgetLayer => "HUD";
            public IUIViewHost PoolRoot { get; } = new FakeHost("[Pool]");

            public void Enqueue(IUIViewLease lease) => _leases.Enqueue(lease);

            public Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _loader?.Invoke(address, layerId, cancellationToken) ?? Task.FromResult(_leases.Dequeue());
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

            public void Dispose() => Interlocked.Increment(ref _released);
        }

        private sealed class FakeHost : IUIViewHost
        {
            public FakeHost(string name) => Name = name;

            public object Native => this;
            public string Name { get; set; }
            public bool IsDestroyed { get; private set; }
            public bool IsActive { get; private set; } = true;
            public bool IsVisible { get; private set; } = true;
            public bool IsInteractable { get; private set; } = true;

            public IUIViewHost? FindChild(string path) => null;
            public void SetParent(IUIViewHost? parent) { }
            public void SetActive(bool active) => IsActive = active;
            public void SetVisible(bool visible) => IsVisible = visible;
            public void SetInteractable(bool interactable) => IsInteractable = interactable;
            public void SetLayer(string layerId, int siblingOrder) { }
            public void SetLocalPosition(Vector2 position) { }
            public void SetWorldPosition(Vector3 position) { }
            public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset) { }

            public void Destroy() => IsDestroyed = true;
        }
    }
}
