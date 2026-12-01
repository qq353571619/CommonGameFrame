#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Frame.Core;
using Frame.Editor.HotUpdate;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Frame.Editor
{
    public sealed class ModuleCatalogWindow : EditorWindow
    {
        private IReadOnlyList<Type> _available = Array.Empty<Type>();
        private IReadOnlyList<Type> _hotAvailable = Array.Empty<Type>();
        private IReadOnlyList<Type> _bootstrapAvailable = Array.Empty<Type>();
        private HashSet<string> _selected = new(StringComparer.Ordinal);
        private HashSet<string> _hotSelected = new(StringComparer.Ordinal);
        private HashSet<string> _bootstrapSelected = new(StringComparer.Ordinal);
        private ModuleCatalog _catalog = null!;
        private HotUpdateProfile _profile = null!;
        private Vector2 _scroll;
        private string _validation = "Select modules and save the catalog.";

        [MenuItem("Common Frame/Module Catalog", priority = 20)]
        public static void Open()
        {
            var window = GetWindow<ModuleCatalogWindow>("Module Catalog");
            window.minSize = new Vector2(560f, 620f);
            window.Refresh();
            window.Show();
        }

        private void OnEnable()
        {
            _catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(ModuleCatalogFactory.CatalogPath)
                        ?? ModuleCatalogFactory.EnsureCatalog();
            _profile = HotUpdateProfileFactory.Load();
            Refresh();
        }

        private void Refresh()
        {
            _available = ModuleCatalogFactory.DiscoverModules();
            _hotAvailable = ModuleCatalogFactory.DiscoverHotUpdateModules();
            _bootstrapAvailable = ModuleCatalogFactory.DiscoverBootstrapExtensions();
            _selected = new HashSet<string>(_catalog.Modules.Select(module => module.Id), StringComparer.Ordinal);
            _hotSelected = new HashSet<string>(
                (_profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                    .Where(assembly => assembly != null)
                    .SelectMany(assembly => assembly.Modules ?? new List<ModuleDescriptor>())
                    .Select(module => module.Id),
                StringComparer.Ordinal);
            _bootstrapSelected = new HashSet<string>(
                (_catalog.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
                    .Where(extension => extension != null && extension.Enabled)
                    .Select(extension => extension.Id),
                StringComparer.Ordinal);
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("AOT Module Composition", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Only selected AOT modules are stored in ModuleCatalog. Hot update assemblies are excluded automatically.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select All AOT"))
                    _selected = new HashSet<string>(_available.Select(type => ModuleCatalogFactory.CreateDescriptor(type).Id), StringComparer.Ordinal);
                if (GUILayout.Button("Select None AOT"))
                    _selected.Clear();
                if (GUILayout.Button("Refresh"))
                    Refresh();
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll, GUILayout.Height(300f));
            foreach (var type in _available)
            {
                var descriptor = ModuleCatalogFactory.CreateDescriptor(type);
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name})", _selected.Contains(descriptor.Id));
                UpdateSelection(_selected, descriptor.Id, selected);
                if (descriptor.Dependencies.Length > 0)
                    EditorGUILayout.LabelField("   Depends on", string.Join(", ", descriptor.Dependencies));
            }
            EditorGUILayout.EndScrollView();

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Hot Update Modules", EditorStyles.boldLabel);
            var enabled = EditorGUILayout.Toggle("Enable Hot Update", _profile.Enabled);
            if (enabled != _profile.Enabled)
            {
                _profile.Enabled = enabled;
                EditorUtility.SetDirty(_profile);
            }
            EditorGUILayout.HelpBox("Hot modules are stored only in HotUpdateProfile. Configure the explicit assembly whitelist in the profile inspector; framework assemblies require an override.", MessageType.Info);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Select All Hot"))
                    _hotSelected = new HashSet<string>(_hotAvailable.Select(type => ModuleCatalogFactory.CreateDescriptor(type).Id), StringComparer.Ordinal);
                if (GUILayout.Button("Select None Hot"))
                    _hotSelected.Clear();
                if (GUILayout.Button("Open Profile"))
                {
                    Selection.activeObject = _profile;
                    EditorGUIUtility.PingObject(_profile);
                }
            }

            foreach (var assembly in _profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
            {
                if (assembly == null)
                    continue;
                var assemblyEnabled = EditorGUILayout.ToggleLeft(assembly.AssemblyName, assembly.Enabled);
                if (assemblyEnabled != assembly.Enabled)
                {
                    assembly.Enabled = assemblyEnabled;
                    EditorUtility.SetDirty(_profile);
                }
            }

            foreach (var type in _hotAvailable)
            {
                var descriptor = ModuleCatalogFactory.CreateDescriptor(type);
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name}, {descriptor.AssemblyName})", _hotSelected.Contains(descriptor.Id));
                UpdateSelection(_hotSelected, descriptor.Id, selected);
                if (descriptor.Dependencies.Length > 0)
                    EditorGUILayout.LabelField("   Depends on", string.Join(", ", descriptor.Dependencies));
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("AOT Bootstrap Extensions", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Bootstrap extensions run before kernel startup and contribute module descriptors. They must remain in AOT assemblies.", MessageType.Info);
            foreach (var type in _bootstrapAvailable)
            {
                var descriptor = ModuleCatalogFactory.CreateBootstrapExtensionDescriptor(type);
                var selected = EditorGUILayout.ToggleLeft($"{descriptor.Id}  ({type.Name}, order {descriptor.Order})", _bootstrapSelected.Contains(descriptor.Id));
                UpdateSelection(_bootstrapSelected, descriptor.Id, selected);
            }

            EditorGUILayout.HelpBox(_validation, MessageType.None);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Validate"))
                    Validate();
                if (GUILayout.Button("Save Catalog"))
                    SaveCatalog();
                if (GUILayout.Button("Save Hot Profile"))
                    SaveHotProfile();
                if (GUILayout.Button("Generate Bootstrap Scene"))
                    BootstrapSceneGenerator.Generate(interactive: true);
            }
        }

        private void Validate()
        {
            try
            {
                var descriptors = BuildSelection();
                ModuleGraph.Validate(descriptors);
                if (_profile.Enabled)
                {
                    var target = EditorUserBuildSettings.activeBuildTarget;
                    var namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
                    var scriptingBackend = PlayerSettings.GetScriptingBackend(namedTarget);
                    var errors = HotUpdatePolicyValidator.Validate(_profile, target, scriptingBackend, _catalog);
                    if (errors.Count > 0)
                        throw new InvalidOperationException(string.Join("\n", errors));
                    var context = new HotUpdateBuildContext(
                        _profile,
                        _catalog,
                        target,
                        EditorUserBuildSettings.development,
                        scriptingBackend,
                        "0.0.0",
                        0);
                    HotUpdateBuildHooks.Validate(_profile, context);
                }
                _validation = $"Valid AOT graph: {descriptors.Count} modules. Hot update is {(_profile.Enabled ? "enabled" : "disabled")}.";
            }
            catch (Exception exception)
            {
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        private void SaveCatalog()
        {
            try
            {
                _catalog.Modules = BuildSelection();
                _catalog.BootstrapExtensions = BuildBootstrapSelection();
                EditorUtility.SetDirty(_catalog);
                AssetDatabase.SaveAssets();
                _validation = $"Saved {_catalog.Modules.Count} AOT modules and {_catalog.BootstrapExtensions.Count} bootstrap extensions.";
            }
            catch (Exception exception)
            {
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        private void SaveHotProfile()
        {
            try
            {
                ApplyHotSelection();
                ModuleGraph.Validate(_catalog.Modules.Concat(BuildHotSelection()));
                EditorUtility.SetDirty(_profile);
                AssetDatabase.SaveAssets();
                _validation = $"Saved hot update profile with {BuildHotSelection().Count} modules.";
            }
            catch (Exception exception)
            {
                _validation = exception.Message;
                Debug.LogException(exception);
            }
        }

        private List<ModuleDescriptor> BuildSelection()
        {
            var descriptors = _available.Select(ModuleCatalogFactory.CreateDescriptor)
                .Where(descriptor => _selected.Contains(descriptor.Id))
                .ToList();
            ModuleGraph.Validate(descriptors);
            return descriptors;
        }

        private List<BootstrapExtensionDescriptor> BuildBootstrapSelection()
        {
            var descriptors = _bootstrapAvailable
                .Where(type => _bootstrapSelected.Contains(ModuleCatalogFactory.CreateBootstrapExtensionDescriptor(type).Id))
                .Select(ModuleCatalogFactory.CreateBootstrapExtensionDescriptor)
                .ToList();
            foreach (var descriptor in descriptors)
            {
                var existing = _catalog.BootstrapExtensions.FirstOrDefault(extension => extension != null && extension.Id == descriptor.Id);
                if (existing != null)
                    descriptor.Order = existing.Order;
            }
            return descriptors;
        }

        private List<ModuleDescriptor> BuildHotSelection()
            => _hotAvailable.Select(ModuleCatalogFactory.CreateDescriptor)
                .Where(descriptor => _hotSelected.Contains(descriptor.Id))
                .ToList();

        private void ApplyHotSelection()
        {
            var selected = BuildHotSelection();
            var definitions = _profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>();
            var knownAssemblies = new HashSet<string>(
                definitions.Where(assembly => assembly != null).Select(assembly => assembly.AssemblyName),
                StringComparer.OrdinalIgnoreCase);
            var unknown = selected.Where(module => !knownAssemblies.Contains(module.AssemblyName)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidOperationException($"Hot modules reference assemblies missing from the profile: {string.Join(", ", unknown.Select(module => module.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase))}.");

            foreach (var assembly in definitions)
            {
                if (assembly != null)
                    assembly.Modules = selected.Where(module => string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        private static void UpdateSelection(HashSet<string> selected, string id, bool isSelected)
        {
            if (isSelected)
                selected.Add(id);
            else
                selected.Remove(id);
        }
    }
}
