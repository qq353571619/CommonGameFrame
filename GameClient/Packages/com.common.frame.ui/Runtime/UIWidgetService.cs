#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.UI
{
    public interface IUIWidgetService
    {
        Task<T> SpawnAsync<T>(string address, object owner, UIWidgetOptions? options = null, CancellationToken cancellationToken = default) where T : UIComponent;
        T Bind<T>(IUIViewHost host, object owner, UIWidgetOptions? options = null) where T : UIComponent;
        void Release(UIComponent widget);
        void ReleaseByOwner(object owner);
        void Tick();
    }

    public sealed class UIWidgetOptions
    {
        public string? Layer;
        public UICachePolicy? CachePolicy;
        public Func<Vector3>? WorldPosition;
        public Func<Vector3>? ScreenPosition;
        public Camera? ScreenCamera;
        public Vector2 ScreenOffset;
        public Func<bool>? Visibility;
        public Func<IUIViewHost, UIComponent>? Factory;
    }

    public sealed class UIWidgetService : IUIWidgetService, IDisposable, IAsyncDisposable
    {
        private readonly IUIBackend _backend;
        private readonly UIInstanceCache _cache;
        private readonly UIComponentFactory _components = new();
        private readonly Dictionary<object, HashSet<WidgetEntry>> _byOwner = new(new OwnerComparer());
        private readonly List<WidgetEntry> _entries = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private int _disposed;

        internal UIWidgetService(IUIBackend backend, UIInstanceCache cache)
        {
            _backend = backend;
            _cache = cache;
        }

        public async Task<T> SpawnAsync<T>(string address, object owner, UIWidgetOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIComponent
        {
            ValidateOwner(owner);
            await _gate.WaitAsync(cancellationToken);
            IUIViewLease? lease = null;
            UIComponent? widget = null;
            WidgetEntry? entry = null;
            try
            {
                ThrowIfDisposed();
                var layer = options?.Layer ?? _backend.DefaultWidgetLayer;
                var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));
                var key = _cache.CreateKey(address, typeof(T), layer);
                if (policy != UICachePolicy.DestroyOnClose && _cache.TryRent(key, out lease, out var cachedView))
                {
                    widget = cachedView as T ?? throw new InvalidOperationException($"Cached widget for '{address}' is not a {typeof(T).Name}.");
                }
                else
                {
                    lease = await _backend.InstantiateAsync(address, layer, cancellationToken);
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();
                    widget = options?.Factory?.Invoke(lease.Host) ?? Activator.CreateInstance<T>();
                    if (widget is not T)
                        throw new InvalidOperationException($"The widget factory must create a {typeof(T).Name}.");
                    widget.ComponentFactory = _components;
                    widget.Attach(lease.Host);
                }

                entry = Add(widget, lease, owner, options, policy, key);
                Configure(entry, activate: true);
                return (T)widget;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                if (entry != null)
                    Remove(entry);
                if (widget != null)
                {
                    try
                    {
                        widget.DestroyView();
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

                ThrowErrors(errors, "The widget spawn failed and was rolled back.");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        public T Bind<T>(IUIViewHost host, object owner, UIWidgetOptions? options = null) where T : UIComponent
        {
            ValidateOwner(owner);
            ThrowIfDisposed();
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            UIComponent? widget = null;
            WidgetEntry? entry = null;
            try
            {
                widget = options?.Factory?.Invoke(host) ?? Activator.CreateInstance<T>();
                if (widget is not T)
                    throw new InvalidOperationException($"The widget factory must create a {typeof(T).Name}.");
                widget.ComponentFactory = _components;
                widget.Attach(host);
                var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));
                var key = _cache.CreateKey(host.Name, typeof(T), options?.Layer ?? _backend.DefaultWidgetLayer);
                entry = Add(widget, null, owner, options, policy, key);
                Configure(entry, activate: true);
                return (T)widget;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                if (entry != null)
                    Remove(entry);
                if (widget != null)
                {
                    try
                    {
                        widget.DestroyView();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                ThrowErrors(errors, "The widget bind failed and was rolled back.");
                throw;
            }
        }

        public void Release(UIComponent widget)
        {
            if (widget == null)
                throw new ArgumentNullException(nameof(widget));
            ThrowIfDisposed();

            var entry = _entries.FirstOrDefault(candidate => ReferenceEquals(candidate.Widget, widget));
            if (entry == null)
                return;

            ReleaseEntry(entry);
        }

        public void ReleaseByOwner(object owner)
        {
            ValidateOwner(owner);
            ThrowIfDisposed();
            if (!_byOwner.TryGetValue(owner, out var entries))
                return;

            var errors = new List<Exception>();
            foreach (var entry in entries.ToArray())
            {
                try
                {
                    ReleaseEntry(entry);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to release.", errors);
        }

        public void Tick()
        {
            ThrowIfDisposed();
            var errors = new List<Exception>();
            foreach (var entry in _entries.ToArray())
            {
                try
                {
                    UpdatePlacement(entry);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to update.", errors);
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var disposal = DisposeAsync();
            if (disposal.IsCompleted)
            {
                disposal.GetAwaiter().GetResult();
                return;
            }
            _ = ObserveAsync(disposal.AsTask());
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _gate.WaitAsync();
            var errors = new List<Exception>();
            try
            {
                foreach (var entry in _entries.ToArray())
                {
                    try
                    {
                        ReleaseEntry(entry);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }
            finally
            {
                _entries.Clear();
                _byOwner.Clear();
                _gate.Release();
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to release.", errors);
        }

        private WidgetEntry Add(UIComponent widget, IUIViewLease? lease, object owner, UIWidgetOptions? options, UICachePolicy policy, UIInstanceKey key)
        {
            var entry = new WidgetEntry(widget, lease, owner, options, policy, key);
            _entries.Add(entry);
            if (!_byOwner.TryGetValue(owner, out var owned))
            {
                owned = new HashSet<WidgetEntry>();
                _byOwner.Add(owner, owned);
            }
            owned.Add(entry);
            return entry;
        }

        private void Remove(WidgetEntry entry)
        {
            _entries.Remove(entry);
            if (_byOwner.TryGetValue(entry.Owner, out var owned))
            {
                owned.Remove(entry);
                if (owned.Count == 0)
                    _byOwner.Remove(entry.Owner);
            }
        }

        private void ReleaseEntry(WidgetEntry entry)
        {
            Remove(entry);
            if (entry.Lease == null)
            {
                entry.Widget.DestroyView();
                return;
            }

            _cache.Return(entry.Key, entry.Policy, entry.Lease, entry.Widget);
        }

        private void Configure(WidgetEntry entry, bool activate)
        {
            entry.Widget.Host.SetLayer(entry.Options?.Layer ?? _backend.DefaultWidgetLayer, _entries.IndexOf(entry));
            entry.Widget.Host.SetVisible(true);
            entry.Widget.Host.SetInteractable(true);
            if (activate)
            {
                UpdatePlacement(entry);
                entry.Widget.Activate();
            }
        }

        private static void UpdatePlacement(WidgetEntry entry)
        {
            if (entry.Options?.WorldPosition != null)
                entry.Widget.Host.SetWorldPosition(entry.Options.WorldPosition());
            else if (entry.Options?.ScreenPosition != null)
                entry.Widget.Host.SetScreenPosition(entry.Options.ScreenPosition(), entry.Options.ScreenCamera, entry.Options.ScreenOffset);
            if (entry.Options?.Visibility != null)
                entry.Widget.Host.SetVisible(entry.Options.Visibility());
        }

        private static void ValidateOwner(object owner)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UIWidgetService));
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

        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        private sealed class OwnerComparer : IEqualityComparer<object>
        {
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class WidgetEntry
        {
            public WidgetEntry(UIComponent widget, IUIViewLease? lease, object owner, UIWidgetOptions? options, UICachePolicy policy, UIInstanceKey key)
            {
                Widget = widget;
                Lease = lease;
                Owner = owner;
                Options = options;
                Policy = policy;
                Key = key;
            }

            public UIComponent Widget { get; }
            public IUIViewLease? Lease { get; }
            public object Owner { get; }
            public UIWidgetOptions? Options { get; }
            public UICachePolicy Policy { get; }
            public UIInstanceKey Key { get; }
        }
    }
}
