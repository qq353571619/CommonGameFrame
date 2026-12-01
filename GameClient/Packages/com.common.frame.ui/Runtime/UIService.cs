#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;

namespace Frame.UI
{
    public sealed class UIService : IUIService, IAsyncDisposable
    {
        private readonly IEventBus _events;
        private readonly IUIBackend _backend;
        private readonly UIServiceOptions _options;
        private readonly UIInstanceCache _cache;
        private readonly UIComponentFactory _components = new();
        private readonly UIWidgetService _widgets;
        private readonly List<PanelEntry> _stack = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly Lazy<Task> _disposeTask;
        private readonly bool _ownsBackend;
        private int _disposed;
        private int _sortingOrder;

        public UIService(IResourceService resources, IEventBus events)
            : this(events, UIBackendRegistry.CreateDefault(resources, new BackendServiceResolver()), new UIServiceOptions(), ownsBackend: true)
        {
        }

        public UIService(IEventBus events, IUIBackend backend, UIServiceOptions? options = null)
            : this(events, backend, options, ownsBackend: false)
        {
        }

        private UIService(IEventBus events, IUIBackend backend, UIServiceOptions? options, bool ownsBackend)
        {
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
            var configuredOptions = options ?? new UIServiceOptions();
            configuredOptions.Validate();
            _options = configuredOptions.Clone();
            _ownsBackend = ownsBackend;
            _cache = new UIInstanceCache(_backend, _options);
            _widgets = new UIWidgetService(_backend, _cache);
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public UIPanel? CurrentPanel => _stack.Count > 0 ? _stack[^1].Panel : null;
        public IReadOnlyList<UIPanel> PanelStack => _stack.Select(entry => entry.Panel).ToArray();
        public IUIWidgetService Widgets => _widgets;

        public int SortingOrder
        {
            get => _sortingOrder;
            set
            {
                _sortingOrder = value;
                for (var index = 0; index < _stack.Count; index++)
                    ConfigureHost(_stack[index], index);
            }
        }

        public Task<T> PushAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
            => PushInternalAsync<T>(() => _backend.InstantiateAsync(address, options?.Layer ?? _backend.DefaultPanelLayer, cancellationToken), address, options, cancellationToken);

        public Task<T> PushModalAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
        {
            return PushAsync<T>(address, new UIPanelOptions
            {
                Layer = options?.Layer,
                CachePolicy = options?.CachePolicy,
                IsModal = true,
                Factory = options?.Factory
            }, cancellationToken);
        }

        public Task<T> PushHostAsync<T>(IUIViewLease lease, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
        {
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));
            return PushInternalAsync<T>(() => Task.FromResult(lease), lease.Host.Name, options, cancellationToken);
        }

        public async Task<bool> PopAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                if (_stack.Count <= 1)
                    return false;
                await CloseAtAsync(_stack.Count - 1, cancellationToken);
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CloseAsync(UIPanel panel, CancellationToken cancellationToken = default)
        {
            if (panel == null)
                throw new ArgumentNullException(nameof(panel));

            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                var index = _stack.FindIndex(entry => ReferenceEquals(entry.Panel, panel));
                if (index < 0)
                    throw new ArgumentException("The panel is not open.", nameof(panel));
                await CloseAtAsync(index, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<bool> BackAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                if (_stack.Count <= 1 || !_stack[^1].Panel.CanGoBack || !_stack[^1].Panel.NotifyBackRequested())
                    return false;
                await CloseAtAsync(_stack.Count - 1, cancellationToken);
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public bool RequestBack()
        {
            ThrowIfDisposed();
            var panel = CurrentPanel;
            return panel != null && _stack.Count > 1 && panel.CanGoBack && panel.NotifyBackRequested();
        }

        public void ClearCache()
        {
            ThrowIfDisposed();
            _cache.Clear();
        }

        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        public void Dispose() => _ = ObserveAsync(DisposeAsync().AsTask());

        private async Task<T> PushInternalAsync<T>(
            Func<Task<IUIViewLease>> load,
            string address,
            UIPanelOptions? options,
            CancellationToken cancellationToken)
            where T : UIPanel
        {
            await _gate.WaitAsync(cancellationToken);
            IUIViewLease? lease = null;
            UIPanel? panel = null;
            UIInstanceKey key = default;
            var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));
            var layer = options?.Layer ?? _backend.DefaultPanelLayer;
            var modal = options?.IsModal == true;
            PanelEntry? entry = null;
            var previous = _stack.Count > 0 ? _stack[^1] : null;

            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                key = _cache.CreateKey(address, typeof(T), layer);
                if (policy != UICachePolicy.DestroyOnClose && _cache.TryRent(key, out lease, out var cachedView))
                {
                    panel = cachedView as T ?? throw new InvalidOperationException($"Cached view for '{address}' is not a {typeof(T).Name}.");
                }
                else
                {
                    lease = await load();
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();
                    panel = options?.Factory?.Invoke(lease.Host) ?? Activator.CreateInstance<T>();
                    if (panel is not T)
                        throw new InvalidOperationException($"The panel factory must create a {typeof(T).Name}.");
                    panel.ComponentFactory = _components;
                    panel.Attach(lease.Host);
                }

                entry = new PanelEntry(panel, lease, key, policy);
                ConfigureHost(entry, _stack.Count);

                if (previous != null)
                {
                    previous.Panel.NotifyUnfocused();
                    previous.Panel.NotifyCovered();
                    if (!modal)
                        previous.Panel.SetActive(false);
                    previous.Lease.Host.SetInteractable(false);
                }

                _stack.Add(entry);
                panel.Activate();
                lease.Host.SetInteractable(true);
                await panel.OpenAsync();
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                panel.NotifyFocused();
                _events.Publish(new PanelShown(panel.PanelId));
                return (T)panel;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                if (entry != null && _stack.Contains(entry))
                    _stack.Remove(entry);
                if (panel != null)
                {
                    try
                    {
                        panel.DestroyView();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                if (lease != null)
                {
                    try
                    {
                        lease.Dispose();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                if (previous != null && _stack.Contains(previous))
                {
                    try
                    {
                        RestorePrevious(previous);
                    }
                    catch (Exception restoreException)
                    {
                        errors.Add(restoreException);
                    }
                }

                ThrowErrors(errors, "The panel push failed and was rolled back.");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task CloseAtAsync(int index, CancellationToken cancellationToken)
        {
            var entry = _stack[index];
            var wasTop = index == _stack.Count - 1;
            var errors = new List<Exception>();

            if (wasTop)
            {
                try
                {
                    entry.Panel.NotifyUnfocused();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                await entry.Panel.CloseAsync();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                errors.Add(new ObjectDisposedException(nameof(UIService)));
                ThrowErrors(errors, "The panel close was interrupted by UI disposal.");
                return;
            }

            _stack.RemoveAt(index);
            try
            {
                _events.Publish(new PanelHidden(entry.Panel.PanelId));
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                ReleaseEntry(entry);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (wasTop && _stack.Count > 0)
            {
                try
                {
                    var restored = _stack[^1];
                    ConfigureHost(restored, _stack.Count - 1);
                    restored.Panel.Activate();
                    restored.Lease.Host.SetInteractable(true);
                    await restored.Panel.RevealAsync();
                    restored.Panel.NotifyFocused();
                    _events.Publish(new PanelShown(restored.Panel.PanelId));
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            ThrowErrors(errors, "The panel closed with errors.");
        }

        private void RestorePrevious(PanelEntry entry)
        {
            ConfigureHost(entry, _stack.Count - 1);
            entry.Panel.Activate();
            entry.Lease.Host.SetInteractable(true);
            entry.Panel.NotifyFocused();
            _events.Publish(new PanelShown(entry.Panel.PanelId));
        }

        private void ConfigureHost(PanelEntry entry, int index)
        {
            entry.Lease.Host.SetLayer(entry.Key.LayerId, SortingOrder + index);
            entry.Lease.Host.SetVisible(true);
        }

        private void ReleaseEntry(PanelEntry entry)
        {
            var errors = new List<Exception>();
            try
            {
                entry.Lease.Host.SetInteractable(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (entry.Policy == UICachePolicy.DestroyOnClose)
            {
                try
                {
                    entry.Panel.DestroyView();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                try
                {
                    entry.Lease.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            else
            {
                var key = entry.Key;
                try
                {
                    _cache.Return(key, entry.Policy, entry.Lease, entry.Panel);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            ThrowErrors(errors, "The panel failed to release cleanly.");
        }

        private async Task DisposeCoreAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _gate.WaitAsync();
            var errors = new List<Exception>();
            try
            {
                var entries = _stack.ToArray();
                _stack.Clear();
                for (var index = entries.Length - 1; index >= 0; index--)
                {
                    var entry = entries[index];
                    try
                    {
                        entry.Panel.DestroyView();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    try
                    {
                        entry.Lease.Dispose();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                try
                {
                    await _widgets.DisposeAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                try
                {
                    _cache.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                if (_ownsBackend)
                {
                    try
                    {
                        _backend.Dispose();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }

            ThrowErrors(errors, "One or more UI resources failed during disposal.");
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UIService));
        }

        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private sealed class PanelEntry
        {
            public PanelEntry(UIPanel panel, IUIViewLease lease, UIInstanceKey key, UICachePolicy policy)
            {
                Panel = panel;
                Lease = lease;
                Key = key;
                Policy = policy;
            }

            public UIPanel Panel { get; }
            public IUIViewLease Lease { get; }
            public UIInstanceKey Key { get; }
            public UICachePolicy Policy { get; }
        }

        private sealed class BackendServiceResolver : IServiceResolver
        {
            public T Resolve<T>() where T : class => throw new InvalidOperationException("No service resolver is available.");
            public bool TryResolve<T>(out T service) where T : class
            {
                service = null!;
                return false;
            }
        }
    }
}
