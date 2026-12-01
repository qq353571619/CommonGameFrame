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
    /// <summary>
    /// YooAsset 后端的编辑器钩子：自动创建收集包/分组/收集器，并提供构建入口。
    /// </summary>
    /// <remarks>
    /// YooAsset 的资源配置全部存放在一个全局设置资产里（BundleCollectorSettingData），
    /// 手配容易出错且不可复现。这里把「够用的默认配置」自动建好：
    /// 一个收集包、一个 Default 分组、一个指向 <c>Assets/_Project</c> 的收集器，
    /// 让新工程配好后端就能直接构建。
    /// </remarks>
    public sealed class YooAssetBackendEditorHook : IResourceBackendEditorHook
    {
        /// <summary>默认分组名。</summary>
        private const string DefaultGroupName = "Default";
        /// <summary>默认收集目录。约定项目资源都放在这个目录下。</summary>
        private const string ProjectAssetPath = "Assets/_Project";

        /// <summary>后端类型。</summary>
        public ResourceBackend Backend => ResourceBackend.YooAsset;

        /// <summary>
        /// 准备 YooAsset 收集配置。幂等：已存在的包/分组/收集器不会被重建。
        /// </summary>
        /// <exception cref="InvalidOperationException">配置缺少包名时抛出。</exception>
        /// <remarks>
        /// <see cref="BundleCollectorSettingData.Setting"/> 是全局单例，所有修改都必须 SaveFile 落盘，
        /// 否则下次域重载后会退回原状。
        /// </remarks>
        public void Prepare()
        {
            // EnsureConfig 会自动创建配置资产：这里必须拿到非空配置才能继续。
            var config = ResourceProviderConfigUtility.EnsureConfig();
            var packageName = GetPackageName(config);
            // 收集设置是全局单例，直接取。
            var setting = BundleCollectorSettingData.Setting;
            // 按包名查找已有收集包。
            var package = setting.Packages.FirstOrDefault(item => item.PackageName == packageName);
            // 只有一个包（或本包就是第一个）时启用全局唯一 bundle 名：
            // 避免不同分组里同名资源在打包时互相覆盖。
            if (setting.Packages.Count == 0 || setting.Packages[0] == package)
                setting.UniqueBundleName = true;
            // 不存在则创建。
            if (package == null)
                package = BundleCollectorSettingData.CreatePackage(packageName);
            // 必须开启可寻址：框架按地址加载资源，关闭后只能按路径加载。
            package.EnableAddressable = true;

            // 取默认分组，没有就建一个。
            var group = package.Groups.FirstOrDefault(item => item.GroupName == DefaultGroupName);
            if (group == null)
                group = BundleCollectorSettingData.CreateGroup(package, DefaultGroupName);
            // 只有默认收集目录存在时才建收集器，否则 YooAsset 会报路径错误。
            if (AssetDatabase.IsValidFolder(ProjectAssetPath))
            {
                var collector = group.Collectors.FirstOrDefault(item => item.CollectPath == ProjectAssetPath);
                if (collector == null)
                {
                    // 地址规则用「文件名」：业务代码按短名加载，不必关心完整路径。
                    BundleCollectorSettingData.CreateCollector(group, new BundleCollector
                    {
                        CollectPath = ProjectAssetPath,
                        CollectorGUID = AssetDatabase.AssetPathToGUID(ProjectAssetPath),
                        AddressRuleName = nameof(AddressByFileName),
                        PackRuleName = nameof(PackDirectoryByAssetType),
                        FilterRuleName = nameof(CollectAll)
                    });
                }
                // 旧版本用的是整目录打一个包，这里升级为「按资源类型分目录」，
                // 使场景与普通资源分开打包，减少一次加载的粒度。
                else if (collector.PackRuleName == nameof(PackDirectory))
                {
                    collector.PackRuleName = nameof(PackDirectoryByAssetType);
                }
            }
            // 设置修改必须落盘，否则不会生效。
            BundleCollectorSettingData.SaveFile();
        }

        /// <summary>
        /// 检查 YooAsset 工程配置。
        /// </summary>
        /// <param name="errors">阻断性问题。</param>
        /// <param name="warnings">提示性问题。</param>
        /// <remarks>
        /// 除了检查配置，这里还实际跑一次「收集」（不构建）：
        /// 收集阶段才会暴露收集路径失效、规则冲突这类问题，只检查配置发现不了。
        /// </remarks>
        public void Validate(List<string> errors, List<string> warnings)
        {
            // 没有配置连包名都无从得知，直接报错返回。
            var config = ResourceProviderConfigUtility.LoadConfig();
            if (config == null)
            {
                errors.Add("ResourceProviderConfig is missing.");
                return;
            }

            // 包名非法或准备失败都属于阻断性问题。
            string packageName;
            try
            {
                // 先准备，保证后续检查针对的是最新的配置。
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
                // 收集设置是全局单例。
                var setting = BundleCollectorSettingData.Setting;
                var package = setting.GetPackage(packageName);
                // 关闭可寻址就无法按地址加载，必须报错。
                if (!package.EnableAddressable)
                    errors.Add($"YooAsset package '{packageName}' must enable addressable locations.");
                // 没有分组时收集不到任何资源，属于「能构建但为空」。
                if (package.Groups.Count == 0)
                    warnings.Add($"YooAsset package '{packageName}' has no collector groups.");
                // 框架自带的配置检查：会抛异常把问题带出来。
                package.CheckConfigError();

                // 真正跑一次收集（不构建），验证收集路径与规则。
                var collectResult = setting.BeginCollect(
                    packageName,
                    simulateBuild: false,
                    useAssetDependencyDB: false,
                    enableAssetPathValidation: true);
                // 收集结果为空说明收集器没匹配到任何资源，构建会产出一个空包。
                if (collectResult.CollectAssets.Count == 0)
                    warnings.Add($"YooAsset package '{packageName}' collects no assets.");
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
            }
        }

        /// <summary>
        /// 构建 YooAsset 内容并生成版本清单。
        /// </summary>
        /// <param name="context">构建上下文。</param>
        /// <returns>构建结果。</returns>
        /// <exception cref="InvalidOperationException">后端或配置不匹配、构建失败时抛出。</exception>
        /// <exception cref="InvalidDataException">产物出现重复文件名时抛出。</exception>
        /// <remarks>
        /// 构建产物先落到系统临时目录（不在工程内），再平铺拷贝到 staging，
        /// 由 <see cref="ResourceUpdateManifestGenerator.Publish"/> 发布。
        /// 平铺是客户端约定：版本目录下不允许有子目录，文件名必须全局唯一。
        /// </remarks>
        public ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context)
        {
            // 防止跨后端误用。
            if (context.Backend != Backend)
                throw new InvalidOperationException("YooAsset cannot build a resource manifest for another backend.");
            // 先准备配置，保证收集设置是最新的。
            Prepare();
            var config = ResourceProviderConfigUtility.LoadConfig()!;
            // 配置里的后端与本次构建不一致，说明用户改了选择但没重新构建。
            if (config.Backend != Backend)
                throw new InvalidOperationException("The configured resource backend does not match the YooAsset build hook.");
            var packageName = GetPackageName(config);
            // 内置 shader 包名必须与构建参数一致，否则会出现 shader 重复打包或缺失。
            var shaderBundleName = DefaultBundlePackRule.CreateShadersPackRuleResult()
                .GetBundleName(packageName, BundleCollectorSettingData.Setting.UniqueBundleName);
            // 构建输出放到系统临时目录：不污染工程，也避免被版本控制收录。
            // 用随机子目录：多进程并行构建不会互相覆盖。
            var outputRoot = Path.Combine(
                Application.temporaryCachePath,
                "CommonFrameYooAssetBuild",
                Guid.NewGuid().ToString("N"));
            // 远端根目录与 staging 目录。
            var remoteRoot = Path.GetFullPath(context.RemoteOutputDirectory);
            var stagingDirectory = Path.GetFullPath(Path.Combine(remoteRoot, ".staging", $"{context.NativeVersion}-{Guid.NewGuid():N}"));
            try
            {
                // 构建参数。这里每一项都影响产物的可用性，因此显式写全而不依赖默认值。
                var parameters = new ScriptableBuildParameters
                {
                    BuildOutputRoot = outputRoot,
                    BundledFileRoot = BundleBuilderHelper.GetStreamingAssetsRoot(),
                    // 用可编程构建管线（SBP）：Unity 官方推荐，支持增量与依赖分析。
                    BuildPipeline = EBuildPipeline.ScriptableBuildPipeline.ToString(),
                    BuildBundleType = (int)EBundleType.AssetBundle,
                    BuildTarget = context.Target,
                    PackageName = packageName,
                    // 版本号用 NativeVersion（含构建号与修订号），与清单里的目录名一致。
                    PackageVersion = context.NativeVersion,
                    // 开启共享打包：多个分组引用的公共资源只打一份，显著减小包体。
                    EnableSharePackRule = true,
                    // 开启路径校验：能在构建期发现非法资源路径，而不是运行期才报错。
                    EnableAssetPathValidation = true,
                    // 构建后校验产物：坏包在构建期暴露，成本远低于线上。
                    VerifyBuildingResult = true,
                    // 清空并全量拷贝，保证输出目录只包含本次构建的内容。
                    BundledCopyOption = EBundledCopyOption.ClearAndCopyAll,
                    // LZ4：加载速度与压缩率的平衡点，适合移动端。
                    CompressOption = ECompressOption.LZ4,
                    BuiltinShadersBundleName = shaderBundleName,
                    // 文件名用哈希：避免同名资源覆盖，也天然满足「扁平唯一」的约定。
                    FileNameStyle = EFileNameStyle.HashName
                };

                // 同步执行构建。
                var result = new ScriptableBuildPipeline().Run(parameters, enableLog: true);
                // 失败信息带任务名，便于定位是哪个构建步骤出的问题。
                if (!result.Success)
                    throw new InvalidOperationException(
                        $"YooAsset content build failed in '{result.FailedTask}': {result.ErrorInfo}");
                // 通过「包版本文件」定位真正的产物目录：YooAsset 会在输出根下按平台/包名分层。
                var versionFiles = Directory.GetFiles(
                    outputRoot, YooAssetConfiguration.GetPackageVersionFileName(packageName), SearchOption.AllDirectories);
                // 必须恰好一个：多个说明输出目录里混入了上一次构建的残留。
                if (versionFiles.Length != 1)
                    throw new InvalidDataException("YooAsset build did not produce exactly one package version file.");
                var sourceDirectory = Path.GetDirectoryName(versionFiles[0])!;
                // staging 目录必须先存在，下面逐文件拷贝。
                Directory.CreateDirectory(stagingDirectory);
                // 记录已拷贝的文件名，用于检测同名冲突。
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var source in Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories))
                {
                    // 平铺拷贝。同名即报错：客户端按文件名落盘，同名会互相覆盖。
                    var fileName = Path.GetFileName(source);
                    if (!names.Add(fileName))
                        throw new InvalidDataException($"YooAsset build output contains duplicate file name '{fileName}'.");
                    File.Copy(source, Path.Combine(stagingDirectory, fileName), overwrite: true);
                }
                // 交给统一的发布流程：写清单、移动目录、更新指针。
                return ResourceUpdateManifestGenerator.Publish(
                    context,
                    stagingDirectory,
                    YooAssetConfiguration.GetManifestBinaryFileName(packageName, context.NativeVersion));
            }
            finally
            {
                // 清理系统临时目录里的构建产物（无论成败）。
                if (Directory.Exists(outputRoot))
                    Directory.Delete(outputRoot, recursive: true);
                // 清理 staging：成功时已被 Move 走，这里兜底处理失败路径。
                if (Directory.Exists(stagingDirectory))
                    Directory.Delete(stagingDirectory, recursive: true);
            }
        }

        /// <summary>
        /// 自定义打包规则：同一目录下的资源打成一个包，但场景与普通资源分开。
        /// </summary>
        /// <remarks>
        /// 场景单独成包的原因：场景通常很大且加载时机独立（切场景），
        /// 与同目录的贴图/预制体混在一个包里会导致「只想切场景却要先下载整个目录」。
        /// 实现上通过给目录名加后缀来区分，后缀同时体现在 bundle 名里，便于排查。
        /// </remarks>
        [DisplayName("Common Frame: directory with separate scene bundles")]
        public sealed class PackDirectoryByAssetType : IBundlePackRule
        {
            /// <summary>生成打包规则结果。</summary>
            /// <param name="data">规则输入，含资源路径。</param>
            /// <returns>包名与扩展名。</returns>
            /// <exception cref="InvalidOperationException">资源路径没有父目录时抛出。</exception>
            public BundlePackRuleResult GetPackRuleResult(BundlePackRuleData data)
            {
                // 取资源所在目录作为包名基础：同目录资源打在一起，减少冗余。
                var directory = Path.GetDirectoryName(data.AssetPath);
                if (string.IsNullOrEmpty(directory))
                    throw new InvalidOperationException($"Asset path '{data.AssetPath}' has no parent directory.");
                // 用后缀区分场景与普通资源，避免两类内容混进同一个包。
                var suffix = data.AssetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase)
                    ? "_scenes"
                    : "_assets";
                // 包名 = 目录 + 后缀；扩展名沿用 YooAsset 的默认值。
                return new BundlePackRuleResult(
                    directory + suffix,
                    DefaultBundlePackRule.AssetBundleFileExtension);
            }
        }

        /// <summary>取得并校验配置中的包名。</summary>
        /// <param name="config">配置资产。</param>
        /// <returns>包名。</returns>
        /// <exception cref="InvalidOperationException">包名为空时抛出。</exception>
        /// <remarks>包名会作为 YooAsset 的包标识与本地目录名，必须非空且已通过命名校验。</remarks>
        private static string GetPackageName(ResourceProviderConfig config)
        {
            // 用异常而不是返回 null：调用方全都需要包名，失败就该立刻中断。
            if (string.IsNullOrWhiteSpace(config.PackageName))
                throw new InvalidOperationException("A YooAsset resource package name is required.");
            return config.PackageName;
        }
    }
}
