#nullable enable

using System;
using System.Threading;

namespace Frame.UI
{
    public static class UIEventBinding
    {
        public static IDisposable Listen<T>(Action<T> handler, Action<Action<T>> subscribe, Action<Action<T>> unsubscribe)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (subscribe == null)
                throw new ArgumentNullException(nameof(subscribe));
            if (unsubscribe == null)
                throw new ArgumentNullException(nameof(unsubscribe));

            subscribe(handler);
            return new Subscription(() => unsubscribe(handler));
        }

        private sealed class Subscription : IDisposable
        {
            private Action? _dispose;

            public Subscription(Action dispose) => _dispose = dispose;

            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
