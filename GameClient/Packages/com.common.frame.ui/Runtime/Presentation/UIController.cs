#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.UI
{
    public abstract class UIController<TView> : IDisposable where TView : UIView
    {
        private readonly List<IDisposable> _subscriptions = new();
        private bool _disposed;

        protected TView View { get; private set; } = default!;

        public void Attach(TView view)
        {
            if (view == null)
                throw new ArgumentNullException(nameof(view));
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIController<TView>));
            if (!ReferenceEquals(View, null))
                throw new InvalidOperationException("The controller is already attached.");

            View = view;
            try
            {
                OnAttach();
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                View = default!;
                for (var index = _subscriptions.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        _subscriptions[index].Dispose();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }
                _subscriptions.Clear();
                ThrowErrors(errors, "The controller failed to attach and was rolled back.");
            }
        }

        protected void Track(IDisposable subscription)
        {
            if (subscription == null)
                throw new ArgumentNullException(nameof(subscription));
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIController<TView>));
            _subscriptions.Add(subscription);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var errors = new List<Exception>();
            try
            {
                OnDetach();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            for (var index = _subscriptions.Count - 1; index >= 0; index--)
            {
                try
                {
                    _subscriptions[index].Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            _subscriptions.Clear();
            View = default!;
            ThrowErrors(errors, "One or more controller resources failed to dispose.");
        }

        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        protected virtual void OnAttach() { }
        protected virtual void OnDetach() { }
    }
}
