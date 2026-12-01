using System;
using Frame.Core;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class ServiceContainerTests
    {
        [Test]
        public void ResolvesSingletonAndDisposesOwnedInstance()
        {
            using var services = new ServiceContainer();
            var instance = new DisposableService();
            services.RegisterInstance<DisposableService>(instance);

            Assert.AreSame(instance, services.Resolve<DisposableService>());
            Assert.AreSame(instance, services.Resolve<DisposableService>());
            services.Dispose();
            Assert.IsTrue(instance.Disposed);
        }

        [Test]
        public void DuplicateRegistrationFailsClearly()
        {
            using var services = new ServiceContainer();
            services.RegisterFactory<object>(() => new object());
            Assert.Throws<InvalidOperationException>(() => services.RegisterFactory<object>(() => new object()));
        }

        [Test]
        public void ResolverAwareFactoryCanResolveDependencies()
        {
            using var services = new ServiceContainer();
            services.RegisterInstance<IDependency>(new Dependency());
            services.RegisterFactory<Consumer>(resolver => new Consumer(resolver.Resolve<IDependency>()));

            Assert.IsNotNull(services.Resolve<Consumer>().Dependency);
        }

        [Test]
        public void DisposesAllServicesAndAggregatesFailures()
        {
            var services = new ServiceContainer();
            var first = new DisposableService();
            var second = new ThrowingDisposableService();
            services.RegisterInstance<DisposableService>(first);
            services.RegisterInstance<ThrowingDisposableService>(second);

            var exception = Assert.Throws<AggregateException>(() => services.Dispose());

            Assert.AreEqual(1, exception!.InnerExceptions.Count);
            Assert.IsTrue(first.Disposed);
            Assert.IsTrue(second.Disposed);
        }

        private interface IDependency { }
        private sealed class Dependency : IDependency { }
        private sealed class Consumer
        {
            public Consumer(IDependency dependency) => Dependency = dependency;
            public IDependency Dependency { get; }
        }
        private sealed class ThrowingDisposableService : IDisposable
        {
            public bool Disposed { get; private set; }
            public void Dispose()
            {
                Disposed = true;
                throw new InvalidOperationException("Dispose failed.");
            }
        }

        private sealed class DisposableService : IDisposable
        {
            public bool Disposed { get; private set; }
            public void Dispose() => Disposed = true;
        }
    }
}
