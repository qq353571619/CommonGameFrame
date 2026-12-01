#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using Frame.Resources.Editor;
using UnityEditor;
using UnityEditor.AddressableAssets;
using UnityEditor.AddressableAssets.Settings;
using UnityEditor.AddressableAssets.Settings.GroupSchemas;
using UnityEngine;

namespace Frame.Resources.Addressables.Editor
{
    public sealed class AddressablesBackendEditorHook : IResourceBackendEditorHook
    {
        public ResourceBackend Backend => ResourceBackend.Addressables;

        public void Prepare()
        {
            if (AddressableAssetSettingsDefaultObject.GetSettings(create: true) == null)
                throw new InvalidOperationException("Addressables settings could not be created.");
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            settings.BuildRemoteCatalog = true;
            settings.EnableJsonCatalog = true;
            settings.BundleLocalCatalog = false;
            var config = ResourceProviderConfigUtility.LoadConfig();
            settings.DisableCatalogUpdateOnStartup = config?.Update.Enabled == true;
            EditorUtility.SetDirty(settings);
        }

        public void Validate(List<string> errors, List<string> warnings)
        {
            Prepare();
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            var addresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var entryCount = 0;
            foreach (var group in settings.groups)
            {
                if (group.Schemas.Count == 0)
                    errors.Add($"Addressable group '{group.Name}' has no schemas and will not be included in the build.");
                foreach (var entry in group.entries)
                {
                    entryCount++;
                    var assetPath = AssetDatabase.GUIDToAssetPath(entry.guid);
                    if (string.IsNullOrEmpty(assetPath))
                        errors.Add($"Addressable '{entry.address}' references a missing asset GUID {entry.guid}.");
                    if (!addresses.TryAdd(entry.address, assetPath))
                        warnings.Add($"Addressable address '{entry.address}' is used by multiple assets.");
                }
            }
            if (entryCount == 0)
                warnings.Add("Addressables has no entries. Menu, gameplay and UI content cannot be loaded yet.");
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config?.Update.Enabled == true)
            {
                if (!settings.DisableCatalogUpdateOnStartup)
                    errors.Add("Disable Addressables automatic catalog updates when managed resource updates are enabled.");
                if (!settings.EnableJsonCatalog)
                    errors.Add("Addressables JSON catalogs are required for explicit-version resource updates.");
                if (!settings.BuildRemoteCatalog)
                    errors.Add("Addressables remote catalogs are required for managed resource updates.");
            }
        }

        public ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context)
        {
            if (context.Backend != Backend)
                throw new InvalidOperationException("Addressables cannot build a resource manifest for another backend.");
            if (EditorUserBuildSettings.activeBuildTarget != context.Target)
                throw new InvalidOperationException(
                    $"Addressables active build target '{EditorUserBuildSettings.activeBuildTarget}' does not match resource target '{context.Target}'.");
            Prepare();
            var settings = AddressableAssetSettingsDefaultObject.Settings!;
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            var stagingPath = Path.GetFullPath(Path.Combine(remoteRoot, ".staging", $"{context.NativeVersion}-{Guid.NewGuid():N}"));
            var previousBuildPath = settings.profileSettings.GetValueByName(settings.activeProfileId, "Remote.BuildPath");
            var previousLoadPath = settings.profileSettings.GetValueByName(settings.activeProfileId, "Remote.LoadPath");
            var previousCatalogLoadPathId = settings.RemoteCatalogLoadPath.Id;
            var previousGroupPaths = new List<(BundledAssetGroupSchema Schema, string BuildPathId, string LoadPathId)>();
            var previousPlayerVersion = settings.OverridePlayerVersion;
            try
            {
                Directory.CreateDirectory(stagingPath);
                settings.OverridePlayerVersion = context.NativeVersion;
                settings.CatalogRequestsTimeout = Mathf.Max(1, ResourceProviderConfigUtility.LoadConfig()?.Update.RequestTimeoutSeconds ?? 60);
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.BuildPath", stagingPath);
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.LoadPath", stagingPath);
                settings.RemoteCatalogLoadPath.SetVariableByName(settings, "Remote.LoadPath");
                foreach (var group in settings.groups)
                {
                    var schema = group.GetSchema<BundledAssetGroupSchema>();
                    if (schema == null || !schema.IncludeInBuild)
                        continue;
                    previousGroupPaths.Add((schema, schema.BuildPath.Id, schema.LoadPath.Id));
                    schema.BuildPath.SetVariableByName(settings, "Remote.BuildPath");
                    schema.LoadPath.SetVariableByName(settings, "Remote.LoadPath");
                    EditorUtility.SetDirty(schema);
                }
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
                AddressableAssetSettings.BuildPlayerContent(out var result);
                if (!string.IsNullOrEmpty(result.Error))
                    throw new InvalidOperationException($"Addressables content build failed: {result.Error}");
                return ResourceUpdateManifestGenerator.Publish(context, stagingPath, $"catalog_{context.NativeVersion}.json");
            }
            finally
            {
                foreach (var (schema, buildPathId, loadPathId) in previousGroupPaths)
                {
                    schema.BuildPath.SetVariableById(settings, buildPathId);
                    schema.LoadPath.SetVariableById(settings, loadPathId);
                    EditorUtility.SetDirty(schema);
                }
                if (string.IsNullOrEmpty(previousCatalogLoadPathId))
                    settings.RemoteCatalogLoadPath = new ProfileValueReference();
                else
                    settings.RemoteCatalogLoadPath.SetVariableById(settings, previousCatalogLoadPathId);
                settings.OverridePlayerVersion = previousPlayerVersion;
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.BuildPath", previousBuildPath);
                settings.profileSettings.SetValue(settings.activeProfileId, "Remote.LoadPath", previousLoadPath);
                EditorUtility.SetDirty(settings);
                AssetDatabase.SaveAssets();
                if (Directory.Exists(stagingPath))
                    Directory.Delete(stagingPath, recursive: true);
            }
        }
    }
}
