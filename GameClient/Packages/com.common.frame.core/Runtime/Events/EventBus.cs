#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace Frame.Core
{
    public interface IEventBus
    {
        IDisposable Subscribe<T>(Action<T> handler) where T : struct;
        void Publish<T>(T eventData) where T : struct;
    }

    public sealed class EventBus : IEventBus, IDisposable
    {
        private readonly ConcurrentDictionary<Type, HandlerEntry[]> _handlers = new();

        public IDisposable Subscribe<T>(Action<T> handler) where T : struct
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            var entry = new HandlerEntry(value => handler((T)value));
            var eventType = typeof(T);
            _handlers.AddOrUpdate(eventType, new[] { entry }, (_, current) => current.Append(entry).ToArray());

            return new Subscription(() =>
            {
                while (true)
                {
                    if (!_handlers.TryGetValue(eventType, out var current))
                        return;
                    var updated = current.Where(value => !ReferenceEquals(value, entry)).ToArray();
                    if (_handlers.TryUpdate(eventType, updated, current))
                        return;
                }
            });
        }

        public void Publish<T>(T eventData) where T : struct
        {
            using var marker = PerformanceMarkers.EventPublish.Auto();
            if (!_handlers.TryGetValue(typeof(T), out var handlers))
                return;

            foreach (var handler in handlers)
            {
                try
                {
                    handler.Invoke(eventData);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }

        public void Dispose() => _handlers.Clear();

        private sealed class HandlerEntry
        {
            private readonly Action<object> _invoke;
            public HandlerEntry(Action<object> invoke) => _invoke = invoke;
            public void Invoke(object value) => _invoke(value);
        }

        private sealed class Subscription : IDisposable
        {
            private Action? _dispose;
            public Subscription(Action dispose) => _dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
