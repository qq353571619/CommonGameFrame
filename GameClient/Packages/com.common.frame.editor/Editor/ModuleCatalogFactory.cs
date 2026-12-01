#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Frame.Core;
using Frame.Editor.HotUpdate;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor
{
    public static class ModuleCatalogFactory
    {
        public const string ConfigDirectory = "Assets/_Project/Config";
        public const string CatalogPath = ConfigDirectory + "/ModuleCatalog.asset";

        public static ModuleCatalog EnsureCatalog()
        {
            Directory.CreateDirectory(ConfigDirectory);
            var catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(CatalogPath);
            if (catalog != null)
                return catalog;
            catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            catalog.Modules = DiscoverModules().Select(CreateDescriptor).ToList();
            AssetDatabase.CreateAsset(catalog, CatalogPath);
            AssetDatabase.SaveAssets();
            return catalog;
        }

        public static IReadOnlyList<Type> DiscoverModules()
            => TypeCache.GetTypesDerivedFrom<IModule>()
                .Where(IsDiscoverableModule)
                .Where(type => !GetHotUpdateAssemblyNames().Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();

        public static IReadOnlyList<Type> DiscoverHotUpdateModules()
        {
            var assemblyNames = GetHotUpdateAssemblyNames();
            return TypeCache.GetTypesDerivedFrom<IModule>()
                .Where(IsDiscoverableModule)
                .Where(type => assemblyNames.Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();
        }

        public static IReadOnlyList<Type> DiscoverBootstrapExtensions()
        {
            var assemblyNames = GetHotUpdateAssemblyNames();
            return TypeCache.GetTypesDerivedFrom<IBootstrapExtension>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .Where(type => !IsTestAssembly(type.Assembly.GetName().Name!))
                .Where(type => !assemblyNames.Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();
        }

        public static BootstrapExtensionDescriptor CreateBootstrapExtensionDescriptor(Type type)
        {
            if (!typeof(IBootstrapExtension).IsAssignableFrom(type))
                throw new ArgumentException($"Type '{type}' is not an IBootstrapExtension.", nameof(type));
            var extension = (IBootstrapExtension)Activator.CreateInstance(type, nonPublic: true)!;
            return new BootstrapExtensionDescriptor
            {
                Id = extension.Id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!
            };
        }

        private static bool IsDiscoverableModule(Type type)
            => !type.IsAbstract && !type.ContainsGenericParameters && type != typeof(ModuleBase) && !IsTestAssembly(type.Assembly.GetName().Name!);

        private static bool IsTestAssembly(string assemblyName)
            => assemblyName.Split('.').Any(part => part == "Test" || part == "Tests");

        private static HashSet<string> GetHotUpdateAssemblyNames()
        {
            var profile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(HotUpdateProfileFactory.ProfilePath);
            return new HashSet<string>(
                (profile?.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                    .Where(assembly => assembly != null && !string.IsNullOrWhiteSpace(assembly.AssemblyName))
                    .Select(assembly => assembly.AssemblyName.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        public static ModuleDescriptor CreateDescriptor(Type type)
        {
            if (!typeof(IModule).IsAssignableFrom(type))
                throw new ArgumentException($"Type '{type}' is not an IModule.", nameof(type));
            var module = (IModule)Activator.CreateInstance(type, nonPublic: true)!;
            return new ModuleDescriptor
            {
                Id = module.Id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!,
                InitializeOrder = module.InitializeOrder,
                Dependencies = module.Dependencies.ToArray()
            };
        }
    }
}
