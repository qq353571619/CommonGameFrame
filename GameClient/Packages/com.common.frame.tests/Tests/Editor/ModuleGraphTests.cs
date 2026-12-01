using System;
using System.Collections.Generic;
using System.Linq;
using Frame.Core;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class ModuleGraphTests
    {
        [Test]
        public void SingleModuleResolvesWithoutFalseCycle()
        {
            var modules = ModuleGraph.Resolve(new[]
            {
                Descriptor("Resource", typeof(ResourceModule), 0)
            });

            Assert.AreEqual(new[] { "Resource" }, modules.Select(module => module.Id).ToArray());
        }

        [Test]
        public void DependenciesInitializeBeforeConsumersRegardlessOfOrder()
        {
            var descriptors = new[]
            {
                Descriptor("Consumer", typeof(ConsumerModule), 0, "Resource"),
                Descriptor("Resource", typeof(ResourceModule), 100)
            };

            var modules = ModuleGraph.Resolve(descriptors);

            Assert.AreEqual(new[] { "Resource", "Consumer" }, modules.Select(module => module.Id).ToArray());
        }

        [Test]
        public void CyclesAreRejected()
        {
            var descriptors = new[]
            {
                Descriptor("A", typeof(ResourceModule), 0, "B"),
                Descriptor("B", typeof(ConsumerModule), 0, "A")
            };
            Assert.Throws<InvalidOperationException>(() => ModuleGraph.Resolve(descriptors));
        }

        [Test]
        public void MissingDependenciesAreRejected()
        {
            var descriptors = new[] { Descriptor("A", typeof(ConsumerModule), 0, "Missing") };
            Assert.Throws<InvalidOperationException>(() => ModuleGraph.Resolve(descriptors));
        }

        private static ModuleDescriptor Descriptor(string id, Type type, int order, params string[] dependencies)
            => new() { Id = id, TypeName = type.FullName!, AssemblyName = type.Assembly.GetName().Name!, InitializeOrder = order, Dependencies = dependencies };

        public sealed class ResourceModule : ModuleBase
        {
            public override string Id => "Resource";
            public override void ConfigureServices(IServiceRegistry services) { }
        }

        public sealed class ConsumerModule : ModuleBase
        {
            public override string Id => "Consumer";
            public override IReadOnlyList<string> Dependencies => new[] { "Resource" };
            public override void ConfigureServices(IServiceRegistry services) { }
        }
    }
}
