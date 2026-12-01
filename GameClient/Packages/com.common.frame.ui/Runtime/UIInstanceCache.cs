#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.UI
{
    public readonly struct UIInstanceKey : IEquatable<UIInstanceKey>
    {
        public UIInstanceKey(string backendId, string address, Type viewType, string layerId)
        {
            BackendId = backendId;
            Address = address;
            ViewType = viewType;
            LayerId = layerId;
        }

        public string BackendId { get; }
        public string Address { get; }
        public Type ViewType { get; }
        public string LayerId { get; }

        public bool Equals(UIInstanceKey other)
            => BackendId == other.BackendId && Address == other.Address && ViewType == other.ViewType && LayerId == other.LayerId;

        public override bool Equals(object? obj) => obj is UIInstanceKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(BackendId, Address, ViewType, LayerId);
    }

    public sealed class UIInstanceCacheStats
    {
        public long Hits { get; internal set; }
        public long Misses { get; internal set; }
        public long Evictions { get; internal set; }
        public int IdleInstances { get; internal set; }
    }

    internal sealed class UIInstanceCache
    {
        private readonly IUIBackend _backend;
        private readonly UIServiceOptions _options;
        private readonly Dictionary<UIInstanceKey, List<CacheEntry>> _idle = new();
        private readonly List<CacheEntry> _entries = new();
        private readonly object _sync = new();
        private bool _disposed;

        public UIInstanceCache(IUIBackend backend, UIServiceOptions options)
        {
            _backend = backend;
            _options = options;
        }

        public UIInstanceCacheStats Stats { get; } = new();

        public UIInstanceKey CreateKey(string address, Type viewType, string layerId)
            => new(_backend.Id, address, viewType, layerId);

        public bool TryRent(UIInstanceKey key, out IUIViewLease lease, out UIView view)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                var errors = new List<Exception>();
                TrimExpired(errors);
                Stats.IdleInstances = _entries.Count;
                if (errors.Count > 0)
                    ThrowErrors(errors, "Expired UI instances failed to release.");

                if (!_idle.TryGetValue(key, out var entries) || entries.Count == 0)
                {
                    Stats.Misses++;
                    lease = null!;
                    view = null!;
                    return false;
                }

                var entry = entries[^1];
                entries.RemoveAt(entries.Count - 1);
                if (entries.Count == 0)
                    _idle.Remove(key);
                _entries.Remove(entry);
                Stats.IdleInstances = _entries.Count;
                Stats.Hits++;
                lease = entry.Lease;
                view = entry.View;
                return true;
            }
        }

        public void Return(UIInstanceKey key, UICachePolicy policy, IUIViewLease lease, UIView view)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (policy == UICachePolicy.DestroyOnClose || view.IsDestroyed)
                {
                    Destroy(lease, view);
                    return;
                }

                try
                {
                    view.Deactivate();
                    if (policy == UICachePolicy.PoolInstance)
                        view.Recycle();
                    lease.Host.SetParent(_backend.PoolRoot);
                    lease.Host.SetVisible(true);
                }
                catch (Exception exception)
                {
                    var cleanupErrors = new List<Exception> { exception };
                    try
                    {
                        Destroy(lease, view);
                    }
                    catch (Exception cleanupException)
                    {
                        cleanupErrors.Add(cleanupException);
                    }

                    ThrowErrors(cleanupErrors, "The UI instance could not be cached and was destroyed.");
                    return;
                }

                if (!_idle.TryGetValue(key, out var entries))
                {
                    entries = new List<CacheEntry>();
                    _idle.Add(key, entries);
                }

                var errors = new List<Exception>();
                var capacity = policy == UICachePolicy.CacheInstance ? 1 : Math.Max(1, _options.CapacityPerKey);
                while (entries.Count >= capacity)
                {
                    var evicted = entries[0];
                    entries.RemoveAt(0);
                    _entries.Remove(evicted);
                    CollectEvictionError(evicted, errors);
                }

                var entry = new CacheEntry(key, lease, view, DateTime.UtcNow);
                entries.Add(entry);
                _entries.Add(entry);
                TrimExpired(errors);
                EnforceGlobalCapacity(errors);
                Stats.IdleInstances = _entries.Count;
                if (errors.Count > 0)
                    throw new AggregateException("The UI instance was cached, but other idle instances failed to release.", errors);
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                var entries = _entries.ToArray();
                _entries.Clear();
                _idle.Clear();
                var errors = new List<Exception>();
                foreach (var entry in entries)
                {
                    try
                    {
                        Destroy(entry.Lease, entry.View);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                Stats.IdleInstances = 0;
                Stats.Evictions += entries.Length;
                if (errors.Count > 0)
                    throw new AggregateException("One or more cached UI instances failed to release.", errors);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                var entries = _entries.ToArray();
                _entries.Clear();
                _idle.Clear();
                Stats.IdleInstances = 0;
                var errors = new List<Exception>();
                foreach (var entry in entries)
                {
                    try
                    {
                        Destroy(entry.Lease, entry.View);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                if (errors.Count > 0)
                    throw new AggregateException("One or more cached UI instances failed to dispose.", errors);
            }
        }

        private void TrimExpired(List<Exception> errors)
        {
            var expiration = _options.IdleExpiration;
            if (expiration is null || expiration.Value <= TimeSpan.Zero)
                return;

            var now = DateTime.UtcNow;
            for (var index = _entries.Count - 1; index >= 0; index--)
            {
                if (now - _entries[index].ReturnedAt < expiration.Value)
                    continue;

                var entry = _entries[index];
                _entries.RemoveAt(index);
                if (_idle.TryGetValue(entry.Key, out var entries))
                {
                    entries.Remove(entry);
                    if (entries.Count == 0)
                        _idle.Remove(entry.Key);
                }
                CollectEvictionError(entry, errors);
            }
        }

        private void EnforceGlobalCapacity(List<Exception> errors)
        {
            while (_entries.Count > Math.Max(1, _options.MaxIdleInstances))
            {
                var entry = _entries[0];
                _entries.RemoveAt(0);
                if (_idle.TryGetValue(entry.Key, out var entries))
                {
                    entries.Remove(entry);
                    if (entries.Count == 0)
                        _idle.Remove(entry.Key);
                }
                CollectEvictionError(entry, errors);
            }
        }

        private void CollectEvictionError(CacheEntry entry, List<Exception> errors)
        {
            Stats.Evictions++;
            try
            {
                Destroy(entry.Lease, entry.View);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }
        }

        private static void Destroy(IUIViewLease lease, UIView view)
        {
            var errors = new List<Exception>();
            try
            {
                view.DestroyView();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                lease.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            ThrowErrors(errors, "The UI instance failed to release.");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIInstanceCache));
        }

        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        private sealed class CacheEntry
        {
            public CacheEntry(UIInstanceKey key, IUIViewLease lease, UIView view, DateTime returnedAt)
            {
                Key = key;
                Lease = lease;
                View = view;
                ReturnedAt = returnedAt;
            }

            public UIInstanceKey Key { get; }
            public IUIViewLease Lease { get; }
            public UIView View { get; }
            public DateTime ReturnedAt { get; }
        }
    }
}
