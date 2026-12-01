#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Frame.Resources.Editor
{
    public interface IResourceBackendEditorHook
    {
        ResourceBackend Backend { get; }
        void Prepare();
        void Validate(List<string> errors, List<string> warnings);
        ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context);
    }

    public static class ResourceProviderConfigUtility
    {
        public const string ConfigDirectory = "Assets/_Project/Resources";
        public const string ConfigPath = ConfigDirectory + "/ResourceProviderConfig.asset";

        public static ResourceProviderConfig EnsureConfig()
        {
            Directory.CreateDirectory(ConfigDirectory);
            var config = AssetDatabase.LoadAssetAtPath<ResourceProviderConfig>(ConfigPath);
            if (config != null)
                return config;

            config = ScriptableObject.CreateInstance<ResourceProviderConfig>();
            AssetDatabase.CreateAsset(config, ConfigPath);
            AssetDatabase.SaveAssets();
            return config;
        }

        public static ResourceProviderConfig? LoadConfig()
            => AssetDatabase.LoadAssetAtPath<ResourceProviderConfig>(ConfigPath);
    }

    public static class ResourceBackendEditorUtility
    {
        public static IResourceBackendEditorHook? FindHook(ResourceBackend backend)
        {
            var types = TypeCache.GetTypesDerivedFrom<IResourceBackendEditorHook>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .ToArray();
            IResourceBackendEditorHook? match = null;
            foreach (var type in types)
            {
                var hook = (IResourceBackendEditorHook)Activator.CreateInstance(type, nonPublic: true)!;
                if (hook.Backend != backend)
                    continue;
                if (match != null)
                    throw new InvalidOperationException($"Multiple editor hooks were found for resource backend '{backend}'.");
                match = hook;
            }
            return match;
        }

        public static IResourceBackendEditorHook GetSelectedHook()
        {
            var config = ResourceProviderConfigUtility.LoadConfig();
            var backend = config?.Backend;
            if (backend == null)
                backend = FindHook(ResourceBackend.Addressables) != null
                    ? ResourceBackend.Addressables
                    : ResourceBackend.YooAsset;
            return FindHook(backend.Value) ?? throw new InvalidOperationException(
                $"Resource backend '{backend}' is not ready. Open Common Frame > Resources, install the backend and wait for compilation.");
        }
    }
}
