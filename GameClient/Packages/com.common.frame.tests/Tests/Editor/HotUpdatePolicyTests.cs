#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Frame.Core;
using Frame.Editor;
using Frame.Editor.HotUpdate;
using Frame.Performance;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Frame.Tests
{
    public sealed class HotUpdatePolicyTests
    {
        private HotUpdateProfile? _profile;
        private ModuleCatalog? _catalog;
        private string? _temporaryDirectory;

        [SetUp]
        public void SetUp()
        {
            _profile = ScriptableObject.CreateInstance<HotUpdateProfile>();
            _catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
        }

        [TearDown]
        public void TearDown()
        {
            if (_profile != null)
                Object.DestroyImmediate(_profile);
            if (_catalog != null)
                Object.DestroyImmediate(_catalog);
            if (_temporaryDirectory != null && Directory.Exists(_temporaryDirectory))
                Directory.Delete(_temporaryDirectory, recursive: true);
            _temporaryDirectory = null;
        }

        [Test]
        public void DisabledProfileNeedsNoSdkOrBuildSettings()
        {
            var errors = HotUpdatePolicyValidator.Validate(
                _profile,
                BuildTarget.Android,
                ScriptingImplementation.Mono2x,
                _catalog);

            Assert.IsEmpty(errors);
            Assert.IsNull(HotUpdateBuildHooks.Resolve(_profile!));
            Assert.IsNull(HotUpdateBuildHooks.Generate(_profile!, Context(ScriptingImplementation.Mono2x)));
            Assert.DoesNotThrow(HotUpdateBuildHooks.DisableAll);
        }

        [Test]
        public void EnabledProfileRequiresIl2CppSupportedTargetAndAssemblies()
        {
            Enable(BuildTarget.StandaloneWindows64);

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.Android, ScriptingImplementation.Mono2x, _catalog);

            Assert.That(errors, Has.Some.Contains("requires the IL2CPP"));
            Assert.That(errors, Has.Some.Contains("not enabled for build target"));
            Assert.That(errors, Has.Some.Contains("at least one explicitly enabled assembly"));
        }

        [Test]
        public void CoreAndEditorAssembliesRemainProtected()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Frame.Core"));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("protected and must remain AOT"));
        }

        [Test]
        public void OtherFrameworkAssembliesRequireExplicitOverride()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Frame.Gameplay"));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);
            Assert.That(errors, Has.Some.Contains("requires an explicit FrameworkAssemblyOverrides entry"));

            _profile.FrameworkAssemblyOverrides.Add("Frame.Gameplay");
            errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);
            Assert.That(errors, Has.None.Contains("requires an explicit FrameworkAssemblyOverrides entry"));
        }

        [Test]
        public void AotReferencesToHotAssembliesAreRejected()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Frame.Gameplay"));
            _profile.FrameworkAssemblyOverrides.Add("Frame.Gameplay");
            Assert.AreEqual("Frame.Gameplay", typeof(Frame.Gameplay.GameplayModule).Assembly.GetName().Name);

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("AOT assembly"), string.Join(Environment.NewLine, errors));
        }

        [Test]
        public void GuidReferencesToHotAssembliesAreRejected()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Frame.Gameplay"));
            _profile.FrameworkAssemblyOverrides.Add("Frame.Gameplay");
            var hotDefinitionPath = "Packages/com.common.frame.gameplay/Runtime/Frame.Gameplay.asmdef";
            var hotDefinitionGuid = AssetDatabase.AssetPathToGUID(hotDefinitionPath);
            var folder = "Assets/__HotUpdatePolicyTests__/" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(folder);
            try
            {
                var definitionPath = Path.Combine(folder, "Game.Aot.GuidReference.asmdef");
                File.WriteAllText(definitionPath, $"{{\"name\":\"Game.Aot.GuidReference\",\"references\":[\"GUID:{hotDefinitionGuid}\"],\"autoReferenced\":false}}");
                File.WriteAllText(definitionPath + ".meta", $"fileFormatVersion: 2\nguid: {Guid.NewGuid():N}\nMonoImporter:\n  externalObjects: {{}}\n  serializedVersion: 2\n  defaultReferences: []\n  executionOrder: 0\n  icon: {{instanceID: 0}}\n  userData:\n  assetBundleName:\n  assetBundleVariant:\n");
                AssetDatabase.Refresh();

                var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

                Assert.That(errors, Has.Some.Contains("AOT assembly 'Game.Aot.GuidReference'"), string.Join(Environment.NewLine, errors));
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
                AssetDatabase.Refresh();
            }
        }

        [Test]
        public void BaseCatalogCannotContainHotModules()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Game.Hot"));
            _catalog!.Modules.Add(Module("Hot", "Game.Hot"));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("must not be stored in the base ModuleCatalog"));
        }

        [Test]
        public void AotModulesCannotDependOnHotModules()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Game.Hot", Module("Hot", "Game.Hot")));
            _catalog!.Modules.Add(Module("Base", "Game.Aot", "Hot"));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("cannot depend on hot update module"));
        }

        [Test]
        public void HotModulesMustNameTheirOwningAssembly()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Game.Hot", Module("Hot", "Other.Hot")));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("must reference its owning assembly"));
        }

        [Test]
        public void DuplicateIdsAcrossBaseAndHotModulesAreRejected()
        {
            Enable();
            _profile!.Assemblies.Add(Assembly("Game.Hot", Module("Duplicate", "Game.Hot")));
            _catalog!.Modules.Add(Module("Duplicate", "Game.Aot"));

            var errors = HotUpdatePolicyValidator.Validate(_profile, BuildTarget.StandaloneWindows64, ScriptingImplementation.IL2CPP, _catalog);

            Assert.That(errors, Has.Some.Contains("Duplicate module Id"));
        }

        [Test]
        public void MissingSdkIsReportedOnlyWhenHotUpdateIsEnabled()
        {
            var sdkPresent = AppDomain.CurrentDomain.GetAssemblies()
                .Any(assembly => assembly.GetType("HybridCLR.Commands.PrebuildCommand", throwOnError: false) != null);
            if (sdkPresent)
                Assert.Ignore("HybridCLR SDK is installed; missing-SDK behavior is not applicable.");

            Assert.DoesNotThrow(() => HotUpdateBuildHooks.Validate(_profile!, Context(ScriptingImplementation.Mono2x)));
            Enable();
            Assert.Throws<InvalidOperationException>(() => HotUpdateBuildHooks.Validate(_profile!, Context(ScriptingImplementation.IL2CPP)));
        }

        [Test]
        public void ManifestContainsAssemblyHashesAndHotModuleDescriptors()
        {
            _temporaryDirectory = Path.Combine(Path.GetTempPath(), "CommonFrameHotUpdateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temporaryDirectory);
            var assemblyPath = Path.Combine(_temporaryDirectory, "Game.Hot.dll");
            var assemblyBytes = new byte[] { 1, 2, 3, 4, 5 };
            File.WriteAllBytes(assemblyPath, assemblyBytes);
            Enable();
            _profile!.Assemblies.Add(Assembly("Game.Hot", Module("Hot", "Game.Hot")));
            using var artifacts = new HotUpdateBuildArtifacts(
                new[] { assemblyPath },
                Array.Empty<string>(),
                manifestPath: null,
                codePackagePath: _temporaryDirectory);

            var result = HotUpdateManifestGenerator.Write(Context(ScriptingImplementation.IL2CPP), artifacts);

            Assert.IsNotNull(result.ManifestPath);
            Assert.IsTrue(File.Exists(result.ManifestPath));
            var manifest = JsonUtility.FromJson<HotUpdateManifest>(File.ReadAllText(result.ManifestPath!));
            Assert.AreEqual(1, manifest.SchemaVersion);
            Assert.AreEqual("1.2.3", manifest.Version);
            Assert.AreEqual(42, manifest.BuildNumber);
            Assert.AreEqual(RuntimePlatform.WindowsPlayer.ToString(), manifest.Target);
            Assert.AreEqual(1, manifest.Assemblies.Length);
            Assert.AreEqual("Game.Hot", manifest.Assemblies[0].AssemblyName);
            Assert.AreEqual("Game.Hot.dll", manifest.Assemblies[0].FileName);
            Assert.AreEqual(ExpectedHash(assemblyBytes), manifest.Assemblies[0].Sha256);
            Assert.AreEqual("Hot", manifest.Assemblies[0].Modules.Single().Id);
        }

        [Test]
        public void BuildTargetsResolveToRuntimePlatforms()
        {
            Assert.AreEqual(RuntimePlatform.WindowsPlayer.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.StandaloneWindows64));
            Assert.AreEqual(RuntimePlatform.OSXPlayer.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.StandaloneOSX));
            Assert.AreEqual(RuntimePlatform.LinuxPlayer.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.StandaloneLinux64));
            Assert.AreEqual(RuntimePlatform.Android.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.Android));
            Assert.AreEqual(RuntimePlatform.IPhonePlayer.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.iOS));
            Assert.AreEqual(RuntimePlatform.WebGLPlayer.ToString(), HotUpdateManifestGenerator.ResolveTarget(BuildTarget.WebGL));
        }

        [Test]
        public void ManifestDependenciesResolveNamesAndGuids()
        {
            var definitionPath = "Packages/com.common.frame.gameplay/Runtime/Frame.Gameplay.asmdef";
            var definitionGuid = AssetDatabase.AssetPathToGUID(definitionPath);

            var dependencies = HotUpdateManifestGenerator.ResolveDependencies(
                "Game.Hot",
                new[] { "GUID:" + definitionGuid, "Frame.Gameplay", "Unrelated.Assembly", "Game.Hot" },
                new[] { "Game.Hot", "Frame.Gameplay" });

            CollectionAssert.AreEqual(new[] { "Frame.Gameplay" }, dependencies);
        }

        [Test]
        public void ExportHotUpdatePackageRemovesStaleFiles()
        {
            _temporaryDirectory = Path.Combine(Path.GetTempPath(), "CommonFrameHotUpdateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_temporaryDirectory);
            var codePackageName = "HotUpdate.Code.Test." + Guid.NewGuid().ToString("N");
            _profile!.CodePackageName = codePackageName;
            var assemblyPath = Path.Combine(_temporaryDirectory, "Game.Hot.dll");
            var manifestPath = Path.Combine(_temporaryDirectory, HotUpdateManifestGenerator.ManifestFileName);
            File.WriteAllBytes(assemblyPath, new byte[] { 1, 2, 3 });
            File.WriteAllText(manifestPath, "{}");
            var outputDirectory = Path.Combine(_temporaryDirectory, "output");
            var outputPackage = Path.Combine(outputDirectory, codePackageName);
            Directory.CreateDirectory(outputPackage);
            var stalePath = Path.Combine(outputPackage, "Stale.dll");
            File.WriteAllText(stalePath, "stale");
            using var artifacts = new HotUpdateBuildArtifacts(
                new[] { assemblyPath },
                Array.Empty<string>(),
                manifestPath,
                codePackagePath: null);
            try
            {
                BuildRunner.ExportHotUpdatePackage(artifacts, _profile, outputDirectory);

                Assert.IsFalse(File.Exists(stalePath));
                Assert.IsTrue(File.Exists(Path.Combine(outputPackage, "Game.Hot.dll")));
                Assert.IsTrue(File.Exists(Path.Combine(outputPackage, HotUpdateManifestGenerator.ManifestFileName)));
            }
            finally
            {
                BuildRunner.RemoveBundledHotUpdatePackage(codePackageName);
            }
        }

        [Test]
        public void PerformanceModuleReusesReporterForHotUpdateSnapshots()
        {
            var services = new ServiceContainer();
            var module = new PerformanceModule();

            module.ConfigureServices(services);

            Assert.AreSame(services.Resolve<IPerformanceReporter>(), services.Resolve<IHotUpdatePerformanceReporter>());
        }

        private void Enable(BuildTarget? target = null)
        {
            _profile!.Enabled = true;
            _profile.SupportedTargets = new List<BuildTarget> { target ?? BuildTarget.StandaloneWindows64 };
        }

        private HotUpdateBuildContext Context(ScriptingImplementation backend)
            => new(_profile!, _catalog!, BuildTarget.StandaloneWindows64, development: true, backend, "1.2.3", 42);

        private static HotUpdateAssemblyDefinition Assembly(string name, params ModuleDescriptor[] modules)
            => new() { AssemblyName = name, Enabled = true, Modules = new List<ModuleDescriptor>(modules) };

        private static ModuleDescriptor Module(string id, string assemblyName, params string[] dependencies)
            => new()
            {
                Id = id,
                TypeName = $"Game.Hot.{id}",
                AssemblyName = assemblyName,
                Dependencies = dependencies
            };

        private static string ExpectedHash(byte[] bytes)
        {
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", string.Empty);
        }
    }
}
