#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Frame.Core
{
    public sealed class ServiceContainer : IServiceRegistry, IServiceResolver, IDisposable
    {
        private readonly object _gate = new();
        private readonly Dictionary<Type, ServiceRegistration> _registrations = new();
        private readonly List<Type> _disposalOrder = new();
        private bool _disposed;

        public void RegisterInstance<T>(T instance) where T : class
            => Register(new ServiceRegistration(typeof(T), () => instance, owned: true, instance));

        internal void RegisterSharedInstance<T>(T instance) where T : class
            => Register(new ServiceRegistration(typeof(T), () => instance, owned: false, instance));

        public void RegisterFactory<T>(Func<T> factory) where T : class
        {
            if (factory == null)
                throw new ArgumentNullException(nameof(factory));
            Register(new ServiceRegistration(typeof(T), factory, owned: true));
        }

        public void RegisterFactory<T>(Func<IServiceResolver, T> factory) where T : class
        {
            if (factory == null)
                throw new ArgumentNullException(nameof(factory));
            Register(new ServiceRegistration(typeof(T), () => factory(this), owned: true));
        }

        public void RegisterLazy<T>() where T : class, new()
            => RegisterFactory(() => new T());

        private void Register(ServiceRegistration registration)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!_registrations.TryAdd(registration.ServiceType, registration))
                    throw new InvalidOperationException($"Service '{registration.ServiceType.FullName}' is already registered.");
                _disposalOrder.Add(registration.ServiceType);
            }
        }

        public T Resolve<T>() where T : class
        {
            if (!TryResolve<T>(out var service))
                throw new InvalidOperationException($"Service '{typeof(T).FullName}' is not registered.");
            return service;
        }

        public bool TryResolve<T>(out T service) where T : class
        {
            ThrowIfDisposed();
            ServiceRegistration registration;
            lock (_gate)
                registration = _registrations.TryGetValue(typeof(T), out var found) ? found : null!;

            if (registration == null)
            {
                service = null!;
                return false;
            }

            object instance = registration.Lazy.Value;
            service = instance as T ?? throw new InvalidOperationException($"Registered service does not implement '{typeof(T).FullName}'.");
            return true;
        }

        public void Dispose()
        {
            List<ServiceRegistration> registrations;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                registrations = _disposalOrder
                    .Select(serviceType => _registrations[serviceType])
                    .Reverse()
                    .ToList();
            }

            var errors = new List<Exception>();
            foreach (var registration in registrations)
            {
                try
                {
                    var service = registration.Instance ??
                        (registration.Lazy.IsValueCreated ? registration.Lazy.Value : null);
                    if (registration.Owned && service is IDisposable disposable)
                        disposable.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more services failed during disposal.", errors);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ServiceContainer));
        }

        private sealed class ServiceRegistration
        {
            public Type ServiceType { get; }
            public bool Owned { get; }
            public object? Instance { get; }
            public Lazy<object> Lazy { get; }

            public ServiceRegistration(Type serviceType, Func<object> factory, bool owned, object? instance = null)
            {
                ServiceType = serviceType;
                Owned = owned;
                Instance = instance;
                Lazy = new Lazy<object>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
            }
        }
    }
}
