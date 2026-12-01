#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Frame.Core;
using Frame.Resources;
using UnityEngine.Assemblies;

namespace Frame.UI
{
    public static class UIBackendRegistry
    {
        private static readonly Lazy<FactoryRegistration[]> Factories = new(
            () => DiscoverFactories(), LazyThreadSafetyMode.ExecutionAndPublication);
        private static readonly Lazy<IReadOnlyList<UIBackendKind>> Available = new(
            () => Array.AsReadOnly(Factories.Value.Select(entry => entry.Backend).Distinct().OrderBy(backend => backend).ToArray()),
            LazyThreadSafetyMode.ExecutionAndPublication);

        public static IReadOnlyList<UIBackendKind> AvailableBackends => Available.Value;

        public static IUIBackend CreateDefault(IResourceService resources, IServiceResolver services)
        {
            var settings = UIBackendConfiguration.LoadOrDefault();
            return Create(settings.Backend, settings, resources, services);
        }

        public static IUIBackend Create(UIBackendKind backend, UIBackendSettings settings, IResourceService resources, IServiceResolver services)
        {
            settings = settings ?? throw new ArgumentNullException(nameof(settings));
            settings.Validate();
            var matches = Factories.Value.Where(entry => entry.Backend == backend).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"UI backend '{backend}' is not available. For FairyGUI, install the SDK, reference its assembly and define FAIRYGUI_SDK.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"Multiple UI backend factories were found for '{backend}'.");

            return matches[0].Factory.Create(resources, settings, services);
        }

        private static FactoryRegistration[] DiscoverFactories()
            => CurrentAssemblies.GetLoadedAssemblies()
                .SelectMany(GetLoadableTypes)
                .Where(type => type.IsClass && !type.IsAbstract && type.GetCustomAttribute<UIBackendFactoryAttribute>() != null)
                .Select(type => new FactoryRegistration(
                    type.GetCustomAttribute<UIBackendFactoryAttribute>()!.Backend,
                    (IUIBackendFactory)Activator.CreateInstance(type, nonPublic: true)!))
                .ToArray();

        private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                return exception.Types.OfType<Type>();
            }
        }

        private readonly struct FactoryRegistration
        {
            public FactoryRegistration(UIBackendKind backend, IUIBackendFactory factory)
            {
                Backend = backend;
                Factory = factory;
            }

            public UIBackendKind Backend { get; }
            public IUIBackendFactory Factory { get; }
        }
    }
}
