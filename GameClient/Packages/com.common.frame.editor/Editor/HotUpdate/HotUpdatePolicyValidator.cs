#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    public static class HotUpdatePolicyValidator
    {
        public static IReadOnlyList<string> Validate(
            HotUpdateProfile? profile,
            BuildTarget target,
            ScriptingImplementation scriptingBackend,
            ModuleCatalog? baseCatalog)
        {
            var errors = new List<string>();
            if (profile == null || !profile.Enabled)
                return errors;

            if (!(profile.SupportedTargets ?? new List<BuildTarget>()).Contains(target))
                errors.Add($"Hot update is not enabled for build target '{target}'.");
            if (scriptingBackend != ScriptingImplementation.IL2CPP)
                errors.Add("Hot update requires the IL2CPP scripting backend.");
            if (!Enum.IsDefined(typeof(HotUpdateFailurePolicy), profile.FailurePolicy))
                errors.Add("Hot Update Profile has an invalid failure policy.");
            if (string.IsNullOrWhiteSpace(profile.CodePackageName))
                errors.Add("Hot Update Profile requires a code package name.");

            var assemblies = (profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                .Where(assembly => assembly != null && assembly.Enabled)
                .ToArray();
            if (assemblies.Length == 0)
                errors.Add("Hot update requires at least one explicitly enabled assembly.");

            var assemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in assemblies)
            {
                var name = assembly.AssemblyName?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("Hot update assembly names must be non-empty and omit the .dll suffix.");
                    continue;
                }
                if (!assemblyNames.Add(name))
                    errors.Add($"Duplicate hot update assembly '{name}'.");
            }

            var frameworkOverrides = new HashSet<string>(
                (profile.FrameworkAssemblyOverrides ?? new List<string>()).Where(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var name in assemblyNames)
            {
                if (IsProtectedAssembly(name))
                    errors.Add($"Assembly '{name}' is protected and must remain AOT.");
                else if (name.StartsWith("Frame.", StringComparison.Ordinal) && !frameworkOverrides.Contains(name))
                    errors.Add($"Framework assembly '{name}' requires an explicit FrameworkAssemblyOverrides entry.");
            }

            var definitions = LoadAssemblyDefinitions();
            foreach (var name in assemblyNames)
            {
                if (!definitions.TryGetValue(name, out var definition))
                {
                    errors.Add($"Hot update assembly definition '{name}' was not found.");
                    continue;
                }
                if (definition.AutoReferenced)
                    errors.Add($"Hot update assembly '{name}' must set autoReferenced to false.");
                if (definition.IncludePlatforms.Length == 1 && definition.IncludePlatforms[0] == "Editor")
                    errors.Add($"Hot update assembly '{name}' cannot be Editor-only.");
            }

            foreach (var definition in definitions.Values)
            {
                if (assemblyNames.Contains(definition.Name))
                    continue;
                var invalidReferences = (definition.References ?? Array.Empty<string>())
                    .Select(ResolveAssemblyReference)
                    .Where(name => name != null && assemblyNames.Contains(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (invalidReferences.Length > 0)
                    errors.Add($"AOT assembly '{definition.Name}' references hot update assembly(ies): {string.Join(", ", invalidReferences)}.");
            }

            var baseModules = baseCatalog?.Modules ?? new List<ModuleDescriptor>();
            var hotModules = assemblies.SelectMany(assembly => assembly.Modules ?? new List<ModuleDescriptor>()).ToArray();
            var hotModuleIds = new HashSet<string>(
                hotModules.Where(module => module != null && !string.IsNullOrWhiteSpace(module.Id)).Select(module => module.Id),
                StringComparer.Ordinal);

            foreach (var module in baseModules)
            {
                if (module == null)
                    continue;
                if (assemblyNames.Contains(module.AssemblyName))
                    errors.Add($"Module '{module.Id}' belongs to hot update assembly '{module.AssemblyName}' and must not be stored in the base ModuleCatalog.");
                var invalidDependencies = (module.Dependencies ?? Array.Empty<string>()).Where(hotModuleIds.Contains).ToArray();
                if (invalidDependencies.Length > 0)
                    errors.Add($"AOT module '{module.Id}' cannot depend on hot update module(s): {string.Join(", ", invalidDependencies)}.");
            }

            foreach (var extension in baseCatalog?.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
            {
                if (extension != null && assemblyNames.Contains(extension.AssemblyName))
                    errors.Add($"Bootstrap extension '{extension.Id}' must remain in an AOT assembly.");
            }

            foreach (var assembly in assemblies)
            {
                foreach (var module in assembly.Modules ?? new List<ModuleDescriptor>())
                {
                    if (module == null)
                    {
                        errors.Add($"Hot update assembly '{assembly.AssemblyName}' contains a null module descriptor.");
                        continue;
                    }
                    if (!string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"Hot module '{module.Id}' must reference its owning assembly '{assembly.AssemblyName}'.");
                }
            }

            try
            {
                ModuleGraph.Validate(baseModules.Concat(hotModules));
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
            }

            return errors;
        }

        private static bool IsProtectedAssembly(string name)
        {
            if (string.Equals(name, "Frame.Core", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Frame.Editor", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".Editor", StringComparison.OrdinalIgnoreCase))
                return true;

            return name.Split('.').Any(part =>
                string.Equals(part, "Test", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(part, "Tests", StringComparison.OrdinalIgnoreCase));
        }

        private static IReadOnlyDictionary<string, AssemblyDefinitionData> LoadAssemblyDefinitions()
        {
            var definitions = new Dictionary<string, AssemblyDefinitionData>(StringComparer.OrdinalIgnoreCase);
            foreach (var guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (!path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                    continue;
                var document = LoadAssemblyDefinition(path);
                if (document == null || string.IsNullOrWhiteSpace(document.name))
                    continue;
                definitions[document.name] = new AssemblyDefinitionData
                {
                    Name = document.name,
                    AutoReferenced = document.autoReferenced,
                    IncludePlatforms = document.includePlatforms ?? Array.Empty<string>(),
                    References = document.references ?? Array.Empty<string>()
                };
            }
            return definitions;
        }

        internal static string? ResolveAssemblyReference(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                return null;
            if (!reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                return reference.Trim();
            var path = AssetDatabase.GUIDToAssetPath(reference.Substring("GUID:".Length).Trim());
            return string.IsNullOrEmpty(path) ? null : LoadAssemblyDefinition(path)?.name;
        }

        private static AssemblyDefinitionDocument? LoadAssemblyDefinition(string path)
        {
            var json = AssetDatabase.LoadAssetAtPath<TextAsset>(path)?.text;
            if (json == null)
            {
                var fullPath = Path.GetFullPath(path);
                if (!File.Exists(fullPath))
                    return null;
                json = File.ReadAllText(fullPath);
            }
            return JsonUtility.FromJson<AssemblyDefinitionDocument>(json);
        }

        [Serializable]
        private sealed class AssemblyDefinitionDocument
        {
            public string name = string.Empty;
            public bool autoReferenced = true;
            public string[]? includePlatforms;
            public string[]? references;
        }

        [Serializable]
        private sealed class AssemblyDefinitionData
        {
            public string Name = string.Empty;
            public bool AutoReferenced = true;
            public string[] IncludePlatforms = Array.Empty<string>();
            public string[] References = Array.Empty<string>();
        }
    }
}
