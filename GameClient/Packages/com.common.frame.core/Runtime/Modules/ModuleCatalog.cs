#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Core
{
    [Serializable]
    public sealed class ModuleDescriptor
    {
        public string Id = string.Empty;
        public string TypeName = string.Empty;
        public string AssemblyName = string.Empty;
        public int InitializeOrder;
        public string[] Dependencies = Array.Empty<string>();

        public Type ResolveType()
        {
            if (string.IsNullOrWhiteSpace(TypeName) || string.IsNullOrWhiteSpace(AssemblyName))
                throw new InvalidOperationException($"Module '{Id}' has no serialized type.");

            var type = Type.GetType($"{TypeName}, {AssemblyName}", throwOnError: false);
            if (type == null || !typeof(IModule).IsAssignableFrom(type) || type.IsAbstract)
                throw new InvalidOperationException($"Module '{Id}' cannot resolve a concrete IModule type: {TypeName}, {AssemblyName}.");
            return type;
        }
    }

    [CreateAssetMenu(menuName = "Common Frame/Module Catalog", fileName = "ModuleCatalog")]
    public sealed class ModuleCatalog : ScriptableObject
    {
        public List<ModuleDescriptor> Modules = new();
        public List<BootstrapExtensionDescriptor> BootstrapExtensions = new();
    }
}
