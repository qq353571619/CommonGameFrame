#nullable enable

using System;
using System.IO;
using System.Linq;
using Frame.Core;
using Frame.Editor.HotUpdate;
using Frame.Resources;
using Frame.Resources.Editor;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;

namespace Frame.Editor
{
    public static class BuildRunner
    {
        private const string MenuRoot = "Common Frame/Build/";
        private static TestRunnerApi? _testRunner;

        [MenuItem(MenuRoot + "Windows Mono Development", priority = 100)]
        public static void BuildWindowsMonoDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true, CommonScriptingBackend.Mono);

        [MenuItem(MenuRoot + "Windows Development (Configured Backend)", priority = 101)]
        public static void BuildWindowsDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true);

        [MenuItem(MenuRoot + "Windows IL2CPP Development", priority = 102)]
        public static void BuildWindowsIl2CppDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true, CommonScriptingBackend.Il2Cpp);

        [MenuItem(MenuRoot + "Windows Release", priority = 103)]
        public static void BuildWindowsRelease() => Build(BuildTarget.StandaloneWindows64, development: false);

        [MenuItem(MenuRoot + "macOS Development", priority = 102)]
        public static void BuildMacDevelopment() => Build(BuildTarget.StandaloneOSX, development: true);

        [MenuItem(MenuRoot + "macOS Release", priority = 103)]
        public static void BuildMacRelease() => Build(BuildTarget.StandaloneOSX, development: false);

        [MenuItem(MenuRoot + "Linux Development", priority = 104)]
        public static void BuildLinuxDevelopment() => Build(BuildTarget.StandaloneLinux64, development: true);

        [MenuItem(MenuRoot + "Linux Release", priority = 105)]
        public static void BuildLinuxRelease() => Build(BuildTarget.StandaloneLinux64, development: false);

        [MenuItem(MenuRoot + "Android Development", priority = 110)]
        public static void BuildAndroidDevelopment() => Build(BuildTarget.Android, development: true);

        [MenuItem(MenuRoot + "Android Release", priority = 111)]
        public static void BuildAndroidRelease() => Build(BuildTarget.Android, development: false);

        [MenuItem(MenuRoot + "iOS Development", priority = 120)]
        public static void BuildIosDevelopment() => Build(BuildTarget.iOS, development: true);

        [MenuItem(MenuRoot + "iOS Release", priority = 121)]
        public static void BuildIosRelease() => Build(BuildTarget.iOS, development: false);

        [MenuItem(MenuRoot + "WebGL Development", priority = 130)]
        public static void BuildWebGlDevelopment() => Build(BuildTarget.WebGL, development: true);

        [MenuItem(MenuRoot + "WebGL Release", priority = 131)]
        public static void BuildWebGlRelease() => Build(BuildTarget.WebGL, development: false);

        [MenuItem("Common Frame/Run EditMode Tests", priority = 41)]
        public static void RunAllTests()
        {
            _testRunner = ScriptableObject.CreateInstance<TestRunnerApi>();
            _testRunner.RegisterCallbacks(new TestCallbacks(_testRunner));
            _testRunner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode }));
        }

        public static BuildResult Build(BuildTarget target, bool development, CommonScriptingBackend? desktopBackendOverride = null)
        {
            var config = BuildConfig();
            ValidateConfig(config);
            var hotUpdateProfile = HotUpdateProfileFactory.Load();
            var catalog = ModuleCatalogFactory.EnsureCatalog();
            BootstrapSceneGenerator.EnsureScene();

            var originalTarget = EditorUserBuildSettings.activeBuildTarget;
            var snapshot = PlayerSettingsSnapshot.Capture(target);
            HotUpdateBuildArtifacts? hotUpdateArtifacts = null;
            Action restoreSigning = static () => { };
            try
            {
                var group = GetBuildTargetGroup(target);
                if (!EditorUserBuildSettings.SwitchActiveBuildTarget(group, target))
                    throw new InvalidOperationException($"Required build modules for {target} are not installed.");

                var scriptingBackend = GetScriptingBackend(target, development, config, desktopBackendOverride);
                ApplyPlayerSettings(config, target, development, scriptingBackend);
                restoreSigning = ConfigureSigning(target, development);
                EditorUserBuildSettings.development = development;
                if (!hotUpdateProfile.Enabled)
                    HotUpdateBuildHooks.DisableAll();
                var hotUpdateContext = new HotUpdateBuildContext(
                    hotUpdateProfile,
                    catalog,
                    target,
                    development,
                    scriptingBackend,
                    config.Version,
                    config.BuildNumber);
                HotUpdateBuildHooks.Validate(hotUpdateProfile, hotUpdateContext);
                if (!ProjectValidator.Validate())
                    throw new InvalidOperationException("Project validation failed. Build aborted.");

                hotUpdateArtifacts = HotUpdateBuildHooks.Generate(hotUpdateProfile, hotUpdateContext);
                if (config.BuildResourceContent)
                {
                    var hook = ResourceBackendEditorUtility.GetSelectedHook();
                    var resourceConfig = ResourceProviderConfigUtility.LoadConfig();
                    if (resourceConfig == null)
                    {
                        resourceConfig = ResourceProviderConfigUtility.EnsureConfig();
                        resourceConfig.Backend = hook.Backend;
                        EditorUtility.SetDirty(resourceConfig);
                        AssetDatabase.SaveAssets();
                    }
                    var backend = hook.Backend;
                    var packageName = string.IsNullOrWhiteSpace(resourceConfig.PackageName)
                        ? ResourceProviderConfig.DefaultPackageName
                        : resourceConfig.PackageName;
                    var resourceOutput = Path.GetFullPath(Path.Combine(
                        Path.GetDirectoryName(Application.dataPath)!,
                        config.OutputRoot,
                        "ResourceContent",
                        target.ToString(),
                        backend.ToString()));
                    var resourceContext = new ResourceUpdateBuildContext(
                        backend,
                        packageName,
                        target,
                        config.Version,
                        config.BuildNumber,
                        config.ResourceContentRevision,
                        resourceOutput,
                        resourceConfig.Update.Enabled);
                    hook.Prepare();
                    var resourceArtifacts = hook.Build(resourceContext);
                    Debug.Log($"Resource content manifest: {resourceArtifacts.ManifestPath}");
                }
                if (!hotUpdateProfile.Enabled)
                    RemoveBundledHotUpdatePackage(hotUpdateProfile.CodePackageName);

                var variant = GetVariant(development, scriptingBackend, hotUpdateProfile.Enabled);
                var outputDirectory = Path.Combine(config.OutputRoot, GetOutputFolder(target), $"{config.Version}-b{config.BuildNumber}-{variant}");
                Directory.CreateDirectory(outputDirectory);
                if (hotUpdateArtifacts != null)
                    ExportHotUpdatePackage(hotUpdateArtifacts, hotUpdateProfile, outputDirectory);
                var executableName = GetExecutableName(target, config);
                var outputPath = Path.Combine(outputDirectory, executableName);
                var buildOptions = development ? BuildOptions.Development | BuildOptions.AllowDebugging : BuildOptions.None;
                if (target == BuildTarget.Android)
                    EditorUserBuildSettings.buildAppBundle = config.AndroidAppBundle;
                var options = new BuildPlayerOptions
                {
                    scenes = new[] { BootstrapSceneGenerator.ScenePath },
                    target = target,
                    targetGroup = group,
                    locationPathName = outputPath,
                    options = buildOptions
                };
                var summary = BuildPipeline.BuildPlayer(options).summary;
                WriteBuildReport(config, target, development, scriptingBackend, outputPath, summary, hotUpdateProfile, hotUpdateArtifacts);
                if (summary.result != BuildResult.Succeeded)
                    throw new InvalidOperationException($"Player build ended with {summary.result}. See {outputDirectory}.");
                BuildArtifactChecksum.Write(outputPath);
                Debug.Log($"Build succeeded: {Path.GetFullPath(outputPath)}");
                return summary.result;
            }
            finally
            {
                try
                {
                    hotUpdateArtifacts?.Dispose();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }

                try
                {
                    restoreSigning();
                    snapshot.Restore();
                    if (originalTarget != target && EditorUserBuildSettings.activeBuildTarget != originalTarget)
                    {
                        var originalGroup = BuildPipeline.GetBuildTargetGroup(originalTarget);
                        if (!EditorUserBuildSettings.SwitchActiveBuildTarget(originalGroup, originalTarget))
                            Debug.LogWarning($"Could not restore the original build target '{originalTarget}'.");
                    }
                    AssetDatabase.SaveAssets();
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
        }

        public static void ExportHotUpdatePackage(
            HotUpdateBuildArtifacts artifacts,
            HotUpdateProfile profile,
            string outputDirectory)
        {
            if (artifacts == null)
                throw new ArgumentNullException(nameof(artifacts));
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            if (string.IsNullOrWhiteSpace(artifacts.ManifestPath) || !File.Exists(artifacts.ManifestPath))
                throw new FileNotFoundException("Hot update manifest artifact is missing.", artifacts.ManifestPath);
            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(profile.CodePackageName);
            var outputPackage = Path.Combine(Path.GetFullPath(outputDirectory), codePackageName);
            var streamingPackage = Path.Combine(Application.dataPath, "StreamingAssets", codePackageName);
            CopyPackage(artifacts, outputPackage);
            CopyPackage(artifacts, streamingPackage);
            AssetDatabase.Refresh();
        }

        public static void RemoveBundledHotUpdatePackage(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var packageDirectory = Path.Combine(Application.dataPath, "StreamingAssets", name);
            if (Directory.Exists(packageDirectory))
                Directory.Delete(packageDirectory, recursive: true);
            AssetDatabase.Refresh();
        }

        private static void CopyPackage(HotUpdateBuildArtifacts artifacts, string packageDirectory)
        {
            if (Directory.Exists(packageDirectory))
                Directory.Delete(packageDirectory, recursive: true);
            Directory.CreateDirectory(packageDirectory);
            foreach (var path in artifacts.HotUpdateAssemblyPaths.Concat(artifacts.MetadataPaths))
                File.Copy(path, Path.Combine(packageDirectory, Path.GetFileName(path)), overwrite: true);
            File.Copy(artifacts.ManifestPath!, Path.Combine(packageDirectory, HotUpdateManifestGenerator.ManifestFileName), overwrite: true);
        }

        private static void ValidateConfig(CommonBuildConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.CompanyName))
                throw new InvalidOperationException("CompanyName is required.");
            if (string.IsNullOrWhiteSpace(config.ProductName))
                throw new InvalidOperationException("ProductName is required.");
            if (!ResourceVersion.TryParse(config.Version, out _))
                throw new InvalidOperationException("Version must be a numeric semantic version such as 1.2.0.");
            if (config.BuildNumber <= 0)
                throw new InvalidOperationException("BuildNumber must be greater than zero.");
            if (config.ResourceContentRevision <= 0)
                throw new InvalidOperationException("ResourceContentRevision must be greater than zero.");
            if (string.IsNullOrWhiteSpace(config.ApplicationIdentifier))
                throw new InvalidOperationException("ApplicationIdentifier is required.");
            if (string.IsNullOrWhiteSpace(config.OutputRoot) || Path.IsPathRooted(config.OutputRoot) ||
                config.OutputRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment == ".."))
                throw new InvalidOperationException("OutputRoot must be a relative path inside the Unity project.");
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                if (config.ProductName.IndexOf(invalid) >= 0)
                    throw new InvalidOperationException("ProductName contains invalid file name characters.");
            }
        }

        private static void ApplyPlayerSettings(CommonBuildConfig config, BuildTarget target, bool development, ScriptingImplementation scriptingBackend)
        {
            PlayerSettings.companyName = config.CompanyName;
            PlayerSettings.productName = config.ProductName;
            PlayerSettings.bundleVersion = config.Version;
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, config.ApplicationIdentifier);
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, config.ApplicationIdentifier);
            PlayerSettings.Android.bundleVersionCode = config.BuildNumber;
            PlayerSettings.usePlayerLog = development;
            PlayerSettings.SetScriptingBackend(GetNamedBuildTarget(target), scriptingBackend);
        }

        public static CommonBuildConfig BuildConfig()
        {
            var path = ModuleCatalogFactory.ConfigDirectory + "/CommonBuildConfig.asset";
            var config = AssetDatabase.LoadAssetAtPath<CommonBuildConfig>(path);
            if (config != null)
                return config;
            Directory.CreateDirectory(ModuleCatalogFactory.ConfigDirectory);
            config = ScriptableObject.CreateInstance<CommonBuildConfig>();
            AssetDatabase.CreateAsset(config, path);
            AssetDatabase.SaveAssets();
            return config;
        }

        private static Action ConfigureSigning(BuildTarget target, bool development)
        {
            if (target == BuildTarget.Android)
            {
                if (development)
                    return () => { };

                var keystorePath = RequiredEnvironmentVariable("UNITY_ANDROID_KEYSTORE_PATH");
                var keystorePassword = RequiredEnvironmentVariable("UNITY_ANDROID_KEYSTORE_PASS");
                var keyAlias = RequiredEnvironmentVariable("UNITY_ANDROID_KEY_ALIAS");
                var keyAliasPassword = RequiredEnvironmentVariable("UNITY_ANDROID_KEY_ALIAS_PASS");
                var originalUseCustomKeystore = PlayerSettings.Android.useCustomKeystore;
                var originalKeystorePath = PlayerSettings.Android.keystoreName;
                var originalKeystorePassword = PlayerSettings.Android.keystorePass;
                var originalKeyAlias = PlayerSettings.Android.keyaliasName;
                var originalKeyAliasPassword = PlayerSettings.Android.keyaliasPass;
                PlayerSettings.Android.useCustomKeystore = true;
                PlayerSettings.Android.keystoreName = keystorePath;
                PlayerSettings.Android.keystorePass = keystorePassword;
                PlayerSettings.Android.keyaliasName = keyAlias;
                PlayerSettings.Android.keyaliasPass = keyAliasPassword;
                return () =>
                {
                    PlayerSettings.Android.useCustomKeystore = originalUseCustomKeystore;
                    PlayerSettings.Android.keystoreName = originalKeystorePath;
                    PlayerSettings.Android.keystorePass = originalKeystorePassword;
                    PlayerSettings.Android.keyaliasName = originalKeyAlias;
                    PlayerSettings.Android.keyaliasPass = originalKeyAliasPassword;
                    AssetDatabase.SaveAssets();
                };
            }
            if (target == BuildTarget.iOS)
            {
                var teamId = Environment.GetEnvironmentVariable("UNITY_IOS_TEAM_ID");
                if (string.IsNullOrWhiteSpace(teamId))
                    return () => { };
                var originalAutomaticSigning = PlayerSettings.iOS.appleEnableAutomaticSigning;
                var originalTeamId = PlayerSettings.iOS.appleDeveloperTeamID;
                PlayerSettings.iOS.appleEnableAutomaticSigning = true;
                PlayerSettings.iOS.appleDeveloperTeamID = teamId;
                return () =>
                {
                    PlayerSettings.iOS.appleEnableAutomaticSigning = originalAutomaticSigning;
                    PlayerSettings.iOS.appleDeveloperTeamID = originalTeamId;
                };
            }
            return () => { };
        }

        private static string RequiredEnvironmentVariable(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"Release signing requires environment variable '{name}'.");
            return value;
        }

        private static BuildTargetGroup GetBuildTargetGroup(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64 => BuildTargetGroup.Standalone,
            BuildTarget.Android => BuildTargetGroup.Android,
            BuildTarget.iOS => BuildTargetGroup.iOS,
            BuildTarget.WebGL => BuildTargetGroup.WebGL,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

        private static NamedBuildTarget GetNamedBuildTarget(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64 => NamedBuildTarget.Standalone,
            BuildTarget.Android => NamedBuildTarget.Android,
            BuildTarget.iOS => NamedBuildTarget.iOS,
            BuildTarget.WebGL => NamedBuildTarget.WebGL,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

        private static ScriptingImplementation GetScriptingBackend(
            BuildTarget target,
            bool development,
            CommonBuildConfig config,
            CommonScriptingBackend? desktopBackendOverride)
        {
            if (development && target is BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64)
                return (desktopBackendOverride ?? config.DesktopDevelopmentBackend) == CommonScriptingBackend.Mono
                    ? ScriptingImplementation.Mono2x
                    : ScriptingImplementation.IL2CPP;
            return ScriptingImplementation.IL2CPP;
        }

        private static string GetVariant(bool development, ScriptingImplementation scriptingBackend, bool hotUpdateEnabled)
            => $"{(development ? "development" : "release")}-{(scriptingBackend == ScriptingImplementation.Mono2x ? "mono" : "il2cpp")}{(hotUpdateEnabled ? "-hotupdate" : string.Empty)}";

        private static string GetOutputFolder(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 => "win-x64",
            BuildTarget.StandaloneOSX => "macos",
            BuildTarget.StandaloneLinux64 => "linux-x64",
            BuildTarget.Android => "android",
            BuildTarget.iOS => "ios",
            BuildTarget.WebGL => "webgl",
            _ => target.ToString()
        };

        private static string GetExecutableName(BuildTarget target, CommonBuildConfig config)
        {
            var name = config.ProductName.Replace(' ', '-');
            return target switch
            {
                BuildTarget.StandaloneWindows64 => $"{name}.exe",
                BuildTarget.StandaloneOSX => $"{name}.app",
                BuildTarget.Android => config.AndroidAppBundle ? $"{name}.aab" : $"{name}.apk",
                BuildTarget.iOS => name,
                BuildTarget.StandaloneLinux64 => name,
                BuildTarget.WebGL => name,
                _ => name
            };
        }

        private static void WriteBuildReport(
            CommonBuildConfig config,
            BuildTarget target,
            bool development,
            ScriptingImplementation scriptingBackend,
            string outputPath,
            BuildSummary summary,
            HotUpdateProfile hotUpdateProfile,
            HotUpdateBuildArtifacts? hotUpdateArtifacts)
        {
            var report = new SerializableBuildReport
            {
                Product = config.ProductName,
                Version = config.Version,
                BuildNumber = config.BuildNumber,
                Target = target.ToString(),
                Development = development,
                ScriptingBackend = scriptingBackend.ToString(),
                HotUpdateEnabled = hotUpdateProfile.Enabled,
                HotUpdateHook = hotUpdateProfile.Enabled ? hotUpdateProfile.BuildHookId : string.Empty,
                HotUpdateAssemblies = hotUpdateArtifacts?.HotUpdateAssemblyPaths.Select(Path.GetFileName).ToArray() ?? Array.Empty<string>(),
                HotUpdateManifest = hotUpdateArtifacts?.ManifestPath ?? string.Empty,
                Result = summary.result.ToString(),
                TotalSeconds = summary.totalTime.TotalSeconds,
                OutputBytes = (long)summary.totalSize,
                OutputPath = Path.GetFullPath(outputPath),
                UnityVersion = Application.unityVersion,
                CommitSha = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? string.Empty
            };
            var reportDirectory = Path.Combine(config.OutputRoot, "reports");
            Directory.CreateDirectory(reportDirectory);
            var variant = GetVariant(development, scriptingBackend, hotUpdateProfile.Enabled);
            var reportPath = Path.Combine(reportDirectory, $"{config.ProductName}-{target}-{variant}-{config.Version}-b{config.BuildNumber}.json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, prettyPrint: true));
        }

        private sealed class TestCallbacks : ICallbacks
        {
            private readonly TestRunnerApi _runner;
            public TestCallbacks(TestRunnerApi runner) => _runner = runner;
            public void RunStarted(ITestAdaptor testsToRun) => Debug.Log($"Running {testsToRun.TestCaseCount} EditMode tests.");
            public void RunFinished(ITestResultAdaptor result)
            {
                Debug.Log($"EditMode tests finished: {result.TestStatus} ({result.PassCount} passed, {result.FailCount} failed, {result.SkipCount} skipped).");
                var failed = result.TestStatus != TestStatus.Passed;
                UnityEngine.Object.DestroyImmediate(_runner);
                _testRunner = null;
                if (Application.isBatchMode)
                    EditorApplication.Exit(failed ? 1 : 0);
            }
            public void TestStarted(ITestAdaptor test) { }
            public void TestFinished(ITestResultAdaptor result)
            {
                if (result.TestStatus == TestStatus.Failed)
                    Debug.LogError($"{result.FullName}: {result.Message}");
            }
        }

        private sealed class PlayerSettingsSnapshot
        {
            private readonly NamedBuildTarget _namedTarget;
            private readonly string _companyName;
            private readonly string _productName;
            private readonly string _bundleVersion;
            private readonly string _androidIdentifier;
            private readonly string _iosIdentifier;
            private readonly int _androidVersionCode;
            private readonly bool _usePlayerLog;
            private readonly bool _development;
            private readonly bool _buildAppBundle;
            private readonly ScriptingImplementation _scriptingBackend;

            private PlayerSettingsSnapshot(BuildTarget target)
            {
                _namedTarget = GetNamedBuildTarget(target);
                _companyName = PlayerSettings.companyName;
                _productName = PlayerSettings.productName;
                _bundleVersion = PlayerSettings.bundleVersion;
                _androidIdentifier = PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android);
                _iosIdentifier = PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.iOS);
                _androidVersionCode = PlayerSettings.Android.bundleVersionCode;
                _usePlayerLog = PlayerSettings.usePlayerLog;
                _development = EditorUserBuildSettings.development;
                _buildAppBundle = EditorUserBuildSettings.buildAppBundle;
                _scriptingBackend = PlayerSettings.GetScriptingBackend(_namedTarget);
            }

            public static PlayerSettingsSnapshot Capture(BuildTarget target) => new(target);

            public void Restore()
            {
                PlayerSettings.companyName = _companyName;
                PlayerSettings.productName = _productName;
                PlayerSettings.bundleVersion = _bundleVersion;
                PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, _androidIdentifier);
                PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, _iosIdentifier);
                PlayerSettings.Android.bundleVersionCode = _androidVersionCode;
                PlayerSettings.usePlayerLog = _usePlayerLog;
                EditorUserBuildSettings.development = _development;
                EditorUserBuildSettings.buildAppBundle = _buildAppBundle;
                PlayerSettings.SetScriptingBackend(_namedTarget, _scriptingBackend);
            }
        }

        [Serializable]
        private sealed class SerializableBuildReport
        {
            public string Product = string.Empty;
            public string Version = string.Empty;
            public int BuildNumber;
            public string Target = string.Empty;
            public bool Development;
            public string ScriptingBackend = string.Empty;
            public bool HotUpdateEnabled;
            public string HotUpdateHook = string.Empty;
            public string[] HotUpdateAssemblies = Array.Empty<string>();
            public string HotUpdateManifest = string.Empty;
            public string Result = string.Empty;
            public double TotalSeconds;
            public long OutputBytes;
            public string OutputPath = string.Empty;
            public string UnityVersion = string.Empty;
            public string CommitSha = string.Empty;
        }
    }
}
