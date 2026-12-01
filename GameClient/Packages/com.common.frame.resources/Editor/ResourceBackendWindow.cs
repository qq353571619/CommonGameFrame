#nullable enable

using System;
using System.IO;
using System.Text;
using Frame.Resources;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using Object = UnityEngine.Object;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Frame.Resources.Editor
{
    public sealed class ResourceBackendWindow : EditorWindow
    {
        private ResourceBackend _backend = ResourceBackend.Addressables;
        private string _packageName = ResourceProviderConfig.DefaultPackageName;
        private ResourceUpdateConfig _update = new();
        private string _status = "Select a resource backend and apply the selection.";
        private bool _busy;

        [MenuItem("Common Frame/Resources", priority = 21)]
        public static void Open()
        {
            var window = GetWindow<ResourceBackendWindow>("Resource Backend");
            window.minSize = new Vector2(520f, 260f);
            window.RefreshSelection();
            window.Show();
        }

        private void OnEnable() => RefreshSelection();

        private void RefreshSelection()
        {
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config == null)
                return;
            _backend = config.Backend;
            _packageName = config.PackageName;
            _update = config.Update.Clone();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Resource Backend", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "The resource service and all consumers use the same interface. Applying a backend installs its package when needed; installed adapters compile automatically.",
                MessageType.Info);

            _backend = (ResourceBackend)EditorGUILayout.EnumPopup("Provider", _backend);
            if (_backend == ResourceBackend.YooAsset)
                _packageName = EditorGUILayout.TextField("Resource Package Name", _packageName);

            var packageName = ResourceBackendInstaller.GetPackageName(_backend);
            var installed = ResourceBackendInstaller.IsInstalled(_backend);
            EditorGUILayout.LabelField("UPM Package", packageName);
            EditorGUILayout.LabelField("Status", installed ? $"Installed ({ResourceBackendInstaller.GetInstalledVersion(_backend)})" : "Not installed");

            DrawUpdateConfiguration();

            using (new EditorGUI.DisabledScope(_busy || EditorUtility.scriptCompilationFailed || (_backend == ResourceBackend.YooAsset && string.IsNullOrWhiteSpace(_packageName))))
            {
                if (GUILayout.Button(_busy ? "Installing..." : "Install / Select Backend"))
                    ApplySelection();
            }

            EditorGUILayout.HelpBox(_status, MessageType.None);
            if (_backend == ResourceBackend.Addressables)
                EditorGUILayout.HelpBox("Addressables entries are managed in Window > Asset Management > Addressables > Groups.", MessageType.None);
            else
                EditorGUILayout.HelpBox("YooAsset collector and package settings are prepared automatically after compilation.", MessageType.None);
        }

        private void DrawUpdateConfiguration()
        {
            _update.Enabled = EditorGUILayout.ToggleLeft("Managed Resource Updates", _update.Enabled);
            using (new EditorGUI.DisabledScope(!_update.Enabled))
            {
                _update.VersionManifestUrl = EditorGUILayout.TextField("Version Manifest URL", _update.VersionManifestUrl);
                _update.RemoteContentBaseUrl = EditorGUILayout.TextField("Remote Content URL", _update.RemoteContentBaseUrl);
                _update.CheckOnInitialize = EditorGUILayout.Toggle("Check On Initialize", _update.CheckOnInitialize);
                _update.MaximumConcurrency = EditorGUILayout.IntSlider("Max Concurrent Requests", _update.MaximumConcurrency, 1, 32);
                _update.RetryCount = EditorGUILayout.IntSlider("Retry Count", _update.RetryCount, 0, 10);
                _update.RequestTimeoutSeconds = EditorGUILayout.IntSlider("Request Timeout (s)", _update.RequestTimeoutSeconds, 1, 300);
                _update.MaximumManifestBytes = EditorGUILayout.IntField("Max Manifest Bytes", _update.MaximumManifestBytes);
            }
        }

        private void ApplySelection()
        {
            if (_update.Enabled)
            {
                try
                {
                    _update.Validate();
                }
                catch (Exception exception)
                {
                    _status = exception.Message;
                    Repaint();
                    return;
                }
            }

            _busy = true;
            _status = "Installing and configuring the selected backend...";
            ResourceBackendInstaller.Apply(_backend, _packageName, _update, message =>
            {
                _busy = false;
                _status = message;
                Repaint();
            });
        }
    }

    internal static class ResourceBackendInstaller
    {
        private const string AddressablesPackageName = "com.unity.addressables";
        private const string YooAssetPackageName = "com.tuyoogame.yooasset";
        private const string OpenUpmRegistryName = "package.openupm.com";
        private const string OpenUpmRegistryUrl = "https://package.openupm.com";

        public static string GetPackageName(ResourceBackend backend) => backend switch
        {
            ResourceBackend.Addressables => AddressablesPackageName,
            ResourceBackend.YooAsset => YooAssetPackageName,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };

        public static bool IsInstalled(ResourceBackend backend)
            => PackageInfo.FindForPackageName(GetPackageName(backend)) != null;

        public static string GetInstalledVersion(ResourceBackend backend)
            => PackageInfo.FindForPackageName(GetPackageName(backend))?.version ?? "Unknown";

        public static void Apply(ResourceBackend backend, string packageName, ResourceUpdateConfig update, Action<string> completed)
        {
            if (backend == ResourceBackend.YooAsset && string.IsNullOrWhiteSpace(packageName))
                throw new ArgumentException("A YooAsset package name is required.", nameof(packageName));

            if (IsInstalled(backend))
            {
                SelectBackend(backend, packageName, update);
                AssetDatabase.Refresh();
                var hook = ResourceBackendEditorUtility.FindHook(backend);
                if (hook == null)
                {
                    completed($"Selected '{backend}', but its adapter is not compiled. Install a supported package version and recompile.");
                    return;
                }
                hook.Prepare();
                completed($"Selected '{backend}'. The adapter is compiled from the installed package.");
                return;
            }

            var packageReference = backend == ResourceBackend.Addressables
                ? AddressablesPackageName + "@5.0.0"
                : YooAssetPackageName + "@3.0.7";
            if (backend == ResourceBackend.YooAsset && EnsureOpenUpmRegistry())
            {
                Client.Resolve();
                AddPackageWhenReady(packageReference, PackageInstalled, PackageInstallFailed);
            }
            else
            {
                var request = Client.Add(packageReference);
                Observe(request, success =>
                {
                    if (success)
                        PackageInstalled();
                    else
                        PackageInstallFailed(request.Error?.message);
                });
            }

            void PackageInstalled()
            {
                SelectBackend(backend, packageName, update);
                AssetDatabase.Refresh();
                completed($"Installed and selected '{backend}'. Wait for compilation and backend setup to finish.");
            }

            void PackageInstallFailed(string? error)
            {
                var detail = string.IsNullOrWhiteSpace(error) ? "Unknown error" : error!.TrimEnd().TrimEnd('.');
                completed($"Could not install '{GetPackageName(backend)}': {detail}. Check Package Manager for details.");
            }
        }

        private static void Observe(Request request, Action<bool> completed)
        {
            EditorApplication.update += Check;
            void Check()
            {
                if (!request.IsCompleted)
                    return;
                EditorApplication.update -= Check;
                completed(request.Status == StatusCode.Success);
            }
        }

        private static void AddPackageWhenReady(
            string packageReference,
            Action completed,
            Action<string?> failed)
        {
            AddRequest? request = null;
            var deadline = DateTime.UtcNow.AddSeconds(30);
            var nextAttempt = DateTime.MinValue;
            EditorApplication.update += Check;
            void Check()
            {
                if (request != null)
                {
                    if (!request.IsCompleted)
                        return;
                    if (request.Status == StatusCode.Success)
                    {
                        EditorApplication.update -= Check;
                        completed();
                        return;
                    }

                    var error = request.Error?.message;
                    request = null;
                    if (DateTime.UtcNow >= deadline)
                    {
                        EditorApplication.update -= Check;
                        failed(error);
                        return;
                    }
                }

                if (DateTime.UtcNow < nextAttempt)
                    return;
                nextAttempt = DateTime.UtcNow.AddSeconds(1);
                request = Client.Add(packageReference);
            }
        }

        private static void SelectBackend(ResourceBackend backend, string packageName, ResourceUpdateConfig update)
        {
            var config = ResourceProviderConfigUtility.EnsureConfig();
            config.Backend = backend;
            config.PackageName = packageName;
            config.Update = update.Clone();
            EditorUtility.SetDirty(config);
            AssetDatabase.SaveAssets();
        }

        private static bool EnsureOpenUpmRegistry()
        {
            var manifestPath = Path.Combine(Application.dataPath, "..", "Packages", "manifest.json");
            var json = File.ReadAllText(manifestPath);
            var collection = JsonUtility.FromJson<ManifestRegistries>(json)
                ?? throw new InvalidOperationException("Packages/manifest.json is invalid.");
            var registries = collection.scopedRegistries ?? Array.Empty<RegistryDefinition>();
            RegistryDefinition? registry = null;
            foreach (var candidate in registries)
            {
                if (candidate.name == OpenUpmRegistryName || candidate.url == OpenUpmRegistryUrl)
                {
                    registry = candidate;
                    break;
                }
            }

            if (registry != null)
            {
                var scopes = registry.scopes ?? Array.Empty<string>();
                if (Array.Exists(scopes, scope => scope == YooAssetPackageName))
                    return false;
                Array.Resize(ref scopes, scopes.Length + 1);
                scopes[scopes.Length - 1] = YooAssetPackageName;
                registry.scopes = scopes;
            }
            else
            {
                registry = new RegistryDefinition
                {
                    name = OpenUpmRegistryName,
                    url = OpenUpmRegistryUrl,
                    scopes = new[] { YooAssetPackageName }
                };
                Array.Resize(ref registries, registries.Length + 1);
                registries[registries.Length - 1] = registry;
                collection.scopedRegistries = registries;
            }

            var updated = JsonUtility.ToJson(collection, prettyPrint: true);
            const string property = "\"scopedRegistries\"";
            var updatedPropertyIndex = updated.IndexOf(property, StringComparison.Ordinal);
            var updatedStart = updated.IndexOf('[', updatedPropertyIndex);
            var updatedEnd = FindClosingBracket(updated, updatedStart);
            var replacement = updated.Substring(updatedStart, updatedEnd - updatedStart + 1);

            var propertyIndex = json.IndexOf(property, StringComparison.Ordinal);
            if (propertyIndex < 0)
            {
                json = json.Insert(json.IndexOf('{') + 1, $"\n  {property}: {replacement},");
            }
            else
            {
                var arrayStart = json.IndexOf('[', propertyIndex);
                var arrayEnd = FindClosingBracket(json, arrayStart);
                json = json.Remove(arrayStart, arrayEnd - arrayStart + 1).Insert(arrayStart, replacement);
            }
            File.WriteAllText(manifestPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }

        private static int FindClosingBracket(string json, int openIndex)
        {
            var depth = 0;
            var inString = false;
            var escaped = false;
            for (var index = openIndex; index < json.Length; index++)
            {
                var character = json[index];
                if (inString)
                {
                    if (escaped)
                        escaped = false;
                    else if (character == '\\')
                        escaped = true;
                    else if (character == '"')
                        inString = false;
                    continue;
                }
                if (character == '"')
                    inString = true;
                else if (character == '[')
                    depth++;
                else if (character == ']' && --depth == 0)
                    return index;
            }
            throw new InvalidOperationException("Packages/manifest.json contains an invalid scopedRegistries array.");
        }

        [Serializable]
        private sealed class ManifestRegistries
        {
            public RegistryDefinition[] scopedRegistries = Array.Empty<RegistryDefinition>();
        }

        [Serializable]
        private sealed class RegistryDefinition
        {
            public string name = string.Empty;
            public string url = string.Empty;
            public string[] scopes = Array.Empty<string>();
        }
    }

    internal static class ResourceBackendEditorBootstrap
    {
        [InitializeOnLoadMethod]
        private static void InitializeSelectedBackend()
        {
            try
            {
                var config = ResourceProviderConfigUtility.LoadConfig();
                if (config == null)
                    return;
                if (!ResourceBackendInstaller.IsInstalled(config.Backend))
                {
                    Debug.LogError($"Resource backend '{config.Backend}' is selected but its UPM package is missing. Open Common Frame > Resources to install it.");
                    return;
                }

                ResourceBackendEditorUtility.FindHook(config.Backend)?.Prepare();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }
    }
}
