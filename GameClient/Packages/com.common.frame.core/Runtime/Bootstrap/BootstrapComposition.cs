#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    public interface IBootstrapExtension
    {
        string Id { get; }
        Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken);
    }

    public sealed class BootstrapContext
    {
        internal BootstrapContext(string persistentDataPath, RuntimePlatform platform, IReadOnlyList<string> baseModuleIds)
        {
            PersistentDataPath = persistentDataPath;
            Platform = platform;
            BaseModuleIds = baseModuleIds.ToArray();
        }

        public string PersistentDataPath { get; }
        public RuntimePlatform Platform { get; }
        public IReadOnlyList<string> BaseModuleIds { get; }
    }

    public sealed class BootstrapContribution
    {
        public static BootstrapContribution Empty { get; } = new(Array.Empty<ModuleDescriptor>());

        public BootstrapContribution(IReadOnlyList<ModuleDescriptor> modules)
        {
            if (modules == null)
                throw new ArgumentNullException(nameof(modules));
            Modules = modules.ToArray();
        }

        public IReadOnlyList<ModuleDescriptor> Modules { get; }
    }

    [Serializable]
    public sealed class BootstrapExtensionDescriptor
    {
        public string Id = string.Empty;
        public string TypeName = string.Empty;
        public string AssemblyName = string.Empty;
        public int Order;
        public bool Enabled = true;

        public Type ResolveType()
        {
            if (string.IsNullOrWhiteSpace(TypeName) || string.IsNullOrWhiteSpace(AssemblyName))
                throw new InvalidOperationException($"Bootstrap extension '{Id}' has no serialized type.");

            var type = Type.GetType($"{TypeName}, {AssemblyName}", throwOnError: false);
            if (type == null || type.IsAbstract || !typeof(IBootstrapExtension).IsAssignableFrom(type))
                throw new InvalidOperationException($"Bootstrap extension '{Id}' cannot resolve a concrete IBootstrapExtension type: {TypeName}, {AssemblyName}.");
            return type;
        }
    }

    public static class BootstrapPreparation
    {
        public static async Task<IReadOnlyList<ModuleDescriptor>> PrepareAsync(
            ModuleCatalog catalog,
            CancellationToken cancellationToken = default)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));

            var baseModules = (catalog.Modules ?? new List<ModuleDescriptor>()).ToArray();
            var context = new BootstrapContext(
                Application.persistentDataPath,
                Application.platform,
                baseModules.Where(module => module != null).Select(module => module.Id).ToArray());
            var contributedModules = new List<ModuleDescriptor>();
            var extensions = (catalog.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
                .Where(extension => extension != null && extension.Enabled)
                .OrderBy(extension => extension.Order)
                .ThenBy(extension => extension.Id, StringComparer.Ordinal)
                .ToArray();

            foreach (var descriptor in extensions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var extension = Activator.CreateInstance(descriptor.ResolveType(), nonPublic: true) as IBootstrapExtension
                    ?? throw new InvalidOperationException($"Bootstrap extension '{descriptor.Id}' could not be created.");
                var contribution = await extension.PrepareAsync(context, cancellationToken);
                if (contribution == null)
                    throw new InvalidOperationException($"Bootstrap extension '{descriptor.Id}' returned no contribution.");
                contributedModules.AddRange(contribution.Modules);
            }

            var composedModules = baseModules.Concat(contributedModules).ToArray();
            ModuleGraph.Validate(composedModules);
            return composedModules;
        }
    }
}
