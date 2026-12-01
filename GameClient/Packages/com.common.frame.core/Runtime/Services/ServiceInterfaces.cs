#nullable enable

using System;

namespace Frame.Core
{
    public interface IServiceRegistry
    {
        void RegisterInstance<T>(T instance) where T : class;
        void RegisterFactory<T>(Func<T> factory) where T : class;
        void RegisterFactory<T>(Func<IServiceResolver, T> factory) where T : class;
        void RegisterLazy<T>() where T : class, new();
    }

    public interface IServiceResolver
    {
        T Resolve<T>() where T : class;
        bool TryResolve<T>(out T service) where T : class;
    }
}
