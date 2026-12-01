#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace Frame.Resources
{
    public static class ResourceProviderRegistry
    {
        private static readonly Lazy<IReadOnlyList<ProviderFactoryRegistration>> Registrations =
            new(DiscoverFactories, LazyThreadSafetyMode.ExecutionAndPublication);

        public static IReadOnlyList<ResourceBackend> AvailableBackends
            => Registrations.Value.Select(entry => entry.Backend).Distinct().OrderBy(backend => backend).ToArray();

        public static IResourceProvider CreateDefault()
        {
            var config = ResourceProviderConfig.Load();
            var backend = config?.Backend ?? SelectDefaultBackend();
            var packageName = config == null || string.IsNullOrWhiteSpace(config.PackageName)
                ? ResourceProviderConfig.DefaultPackageName
                : config.PackageName;
            var provider = Create(backend, packageName);
            if (provider is IResourceUpdateProvider updateProvider)
                updateProvider.Configure((config?.Update ?? new ResourceUpdateConfig()).Clone());
            return provider;
        }

        public static IResourceProvider Create(ResourceBackend backend, string packageName)
        {
            ResourceUpdateStateStore.ValidatePackageName(packageName);

            var matches = Registrations.Value.Where(entry => entry.Backend == backend).ToArray();
            if (matches.Length == 0)
                throw new InvalidOperationException($"Resource backend '{backend}' is not available. Select it in Common Frame > Resources and recompile.");
            if (matches.Length > 1)
                throw new InvalidOperationException($"Multiple resource provider factories were found for '{backend}'.");

            return matches[0].Factory.Create(packageName);
        }

        private static ResourceBackend SelectDefaultBackend()
        {
            var available = AvailableBackends;
            if (available.Contains(ResourceBackend.Addressables))
                return ResourceBackend.Addressables;
            if (available.Contains(ResourceBackend.YooAsset))
                return ResourceBackend.YooAsset;
            throw new InvalidOperationException("No resource backend is compiled. Select Addressables or YooAsset in Common Frame > Resources.");
        }

        private static IReadOnlyList<ProviderFactoryRegistration> DiscoverFactories()
            => UnityEngine.Assemblies.CurrentAssemblies.GetLoadedAssemblies()
                .SelectMany(GetLoadableTypes)
                .Where(type => type.IsClass && !type.IsAbstract && type.GetCustomAttribute<ResourceProviderFactoryAttribute>() != null)
                .Select(type => new
                {
                    Type = type,
                    Backend = type.GetCustomAttribute<ResourceProviderFactoryAttribute>()!.Backend
                })
                .GroupBy(entry => entry.Backend)
                .Select(group => CreateFactory(group.Key, group.Select(entry => entry.Type).ToArray()))
                .ToArray();

        private static ProviderFactoryRegistration CreateFactory(ResourceBackend backend, Type[] types)
        {
            if (types.Length != 1)
                throw new InvalidOperationException($"Multiple resource provider factories were found for '{backend}'.");
            var type = types[0];
            if (!typeof(IResourceProviderFactory).IsAssignableFrom(type))
                throw new InvalidOperationException($"Resource provider factory '{type.FullName}' must implement {nameof(IResourceProviderFactory)}.");
            var factory = Activator.CreateInstance(type, nonPublic: true) as IResourceProviderFactory;
            if (factory == null)
                throw new InvalidOperationException($"Resource provider factory '{type.FullName}' could not be created.");
            return new ProviderFactoryRegistration(backend, factory);
        }

        private readonly struct ProviderFactoryRegistration
        {
            public ProviderFactoryRegistration(ResourceBackend backend, IResourceProviderFactory factory)
            {
                Backend = backend;
                Factory = factory;
            }

            public ResourceBackend Backend { get; }
            public IResourceProviderFactory Factory { get; }
        }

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
    }
}
