#nullable enable

using System;
using System.IO;
using Frame.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Frame.Editor
{
    public static class BootstrapSceneGenerator
    {
        public const string SceneDirectory = "Assets/_Project/Scenes";
        public const string ScenePath = SceneDirectory + "/Bootstrap.unity";

        [MenuItem("Common Frame/Generate Bootstrap Scene", priority = 21)]
        public static void GenerateFromMenu() => Generate(interactive: true);

        public static void Generate(bool interactive)
        {
            if (interactive && !EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo())
                return;
            Directory.CreateDirectory(SceneDirectory);
            var catalog = ModuleCatalogFactory.EnsureCatalog();
            var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var bootstrapObject = new GameObject("CommonBootstrap");
            var bootstrap = bootstrapObject.AddComponent<CommonBootstrap>();
            bootstrap.SetCatalog(catalog);
            var hotUpdateProfile = HotUpdate.HotUpdateProfileFactory.Load();
            bootstrap.ConfigureHotUpdate(
                hotUpdateProfile.Enabled,
                hotUpdateProfile.CodePackageName,
                hotUpdateProfile.FailurePolicy,
                activateBundledPackage: true);
            EditorSceneManager.SaveScene(scene, ScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, enabled: true) };
            AssetDatabase.SaveAssets();
            Debug.Log($"Bootstrap scene ready: {ScenePath}");
        }

        public static void EnsureScene()
        {
            if (!File.Exists(ScenePath))
            {
                Generate(interactive: false);
                return;
            }

            var scene = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            var bootstrap = UnityEngine.Object.FindAnyObjectByType<CommonBootstrap>();
            if (bootstrap == null)
                throw new InvalidOperationException($"Bootstrap scene '{ScenePath}' does not contain CommonBootstrap.");
            var hotUpdateProfile = HotUpdate.HotUpdateProfileFactory.Load();
            bootstrap.ConfigureHotUpdate(
                hotUpdateProfile.Enabled,
                hotUpdateProfile.CodePackageName,
                hotUpdateProfile.FailurePolicy,
                activateBundledPackage: true);
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, enabled: true) };
        }
    }
}
