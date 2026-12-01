#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Frame.Resources.Editor;
using UnityEditor;
using UnityEngine;
using YooAsset;
using YooAsset.Editor;

namespace Frame.Resources.YooAsset.Editor
{
    public sealed class YooAssetBackendEditorHook : IResourceBackendEditorHook
    {
        private const string DefaultGroupName = "Default";
        private const string ProjectAssetPath = "Assets/_Project";

        public ResourceBackend Backend => ResourceBackend.YooAsset;

        public void Prepare()
        {
            var config = ResourceProviderConfigUtility.EnsureConfig();
            var packageName = GetPackageName(config);
            var setting = BundleCollectorSettingData.Setting;
            var package = setting.Packages.FirstOrDefault(item => item.PackageName == packageName);
            if (setting.Packages.Count == 0 || setting.Packages[0] == package)
                setting.UniqueBundleName = true;
            if (package == null)
                package = BundleCollectorSettingData.CreatePackage(packageName);
            package.EnableAddressable = true;

            var group = package.Groups.FirstOrDefault(item => item.GroupName == DefaultGroupName);
            if (group == null)
                group = BundleCollectorSettingData.CreateGroup(package, DefaultGroupName);
            if (AssetDatabase.IsValidFolder(ProjectAssetPath))
            {
                var collector = group.Collectors.FirstOrDefault(item => item.CollectPath == ProjectAssetPath);
                if (collector == null)
                {
                    BundleCollectorSettingData.CreateCollector(group, new BundleCollector
                    {
                        CollectPath = ProjectAssetPath,
                        CollectorGUID = AssetDatabase.AssetPathToGUID(ProjectAssetPath),
                        AddressRuleName = nameof(AddressByFileName),
                        PackRuleName = nameof(PackDirectoryByAssetType),
                        FilterRuleName = nameof(CollectAll)
                    });
                }
                else if (collector.PackRuleName == nameof(PackDirectory))
                {
                    collector.PackRuleName = nameof(PackDirectoryByAssetType);
                }
            }
            BundleCollectorSettingData.SaveFile();
        }

        public void Validate(List<string> errors, List<string> warnings)
        {
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config == null)
            {
                errors.Add("ResourceProviderConfig is missing.");
                return;
            }

            string packageName;
            try
            {
                packageName = GetPackageName(config);
                Prepare();
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
                return;
            }

            try
            {
                var setting = BundleCollectorSettingData.Setting;
                var package = setting.GetPackage(packageName);
                if (!package.EnableAddressable)
                    errors.Add($"YooAsset package '{packageName}' must enable addressable locations.");
                if (package.Groups.Count == 0)
                    warnings.Add($"YooAsset package '{packageName}' has no collector groups.");
                package.CheckConfigError();

                var collectResult = setting.BeginCollect(
                    packageName,
                    simulateBuild: false,
                    useAssetDependencyDB: false,
                    enableAssetPathValidation: true);
                if (collectResult.CollectAssets.Count == 0)
                    warnings.Add($"YooAsset package '{packageName}' collects no assets.");
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
            }
        }

        public ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context)
        {
            if (context.Backend != Backend)
                throw new InvalidOperationException("YooAsset cannot build a resource manifest for another backend.");
            Prepare();
            var config = ResourceProviderConfigUtility.LoadConfig()!;
            if (config.Backend != Backend)
                throw new InvalidOperationException("The configured resource backend does not match the YooAsset build hook.");
            var packageName = GetPackageName(config);
            var shaderBundleName = DefaultBundlePackRule.CreateShadersPackRuleResult()
                .GetBundleName(packageName, BundleCollectorSettingData.Setting.UniqueBundleName);
            var outputRoot = Path.Combine(
                Application.temporaryCachePath,
                "CommonFrameYooAssetBuild",
                Guid.NewGuid().ToString("N"));
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            var stagingDirectory = Path.GetFullPath(Path.Combine(remoteRoot, ".staging", $"{context.NativeVersion}-{Guid.NewGuid():N}"));
            try
            {
                var parameters = new ScriptableBuildParameters
                {
                    BuildOutputRoot = outputRoot,
                    BundledFileRoot = BundleBuilderHelper.GetStreamingAssetsRoot(),
                    BuildPipeline = EBuildPipeline.ScriptableBuildPipeline.ToString(),
                    BuildBundleType = (int)EBundleType.AssetBundle,
                    BuildTarget = context.Target,
                    PackageName = packageName,
                    PackageVersion = context.NativeVersion,
                    EnableSharePackRule = true,
                    EnableAssetPathValidation = true,
                    VerifyBuildingResult = true,
                    BundledCopyOption = EBundledCopyOption.ClearAndCopyAll,
                    CompressOption = ECompressOption.LZ4,
                    BuiltinShadersBundleName = shaderBundleName,
                    FileNameStyle = EFileNameStyle.HashName
                };

                var result = new ScriptableBuildPipeline().Run(parameters, enableLog: true);
                if (!result.Success)
                    throw new InvalidOperationException(
                        $"YooAsset content build failed in '{result.FailedTask}': {result.ErrorInfo}");
                var versionFiles = Directory.GetFiles(
                    outputRoot, YooAssetConfiguration.GetPackageVersionFileName(packageName), SearchOption.AllDirectories);
                if (versionFiles.Length != 1)
                    throw new InvalidDataException("YooAsset build did not produce exactly one package version file.");
                var sourceDirectory = Path.GetDirectoryName(versionFiles[0])!;
                Directory.CreateDirectory(stagingDirectory);
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var source in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
                {
                    var fileName = Path.GetFileName(source);
                    if (!names.Add(fileName))
                        throw new InvalidDataException($"YooAsset build output contains duplicate file name '{fileName}'.");
                    File.Copy(source, Path.Combine(stagingDirectory, fileName), overwrite: true);
                }
                return ResourceUpdateManifestGenerator.Publish(
                    context,
                    stagingDirectory,
                    YooAssetConfiguration.GetManifestBinaryFileName(packageName, context.NativeVersion));
            }
            finally
            {
                if (Directory.Exists(outputRoot))
                    Directory.Delete(outputRoot, recursive: true);
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
        }

        [DisplayName("Common Frame: directory with separate scene bundles")]
        public sealed class PackDirectoryByAssetType : IBundlePackRule
        {
            public BundlePackRuleResult GetPackRuleResult(BundlePackRuleData data)
            {
                var directory = Path.GetDirectoryName(data.AssetPath);
                if (string.IsNullOrEmpty(directory))
                    throw new InvalidOperationException($"Asset path '{data.AssetPath}' has no parent directory.");
                var suffix = data.AssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                    ? "_scenes"
                    : "_assets";
                return new BundlePackRuleResult(
                    directory + suffix,
                    DefaultBundlePackRule.AssetBundleFileExtension);
            }
        }

        private static string GetPackageName(ResourceProviderConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.PackageName))
                throw new InvalidOperationException("A YooAsset resource package name is required.");
            return config.PackageName;
        }
    }
}
