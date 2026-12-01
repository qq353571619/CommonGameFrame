#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Frame.Core;
using Frame.Editor.HotUpdate;
using Frame.Resources.Editor;
using UnityEditor;
using UnityEditor.Build;
using UnityEngine;

namespace Frame.Editor
{
    public static class ProjectValidator
    {
        [MenuItem("Common Frame/Validate Project", priority = 40)]
        public static void ValidateFromMenu() => Validate();

        public static bool Validate()
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            if (EditorUtility.scriptCompilationFailed)
                errors.Add("C# compilation failed. Fix compiler errors before continuing.");
            if (string.IsNullOrWhiteSpace(PlayerSettings.companyName) || PlayerSettings.companyName == "DefaultCompany")
                errors.Add("Set a real Company Name in Project Settings.");
            if (!Frame.Resources.ResourceVersion.TryParse(PlayerSettings.bundleVersion, out _))
                errors.Add($"Bundle Version '{PlayerSettings.bundleVersion}' is not numeric SemVer.");

            var config = AssetDatabase.LoadAssetAtPath<CommonBuildConfig>(ModuleCatalogFactory.ConfigDirectory + "/CommonBuildConfig.asset");
            if (config == null)
            {
                warnings.Add("Build config is missing. BuildRunner will create the default config.");
            }
            else
            {
                if (string.IsNullOrWhiteSpace(config.ProductName))
                    errors.Add("Build Config ProductName is required.");
                if (config.BuildNumber <= 0)
                    errors.Add("Build Config BuildNumber must be greater than zero.");
                if (string.IsNullOrWhiteSpace(config.ApplicationIdentifier))
                    errors.Add("Build Config ApplicationIdentifier is required.");
                if (string.IsNullOrWhiteSpace(config.OutputRoot) || Path.IsPathRooted(config.OutputRoot) ||
                    config.OutputRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment == ".."))
                    errors.Add("Build Config OutputRoot must be a relative path inside the Unity project.");
            }

            var hotUpdateProfile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(HotUpdateProfileFactory.ProfilePath);
            if (hotUpdateProfile == null)
                warnings.Add("Hot Update Profile is missing. BuildRunner will create a disabled profile.");

            ModuleCatalog? catalog = null;
            if (!File.Exists(BootstrapSceneGenerator.ScenePath))
            {
                errors.Add($"Bootstrap scene is missing: {BootstrapSceneGenerator.ScenePath}");
            }
            else
            {
                ValidateBootstrapScene(BootstrapSceneGenerator.ScenePath, errors);
                if (!EditorBuildSettings.scenes.Any(scene => scene.enabled && scene.path == BootstrapSceneGenerator.ScenePath))
                    errors.Add("Bootstrap scene must be enabled in Build Settings.");
                catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(ModuleCatalogFactory.CatalogPath);
                if (catalog == null)
                    errors.Add($"Module catalog is missing: {ModuleCatalogFactory.CatalogPath}");
                else
                {
                    try
                    {
                        ModuleGraph.Resolve(catalog.Modules);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception.Message);
                    }

                    if (hotUpdateProfile is { Enabled: true })
                    {
                        var target = EditorUserBuildSettings.activeBuildTarget;
                        var namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
                        var scriptingBackend = PlayerSettings.GetScriptingBackend(namedTarget);
                        errors.AddRange(HotUpdatePolicyValidator.Validate(hotUpdateProfile, target, scriptingBackend, catalog));
                        try
                        {
                            var context = new HotUpdateBuildContext(
                                hotUpdateProfile,
                                catalog,
                                target,
                                EditorUserBuildSettings.development,
                                scriptingBackend,
                                config?.Version ?? "0.0.0",
                                config?.BuildNumber ?? 0);
                            HotUpdateBuildHooks.Validate(hotUpdateProfile, context);
                        }
                        catch (Exception exception)
                        {
                            errors.Add(exception.Message);
                        }
                    }
                }
            }

            try
            {
                ResourceBackendEditorUtility.GetSelectedHook().Validate(errors, warnings);
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
            }
            if (PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android) == "com.DefaultCompany.GameClient")
                warnings.Add("Change the Android application identifier before publishing.");

            foreach (var warning in warnings)
                Debug.LogWarning($"[Project Validation] {warning}");
            foreach (var error in errors)
                Debug.LogError($"[Project Validation] {error}");
            if (errors.Count == 0)
                Debug.Log($"[Project Validation] Passed with {warnings.Count} warning(s).");
            return errors.Count == 0;
        }

        private static void ValidateBootstrapScene(string scenePath, List<string> errors)
        {
            var sceneText = File.ReadAllText(scenePath);
            const string bootstrapIdentifier = "m_EditorClassIdentifier: Frame.Core::Frame.Core.CommonBootstrap";
            if (!sceneText.Contains(bootstrapIdentifier, StringComparison.Ordinal))
                errors.Add($"Bootstrap scene does not contain a CommonBootstrap component: {scenePath}");

            var missingScripts = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in Regex.Matches(sceneText, @"m_Script:\s*\{fileID:\s*11500000,\s*guid:\s*([0-9a-fA-F]{32})"))
            {
                var guid = match.Groups[1].Value;
                if (string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(guid)))
                    missingScripts.Add(guid);
            }
            foreach (var guid in missingScripts)
                errors.Add($"Bootstrap scene references missing script GUID {guid}: {scenePath}");
        }
    }
}
