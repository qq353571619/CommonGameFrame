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
    /// <summary>
    /// 统一构建入口。把「平台 × 是否开发构建 × 脚本后端」的组合收敛成一组菜单项，
    /// 并保证每次构建前后编辑器状态都能完整还原。
    /// </summary>
    /// <remarks>
    /// 设计上的三条硬规则：
    /// <list type="number">
    /// <item>任何构建都从同一个 <see cref="Build"/> 方法走——菜单只是参数预设，
    /// 杜绝「某个平台少做了某步校验」这类偏差。</item>
    /// <item>所有对 PlayerSettings / EditorUserBuildSettings 的写入都必须可逆，
    /// 由 <see cref="PlayerSettingsSnapshot"/> 与 <see cref="ConfigureSigning"/> 返回的还原委托负责。</item>
    /// <item>失败必须抛出而不是返回 false：CI 需要非零退出码，人也不能对「构建静默失败」无感。</item>
    /// </list>
    /// <para>
    /// 这是纯 Editor 程序集，<see cref="ScriptableObject"/> 与反射调用都只在编辑器进程内发生。
    /// </para>
    /// </remarks>
    public static class BuildRunner
    {
        /// <summary>菜单路径前缀。集中定义避免各菜单项路径写歪导致分组错乱。</summary>
        private const string MenuRoot = "Common Frame/Build/";

        /// <summary>
        /// 当前正在运行测试的 <see cref="TestRunnerApi"/> 实例。
        /// 必须用静态字段持有：TestRunner 的回调是异步的，局部变量会被 GC 回收，
        /// 一旦回收就再也收不到 RunFinished，批处理模式下进程会一直挂着不退出。
        /// </summary>
        private static TestRunnerApi? _testRunner;

        /// <summary>构建 Windows 64 位开发版，强制使用 Mono 后端（便于附加调试器）。</summary>
        [MenuItem(MenuRoot + "Windows Mono Development", priority = 100)]
        public static void BuildWindowsMonoDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true, CommonScriptingBackend.Mono);

        /// <summary>构建 Windows 64 位开发版，后端取自 <see cref="CommonBuildConfig.DesktopDevelopmentBackend"/>。</summary>
        [MenuItem(MenuRoot + "Windows Development (Configured Backend)", priority = 101)]
        public static void BuildWindowsDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true);

        /// <summary>构建 Windows 64 位开发版，强制 IL2CPP 后端（验证热更链路时用）。</summary>
        [MenuItem(MenuRoot + "Windows IL2CPP Development", priority = 102)]
        public static void BuildWindowsIl2CppDevelopment() => Build(BuildTarget.StandaloneWindows64, development: true, CommonScriptingBackend.Il2Cpp);

        /// <summary>构建 Windows 64 位发布版。</summary>
        [MenuItem(MenuRoot + "Windows Release", priority = 103)]
        public static void BuildWindowsRelease() => Build(BuildTarget.StandaloneWindows64, development: false);

        /// <summary>构建 macOS 开发版。</summary>
        [MenuItem(MenuRoot + "macOS Development", priority = 102)]
        public static void BuildMacDevelopment() => Build(BuildTarget.StandaloneOSX, development: true);

        /// <summary>构建 macOS 发布版。</summary>
        [MenuItem(MenuRoot + "macOS Release", priority = 103)]
        public static void BuildMacRelease() => Build(BuildTarget.StandaloneOSX, development: false);

        /// <summary>构建 Linux 开发版。</summary>
        [MenuItem(MenuRoot + "Linux Development", priority = 104)]
        public static void BuildLinuxDevelopment() => Build(BuildTarget.StandaloneLinux64, development: true);

        /// <summary>构建 Linux 发布版。</summary>
        [MenuItem(MenuRoot + "Linux Release", priority = 105)]
        public static void BuildLinuxRelease() => Build(BuildTarget.StandaloneLinux64, development: false);

        /// <summary>构建 Android 开发版。开发版跳过签名配置，使用 Unity 默认调试签名。</summary>
        [MenuItem(MenuRoot + "Android Development", priority = 110)]
        public static void BuildAndroidDevelopment() => Build(BuildTarget.Android, development: true);

        /// <summary>构建 Android 发布版。发布版强制从环境变量读取签名信息，缺失即失败。</summary>
        [MenuItem(MenuRoot + "Android Release", priority = 111)]
        public static void BuildAndroidRelease() => Build(BuildTarget.Android, development: false);

        /// <summary>构建 iOS 开发版。产物是 Xcode 工程，后续导出仍需 Xcode。</summary>
        [MenuItem(MenuRoot + "iOS Development", priority = 120)]
        public static void BuildIosDevelopment() => Build(BuildTarget.iOS, development: true);

        /// <summary>构建 iOS 发布版。若配置了团队 ID 会自动开启自动签名。</summary>
        [MenuItem(MenuRoot + "iOS Release", priority = 121)]
        public static void BuildIosRelease() => Build(BuildTarget.iOS, development: false);

        /// <summary>构建 WebGL 开发版。</summary>
        [MenuItem(MenuRoot + "WebGL Development", priority = 130)]
        public static void BuildWebGlDevelopment() => Build(BuildTarget.WebGL, development: true);

        /// <summary>构建 WebGL 发布版。</summary>
        [MenuItem(MenuRoot + "WebGL Release", priority = 131)]
        public static void BuildWebGlRelease() => Build(BuildTarget.WebGL, development: false);

        /// <summary>
        /// 运行全部 EditMode 测试。测试结束且处于批处理模式时，会按结果设置进程退出码。
        /// </summary>
        /// <remarks>
        /// 只跑 EditMode：这类测试不依赖 Player 循环，可以在 CI 的 <c>-batchmode -runTests</c>
        /// 场景下稳定执行；PlayMode 测试需要真实运行时，代价高且易受批处理环境影响。
        /// </remarks>
        [MenuItem("Common Frame/Run EditMode Tests", priority = 41)]
        public static void RunAllTests()
        {
            // TestRunnerApi 是 ScriptableObject，必须用 CreateInstance 创建，不能 new。
            _testRunner = ScriptableObject.CreateInstance<TestRunnerApi>();
            _testRunner.RegisterCallbacks(new TestCallbacks(_testRunner));
            _testRunner.Execute(new ExecutionSettings(new Filter { testMode = TestMode.EditMode }));
        }

        /// <summary>
        /// 执行一次完整构建：校验 → 切换平台 → 应用设置 → 热更产物 → 资源内容 → 打包 → 写报告 → 生成校验清单。
        /// </summary>
        /// <param name="target">目标平台。</param>
        /// <param name="development">是否为开发构建。影响调试符号、日志开关与输出目录命名。</param>
        /// <param name="desktopBackendOverride">
        /// 仅对桌面平台的开发构建生效的后端覆盖值；传 <c>null</c> 表示使用配置默认值。
        /// 发布构建会忽略该参数，始终走 IL2CPP。
        /// </param>
        /// <returns>构建结果的枚举值，正常情况下必为 <see cref="BuildResult.Succeeded"/>。</returns>
        /// <exception cref="InvalidOperationException">
        /// 缺少平台模块、配置非法、项目校验未通过、或构建本身以非成功状态结束。
        /// </exception>
        /// <remarks>
        /// 这个方法会临时修改大量全局编辑器状态（PlayerSettings、活动平台、开发模式开关、
        /// 签名信息、HybridCLR 设置）。所有修改都在 <c>finally</c> 中还原，
        /// 这是「构建完还得继续开发」的基本要求——否则一次 Android 构建会让工程卡在 Android 平台。
        /// </remarks>
        public static BuildResult Build(BuildTarget target, bool development, CommonScriptingBackend? desktopBackendOverride = null)
        {
            // ---- 阶段一：前置校验。全部只读，任何一项不通过都不应该动编辑器状态 ----
            var config = BuildConfig();
            ValidateConfig(config);
            var hotUpdateProfile = HotUpdateProfileFactory.Load();
            var catalog = ModuleCatalogFactory.EnsureCatalog();

            // 启动场景是唯一入口，必须保证存在且配置最新。这一步可能改动场景资产。
            BootstrapSceneGenerator.EnsureScene();

            // 记录原始平台：构建结束后要切回去，否则下次打开工程得重新导入资源。
            var originalTarget = EditorUserBuildSettings.activeBuildTarget;

            // 快照必须在任何 Set 之前拍下，否则还原回去的就是「已被污染」的值。
            var snapshot = PlayerSettingsSnapshot.Capture(target);

            // 热更产物持有还原委托（HybridCLR 的全局设置被改过），必须在 finally 里释放。
            HotUpdateBuildArtifacts? hotUpdateArtifacts = null;

            // 签名还原默认为空操作：开发构建与桌面平台不需要改签名，但 finally 必须能无条件调用。
            Action restoreSigning = static () => { };
            try
            {
                // ---- 阶段二：切换平台。必须在应用设置之前，因为部分设置项按平台分组存储 ----
                var group = GetBuildTargetGroup(target);
                // 模块未安装时 SwitchActiveBuildTarget 返回 false。这里主动抛异常，
                // 而不是等 BuildPipeline 在最后一步报一个含糊的错误。
                if (!EditorUserBuildSettings.SwitchActiveBuildTarget(group, target))
                    throw new InvalidOperationException($"Required build modules for {target} are not installed.");

                // ---- 阶段三：写入 PlayerSettings 与签名。全部可逆 ----
                var scriptingBackend = GetScriptingBackend(target, development, config, desktopBackendOverride);
                ApplyPlayerSettings(config, target, development, scriptingBackend);
                // 返回闭包，把改过的签名字段恢复到原值。
                restoreSigning = ConfigureSigning(target, development);

                // development 开关同时影响 Unity 的构建变体与日志开关，必须在 BuildPlayer 之前设置。
                EditorUserBuildSettings.development = development;

                // 关闭热更时主动禁用所有钩子：否则第三方插件（HybridCLR）的全局开关
                // 会残留为「开启」，导致包体里混入预期之外的补充元数据。
                if (!hotUpdateProfile.Enabled)
                    HotUpdateBuildHooks.DisableAll();

                // 构造构建上下文，供策略校验与产物生成共用同一份参数，避免两处取值不一致。
                var hotUpdateContext = new HotUpdateBuildContext(
                    hotUpdateProfile,
                    catalog,
                    target,
                    development,
                    scriptingBackend,
                    config.Version,
                    config.BuildNumber);

                // 先做轻量的钩子可用性校验（类型/方法是否存在），再做重量级的工程级校验。
                HotUpdateBuildHooks.Validate(hotUpdateProfile, hotUpdateContext);
                if (!ProjectValidator.Validate())
                    throw new InvalidOperationException("Project validation failed. Build aborted.");

                // ---- 阶段四：生成热更产物。这一步会真正执行裁剪与 AOT 生成，耗时最长 ----
                hotUpdateArtifacts = HotUpdateBuildHooks.Generate(hotUpdateProfile, hotUpdateContext);

                // ---- 阶段五：资源内容构建。与热更相互独立，但共用版本号以保证两者可对齐 ----
                if (config.BuildResourceContent)
                {
                    // 资源后端由用户选择的钩子决定（如 AssetBundle / YooAsset 等适配器）。
                    var hook = ResourceBackendEditorUtility.GetSelectedHook();
                    var resourceConfig = ResourceProviderConfigUtility.LoadConfig();
                    // 首次构建时配置资产还不存在：即时创建并同步后端，避免后续读取到 null。
                    if (resourceConfig == null)
                    {
                        resourceConfig = ResourceProviderConfigUtility.EnsureConfig();
                        resourceConfig.Backend = hook.Backend;
                        EditorUtility.SetDirty(resourceConfig);
                        AssetDatabase.SaveAssets();
                    }
                    var backend = hook.Backend;
                    // 包名为空时回退到默认值，保证输出目录始终有确定的名字。
                    var packageName = string.IsNullOrWhiteSpace(resourceConfig.PackageName)
                        ? ResourceProviderConfig.DefaultPackageName
                        : resourceConfig.PackageName;
                    // 输出路径按「平台 / 后端」分层：同一台机器上并行准备多平台资源时不会互相覆盖。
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
                    // Prepare 与 Build 分开：Prepare 做清理与初始化，Build 只负责产出。
                    // 这样中途失败时能明确知道是「准备阶段」还是「产出阶段」出的问题。
                    hook.Prepare();
                    var resourceArtifacts = hook.Build(resourceContext);
                    Debug.Log($"Resource content manifest: {resourceArtifacts.ManifestPath}");
                }

                // 关闭热更时必须清掉 StreamingAssets 里的旧包，
                // 否则包体里会残留上一轮构建的热更代码，运行期被误加载。
                if (!hotUpdateProfile.Enabled)
                    RemoveBundledHotUpdatePackage(hotUpdateProfile.CodePackageName);

                // ---- 阶段六：组装输出目录。目录名带版本、构建号与变体，天然支持多份产物并存 ----
                var variant = GetVariant(development, scriptingBackend, hotUpdateProfile.Enabled);
                var outputDirectory = Path.Combine(config.OutputRoot, GetOutputFolder(target), $"{config.Version}-b{config.BuildNumber}-{variant}");
                Directory.CreateDirectory(outputDirectory);

                // 热更包同时导出到「构建输出目录」和「StreamingAssets」：
                // 前者用于上传 CDN，后者让首包自带一份可用代码，避免首启动就必须联网。
                if (hotUpdateArtifacts != null)
                    ExportHotUpdatePackage(hotUpdateArtifacts, hotUpdateProfile, outputDirectory);
                var executableName = GetExecutableName(target, config);
                var outputPath = Path.Combine(outputDirectory, executableName);

                // 开发构建打开调试与性能分析器；发布构建保持最精简。
                var buildOptions = development ? BuildOptions.Development | BuildOptions.AllowDebugging : BuildOptions.None;
                // AAB/APK 是全局开关而非 BuildPlayerOptions 字段，必须在打包前设置。
                if (target == BuildTarget.Android)
                    EditorUserBuildSettings.buildAppBundle = config.AndroidAppBundle;
                // 场景列表只放启动场景：多入口会破坏「单一引导对象」的前置假设。
                var options = new BuildPlayerOptions
                {
                    scenes = new[] { BootstrapSceneGenerator.ScenePath },
                    target = target,
                    targetGroup = group,
                    locationPathName = outputPath,
                    options = buildOptions
                };

                // ---- 阶段七：打包 ----
                var summary = BuildPipeline.BuildPlayer(options).summary;

                // 报告无论成败都要写：失败时的报告才是排查现场最有价值的东西。
                WriteBuildReport(config, target, development, scriptingBackend, outputPath, summary, hotUpdateProfile, hotUpdateArtifacts);
                if (summary.result != BuildResult.Succeeded)
                    throw new InvalidOperationException($"Player build ended with {summary.result}. See {outputDirectory}.");

                // 只有成功产物才生成校验清单，避免为半成品留下误导性的哈希文件。
                BuildArtifactChecksum.Write(outputPath);
                Debug.Log($"Build succeeded: {Path.GetFullPath(outputPath)}");
                return summary.result;
            }
            finally
            {
                // ---- 阶段八：还原。三段彼此隔离，任何一段失败都不能影响后面的还原 ----
                // 热更还原要放在最前面：它恢复的是 HybridCLR 的全局设置，
                // 若拖到后面而中途抛异常，会让工程的 HybridCLR 配置长期处于构建态。
                try
                {
                    hotUpdateArtifacts?.Dispose();
                }
                catch (Exception exception)
                {
                    // 还原失败只记录，不能盖掉真正的构建异常。
                    Debug.LogException(exception);
                }

                try
                {
                    // 顺序有意义：先还原签名与 PlayerSettings，再切回原平台。
                    // 反过来的话，切平台会触发资源重导入，冲掉刚写的设置。
                    restoreSigning();
                    snapshot.Restore();
                    if (originalTarget != target && EditorUserBuildSettings.activeBuildTarget != originalTarget)
                    {
                        var originalGroup = BuildPipeline.GetBuildTargetGroup(originalTarget);
                        // 切回失败只警告：构建本身已经结束，这里的目标是尽力而为地恢复工作环境。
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

        /// <summary>
        /// 把热更产物导出成可分发/可内置的热更包。
        /// </summary>
        /// <param name="artifacts">热更构建产物，必须已包含有效清单路径。</param>
        /// <param name="profile">热更配置，用于取代码包名（决定目录名）。</param>
        /// <param name="outputDirectory">构建输出目录，包会被复制到其下的「包名」子目录。</param>
        /// <exception cref="ArgumentNullException">产物或配置为 null。</exception>
        /// <exception cref="FileNotFoundException">清单文件缺失——说明产物生成阶段未正确完成。</exception>
        /// <remarks>
        /// 一次导出两个位置：构建输出目录（供上传 CDN）与 StreamingAssets（随包内置）。
        /// 两处内容必须完全一致，因此复用同一个 <see cref="CopyPackage"/>，
        /// 而不是各自实现一份拷贝逻辑——后者迟早会因为漏掉某个文件而产生分歧。
        /// </remarks>
        public static void ExportHotUpdatePackage(
            HotUpdateBuildArtifacts artifacts,
            HotUpdateProfile profile,
            string outputDirectory)
        {
            if (artifacts == null)
                throw new ArgumentNullException(nameof(artifacts));
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));
            // 清单是包的「身份证」：没有它，运行期无法校验任何文件的完整性。
            // 这里提前失败，比让包流到 CDN 之后才在客户端报错要好得多。
            if (string.IsNullOrWhiteSpace(artifacts.ManifestPath) || !File.Exists(artifacts.ManifestPath))
                throw new FileNotFoundException("Hot update manifest artifact is missing.", artifacts.ManifestPath);

            // 包名会被拼进路径，必须走统一校验，防止配置里误填出路径穿越。
            var codePackageName = HotUpdatePackagePaths.ValidateCodePackageName(profile.CodePackageName);
            var outputPackage = Path.Combine(Path.GetFullPath(outputDirectory), codePackageName);
            var streamingPackage = Path.Combine(Application.dataPath, "StreamingAssets", codePackageName);
            CopyPackage(artifacts, outputPackage);
            CopyPackage(artifacts, streamingPackage);

            // StreamingAssets 下新增了文件，必须刷新资产数据库，否则它们不会进入下一次构建。
            AssetDatabase.Refresh();
        }

        /// <summary>
        /// 删除内置在 StreamingAssets 下的热更包（关闭热更时使用）。
        /// </summary>
        /// <param name="codePackageName">代码包名，决定要删除的目录。</param>
        /// <remarks>
        /// 只删目录不删父级 <c>StreamingAssets</c>：该目录可能还有别的资源。
        /// 删除后同样需要 <see cref="AssetDatabase.Refresh"/>，否则 Unity 仍认为文件存在。
        /// </remarks>
        public static void RemoveBundledHotUpdatePackage(string codePackageName)
        {
            var name = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            var packageDirectory = Path.Combine(Application.dataPath, "StreamingAssets", name);
            if (Directory.Exists(packageDirectory))
                Directory.Delete(packageDirectory, recursive: true);
            AssetDatabase.Refresh();
        }

        /// <summary>把热更产物（程序集 + 补充元数据 + 清单）平铺复制到目标目录。</summary>
        /// <param name="artifacts">产物集合。</param>
        /// <param name="packageDirectory">目标目录，已存在则先整体删除以保证不含陈旧文件。</param>
        /// <remarks>
        /// 先删后建而不是覆盖拷贝：上一轮构建可能产出了这一轮已不存在的程序集，
        /// 残留下来会被运行期当作合法文件加载，症状极难排查。
        /// </remarks>
        private static void CopyPackage(HotUpdateBuildArtifacts artifacts, string packageDirectory)
        {
            if (Directory.Exists(packageDirectory))
                Directory.Delete(packageDirectory, recursive: true);
            Directory.CreateDirectory(packageDirectory);
            // 用 Concat 一起遍历：程序集与元数据都只是「要拷贝的文件」，无需区分对待。
            foreach (var path in artifacts.HotUpdateAssemblyPaths.Concat(artifacts.MetadataPaths))
                File.Copy(path, Path.Combine(packageDirectory, Path.GetFileName(path)), overwrite: true);
            // 清单使用固定文件名，运行期按名查找，因此不能沿用临时产物的随机名。
            File.Copy(artifacts.ManifestPath!, Path.Combine(packageDirectory, HotUpdateManifestGenerator.ManifestFileName), overwrite: true);
        }

        /// <summary>
        /// 校验构建配置的完整性。所有检查都在切换平台与改设置之前完成。
        /// </summary>
        /// <param name="config">待校验的配置资产。</param>
        /// <exception cref="InvalidOperationException">任一项不满足要求，异常消息直接指出是哪个字段。</exception>
        /// <remarks>
        /// 这里刻意对 <see cref="CommonBuildConfig.OutputRoot"/> 额外做「禁止绝对路径 + 禁止 ..」
        /// 的双重限制：输出目录会被 <c>Directory.CreateDirectory</c> 直接使用，
        /// 一旦配成绝对路径或带上级引用，构建就会往工程外写文件，在 CI 上可能直接写坏系统目录。
        /// </remarks>
        private static void ValidateConfig(CommonBuildConfig config)
        {
            if (string.IsNullOrWhiteSpace(config.CompanyName))
                throw new InvalidOperationException("CompanyName is required.");
            if (string.IsNullOrWhiteSpace(config.ProductName))
                throw new InvalidOperationException("ProductName is required.");
            // 版本必须是「可解析的三段数字」，因为资源更新系统要按它做版本比较与排序。
            if (!ResourceVersion.TryParse(config.Version, out _))
                throw new InvalidOperationException("Version must be a numeric semantic version such as 1.2.0.");
            if (config.BuildNumber <= 0)
                throw new InvalidOperationException("BuildNumber must be greater than zero.");
            if (config.ResourceContentRevision <= 0)
                throw new InvalidOperationException("ResourceContentRevision must be greater than zero.");
            if (string.IsNullOrWhiteSpace(config.ApplicationIdentifier))
                throw new InvalidOperationException("ApplicationIdentifier is required.");
            // 输出根目录三连校验：非空、非绝对、无上级引用。
            if (string.IsNullOrWhiteSpace(config.OutputRoot) || Path.IsPathRooted(config.OutputRoot) ||
                config.OutputRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment == ".."))
                throw new InvalidOperationException("OutputRoot must be a relative path inside the Unity project.");
            // 产品名会参与文件名拼接（可执行文件名、报告文件名），必须剔除非法字符。
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                if (config.ProductName.IndexOf(invalid) >= 0)
                    throw new InvalidOperationException("ProductName contains invalid file name characters.");
            }
        }

        /// <summary>把配置写入 PlayerSettings。调用方需保证这些值稍后会被还原。</summary>
        /// <param name="config">配置来源。</param>
        /// <param name="target">目标平台，用于决定脚本后端写到哪个命名目标上。</param>
        /// <param name="development">是否为开发构建，决定是否打开 Player 日志。</param>
        /// <param name="scriptingBackend">已解析出的脚本后端实现。</param>
        /// <remarks>
        /// 应用标识同时写给 Android 与 iOS：两个平台分开存储，但项目要求共用同一个标识，
        /// 因此这里一次性都写，避免只构建过一个平台时另一个平台仍是默认值。
        /// </remarks>
        private static void ApplyPlayerSettings(CommonBuildConfig config, BuildTarget target, bool development, ScriptingImplementation scriptingBackend)
        {
            PlayerSettings.companyName = config.CompanyName;
            PlayerSettings.productName = config.ProductName;
            PlayerSettings.bundleVersion = config.Version;
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Android, config.ApplicationIdentifier);
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.iOS, config.ApplicationIdentifier);
            PlayerSettings.Android.bundleVersionCode = config.BuildNumber;
            // 发布构建关闭日志：Player.log 在移动端会持续写盘，既耗电也影响性能。
            PlayerSettings.usePlayerLog = development;
            PlayerSettings.SetScriptingBackend(GetNamedBuildTarget(target), scriptingBackend);
        }

        /// <summary>加载构建配置；不存在时按默认值创建并落盘。</summary>
        /// <returns>始终返回一个可用实例。</returns>
        /// <remarks>
        /// 「读不到就建一个」是为了让新克隆的工程能直接构建而无需手动点菜单。
        /// 但注意创建后不会自动校准字段值，默认值只是起步模板，仍需人工检查。
        /// </remarks>
        public static CommonBuildConfig BuildConfig()
        {
            var path = ModuleCatalogFactory.ConfigDirectory + "/CommonBuildConfig.asset";
            var config = AssetDatabase.LoadAssetAtPath<CommonBuildConfig>(path);
            if (config != null)
                return config;
            // 目录可能还不存在（全新工程），CreateAsset 要求父目录必须已存在。
            Directory.CreateDirectory(ModuleCatalogFactory.ConfigDirectory);
            config = ScriptableObject.CreateInstance<CommonBuildConfig>();
            AssetDatabase.CreateAsset(config, path);
            AssetDatabase.SaveAssets();
            return config;
        }

        /// <summary>
        /// 配置平台签名，返回一个「撤销本次修改」的委托。
        /// </summary>
        /// <param name="target">目标平台。</param>
        /// <param name="development">是否为开发构建。Android 开发构建跳过自定义签名。</param>
        /// <returns>无参还原委托；不需要改动任何设置时返回空操作。</returns>
        /// <exception cref="InvalidOperationException">Android 发布构建缺少必需的环境变量。</exception>
        /// <remarks>
        /// 签名材料<b>绝不</b>从仓库读取，而是全部来自环境变量。原因有两点：
        /// 一是密钥文件与口令不应该进入版本管理；二是 CI 与本地可以用不同凭据而无需改工程。
        /// <para>
        /// 返回值的设计让调用方能在 <c>finally</c> 中无条件执行还原，
        /// 不需要在每个分支上判断「这次到底改没改」。
        /// </para>
        /// </remarks>
        private static Action ConfigureSigning(BuildTarget target, bool development)
        {
            if (target == BuildTarget.Android)
            {
                // 开发构建用 Unity 自动生成的调试签名即可，省去配置成本。
                if (development)
                    return () => { };

                // 发布构建：四项缺一不可，任一缺失都立即失败。
                var keystorePath = RequiredEnvironmentVariable("UNITY_ANDROID_KEYSTORE_PATH");
                var keystorePassword = RequiredEnvironmentVariable("UNITY_ANDROID_KEYSTORE_PASS");
                var keyAlias = RequiredEnvironmentVariable("UNITY_ANDROID_KEY_ALIAS");
                var keyAliasPassword = RequiredEnvironmentVariable("UNITY_ANDROID_KEY_ALIAS_PASS");
                // 改动前先全部存档，还原时逐字段写回。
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
                    // 还原后立即落盘：签名口令留在 ProjectSettings 里过夜是不可接受的。
                    AssetDatabase.SaveAssets();
                };
            }
            if (target == BuildTarget.iOS)
            {
                // iOS 团队 ID 是可选项：没有就沿用工程里已有的手动签名配置。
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
            // 桌面与 WebGL 不涉及签名。
            return () => { };
        }

        /// <summary>读取必需的环境变量，为空则抛出带变量名的异常。</summary>
        /// <param name="name">环境变量名。</param>
        /// <returns>变量值。</returns>
        /// <exception cref="InvalidOperationException">变量未设置或仅含空白。</exception>
        private static string RequiredEnvironmentVariable(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"Release signing requires environment variable '{name}'.");
            return value;
        }

        /// <summary>把具体的 <see cref="BuildTarget"/> 归并到 Unity 的构建目标分组。</summary>
        /// <param name="target">具体平台。</param>
        /// <returns>对应的分组。</returns>
        /// <exception cref="ArgumentOutOfRangeException">平台未在支持列表内。</exception>
        /// <remarks>
        /// 三个桌面平台共用一个分组，因为它们共享同一套 PlayerSettings 分区。
        /// </remarks>
        private static BuildTargetGroup GetBuildTargetGroup(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64 => BuildTargetGroup.Standalone,
            BuildTarget.Android => BuildTargetGroup.Android,
            BuildTarget.iOS => BuildTargetGroup.iOS,
            BuildTarget.WebGL => BuildTargetGroup.WebGL,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

        /// <summary>
        /// 把 <see cref="BuildTarget"/> 映射到新版 API 使用的 <see cref="NamedBuildTarget"/>。
        /// </summary>
        /// <param name="target">具体平台。</param>
        /// <returns>命名构建目标。</returns>
        /// <exception cref="ArgumentOutOfRangeException">平台未在支持列表内。</exception>
        /// <remarks>
        /// Unity 已弃用接受 <see cref="BuildTargetGroup"/> 的 SetScriptingBackend 重载，
        /// 必须走 NamedBuildTarget，否则会报过时警告。
        /// </remarks>
        private static NamedBuildTarget GetNamedBuildTarget(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneOSX or BuildTarget.StandaloneLinux64 => NamedBuildTarget.Standalone,
            BuildTarget.Android => NamedBuildTarget.Android,
            BuildTarget.iOS => NamedBuildTarget.iOS,
            BuildTarget.WebGL => NamedBuildTarget.WebGL,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };

        /// <summary>决定本次构建使用的脚本后端。</summary>
        /// <param name="target">目标平台。</param>
        /// <param name="development">是否为开发构建。</param>
        /// <param name="config">配置来源，提供桌面开发构建的默认后端。</param>
        /// <param name="desktopBackendOverride">显式覆盖值，优先级最高。</param>
        /// <returns>Unity 的脚本后端实现枚举。</returns>
        /// <remarks>
        /// 规则很简单：只有「桌面 + 开发构建」允许 Mono，其余一律 IL2CPP。
        /// 原因：Mono 无法在移动端与 WebGL 上运行，而热更（HybridCLR）又强依赖 IL2CPP。
        /// 把这条规则固化在这里，避免某个菜单项漏传参数就产出不可用的包。
        /// </remarks>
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

        /// <summary>生成输出目录名中的「变体」片段，用于区分同一版本的多种构建形态。</summary>
        /// <param name="development">是否为开发构建。</param>
        /// <param name="scriptingBackend">脚本后端。</param>
        /// <param name="hotUpdateEnabled">是否启用热更。</param>
        /// <returns>形如 <c>release-il2cpp-hotupdate</c> 的字符串。</returns>
        /// <remarks>
        /// 把三个维度编进目录名，是为了让多份产物能在 <c>Builds/</c> 下共存而不互相覆盖，
        /// 也便于发布脚本只靠路径就能判断这份包是哪种形态。
        /// </remarks>
        private static string GetVariant(bool development, ScriptingImplementation scriptingBackend, bool hotUpdateEnabled)
            => $"{(development ? "development" : "release")}-{(scriptingBackend == ScriptingImplementation.Mono2x ? "mono" : "il2cpp")}{(hotUpdateEnabled ? "-hotupdate" : string.Empty)}";

        /// <summary>把平台映射为输出目录名。</summary>
        /// <param name="target">目标平台。</param>
        /// <returns>简短、跨平台安全的目录名。</returns>
        private static string GetOutputFolder(BuildTarget target) => target switch
        {
            BuildTarget.StandaloneWindows64 => "win-x64",
            BuildTarget.StandaloneOSX => "macos",
            BuildTarget.StandaloneLinux64 => "linux-x64",
            BuildTarget.Android => "android",
            BuildTarget.iOS => "ios",
            BuildTarget.WebGL => "webgl",
            // 兜底用枚举名：将来新增平台时不会因为抛异常而阻断构建。
            _ => target.ToString()
        };

        /// <summary>生成可执行文件名（含平台特有后缀）。</summary>
        /// <param name="target">目标平台。</param>
        /// <param name="config">配置来源，提供产品名与 AAB 开关。</param>
        /// <returns>可执行文件名。</returns>
        /// <remarks>
        /// 产品名里的空格替换为连字符：Windows 与许多 CI 工具对带空格的路径处理不一致，
        /// 用一个无歧义的名字能省掉大量脚本引号问题。
        /// </remarks>
        private static string GetExecutableName(BuildTarget target, CommonBuildConfig config)
        {
            var name = config.ProductName.Replace(' ', '-');
            return target switch
            {
                BuildTarget.StandaloneWindows64 => $"{name}.exe",
                // macOS 的 .app 其实是目录包，BuildPipeline 会自动处理成 bundle 结构。
                BuildTarget.StandaloneOSX => $"{name}.app",
                BuildTarget.Android => config.AndroidAppBundle ? $"{name}.aab" : $"{name}.apk",
                // iOS 产物是 Xcode 工程目录，不带后缀。
                BuildTarget.iOS => name,
                BuildTarget.StandaloneLinux64 => name,
                BuildTarget.WebGL => name,
                _ => name
            };
        }

        /// <summary>
        /// 把本次构建的关键元信息写成 JSON 报告，供 CI 归档与版本追溯。
        /// </summary>
        /// <param name="config">配置来源，提供产品名/版本/构建号与输出根目录。</param>
        /// <param name="target">目标平台。</param>
        /// <param name="development">是否为开发构建。</param>
        /// <param name="scriptingBackend">脚本后端。</param>
        /// <param name="outputPath">产物的最终路径。</param>
        /// <param name="summary">打包结果汇总，含耗时、体积与成败。</param>
        /// <param name="hotUpdateProfile">热更配置，用于记录是否启用了热更及其钩子。</param>
        /// <param name="hotUpdateArtifacts">热更产物，可能为 null（未启用热更时）。</param>
        /// <remarks>
        /// 失败构建也会走到这里，所以报告中保留了 <c>Result</c> 字段——
        /// 「为什么失败、失败在哪个平台、耗时多少」正是事后复盘最需要的信息。
        /// <para>
        /// <c>CommitSha</c> 从 <c>GITHUB_SHA</c> 读取，本地构建时为空字符串，
        /// 这样本地与 CI 共用同一份代码而不需要额外参数。
        /// </para>
        /// </remarks>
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
            // 用可序列化的扁平结构而不是 Unity 的 BuildReport：
            // BuildReport 对象无法直接 JSON 化，而且字段随 Unity 版本变化，不适合归档。
            var report = new SerializableBuildReport
            {
                Product = config.ProductName,
                Version = config.Version,
                BuildNumber = config.BuildNumber,
                Target = target.ToString(),
                Development = development,
                ScriptingBackend = scriptingBackend.ToString(),
                HotUpdateEnabled = hotUpdateProfile.Enabled,
                // 未启用热更时不留空悬的钩子名，避免报告读者误以为热更参与过构建。
                HotUpdateHook = hotUpdateProfile.Enabled ? hotUpdateProfile.BuildHookId : string.Empty,
                // 只保留文件名：绝对路径在 CI 之间不可比，文件名足以说明打进了哪些程序集。
                HotUpdateAssemblies = hotUpdateArtifacts?.HotUpdateAssemblyPaths.Select(Path.GetFileName).ToArray() ?? Array.Empty<string>(),
                HotUpdateManifest = hotUpdateArtifacts?.ManifestPath ?? string.Empty,
                Result = summary.result.ToString(),
                TotalSeconds = summary.totalTime.TotalSeconds,
                OutputBytes = (long)summary.totalSize,
                OutputPath = Path.GetFullPath(outputPath),
                UnityVersion = Application.unityVersion,
                CommitSha = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? string.Empty
            };
            // 报告统一放在 <OutputRoot>/reports，与各平台产物目录平级，便于一次打包上传。
            var reportDirectory = Path.Combine(config.OutputRoot, "reports");
            Directory.CreateDirectory(reportDirectory);
            var variant = GetVariant(development, scriptingBackend, hotUpdateProfile.Enabled);
            // 文件名包含全部区分维度，同一份报告不会被后续构建覆盖。
            var reportPath = Path.Combine(reportDirectory, $"{config.ProductName}-{target}-{variant}-{config.Version}-b{config.BuildNumber}.json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, prettyPrint: true));
        }

        /// <summary>
        /// 测试回调接收器。把 TestRunner 的生命周期事件转成日志与进程退出码。
        /// </summary>
        /// <remarks>
        /// 之所以单独实现 <see cref="ICallbacks"/> 而不是用匿名订阅：接口方法多且签名固定，
        /// 用类实现能保证「哪些事件被处理了」一目了然，也不会漏实现导致编译失败。
        /// </remarks>
        private sealed class TestCallbacks : ICallbacks
        {
            /// <summary>发起本次测试的 Runner，测试结束后需要销毁它。</summary>
            private readonly TestRunnerApi _runner;

            /// <summary>构造回调，绑定所属 Runner。</summary>
            /// <param name="runner">发起测试的 Runner 实例。</param>
            public TestCallbacks(TestRunnerApi runner) => _runner = runner;

            /// <summary>测试开始。只记录总数，方便对照最终统计判断是否有用例被跳过。</summary>
            /// <param name="testsToRun">本次将要执行的测试树。</param>
            public void RunStarted(ITestAdaptor testsToRun) => Debug.Log($"Running {testsToRun.TestCaseCount} EditMode tests.");

            /// <summary>
            /// 测试全部结束。输出汇总、销毁 Runner，并在批处理模式下设置进程退出码。
            /// </summary>
            /// <param name="result">总体结果。</param>
            /// <remarks>
            /// 批处理模式必须显式 <see cref="EditorApplication.Exit"/>：Unity 在 <c>-runTests</c>
            /// 结束后不会自动退出，不退出 CI 就会一直挂到超时。
            /// 退出码区分成败，让流水线能正确判定这一步的结论。
            /// </remarks>
            public void RunFinished(ITestResultAdaptor result)
            {
                Debug.Log($"EditMode tests finished: {result.TestStatus} ({result.PassCount} passed, {result.FailCount} failed, {result.SkipCount} skipped).");
                var failed = result.TestStatus != TestStatus.Passed;
                // 销毁 ScriptableObject 必须用 DestroyImmediate：编辑器非播放模式下 Destroy 不会立即生效，
                // 残留的 Runner 会导致下一次测试注册回调冲突。
                UnityEngine.Object.DestroyImmediate(_runner);
                _testRunner = null;
                if (Application.isBatchMode)
                    EditorApplication.Exit(failed ? 1 : 0);
            }

            /// <summary>单个测试开始。无需处理，保留空实现以满足接口。</summary>
            /// <param name="test">测试节点。</param>
            public void TestStarted(ITestAdaptor test) { }

            /// <summary>单个测试结束。仅失败时输出详细错误，避免成功用例刷屏。</summary>
            /// <param name="result">该用例的结果。</param>
            public void TestFinished(ITestResultAdaptor result)
            {
                if (result.TestStatus == TestStatus.Failed)
                    Debug.LogError($"{result.FullName}: {result.Message}");
            }
        }

        /// <summary>
        /// PlayerSettings 与构建开关的快照。构建前拍下、构建后写回。
        /// </summary>
        /// <remarks>
        /// 为什么需要它：<see cref="Build"/> 会按目标平台临时改写十余个全局字段。
        /// 如果不还原，开发者构建完一个 Android 包回到编辑器，会发现自己的工程
        /// 变成了 Android 平台、版本号被改、日志被关——这类「构建后遗症」极难自查。
        /// <para>
        /// 快照在构造时一次性读全，不做惰性读取：惰性读取会读到已被修改后的值。
        /// </para>
        /// </remarks>
        private sealed class PlayerSettingsSnapshot
        {
            /// <summary>当前构建平台的命名目标，用于还原脚本后端。</summary>
            private readonly NamedBuildTarget _namedTarget;

            /// <summary>公司名原值。</summary>
            private readonly string _companyName;

            /// <summary>产品名原值。</summary>
            private readonly string _productName;

            /// <summary>Bundle 版本原值。</summary>
            private readonly string _bundleVersion;

            /// <summary>Android 应用标识原值。</summary>
            private readonly string _androidIdentifier;

            /// <summary>iOS 应用标识原值。</summary>
            private readonly string _iosIdentifier;

            /// <summary>Android versionCode 原值。</summary>
            private readonly int _androidVersionCode;

            /// <summary>Player 日志开关原值。</summary>
            private readonly bool _usePlayerLog;

            /// <summary>开发构建开关原值。</summary>
            private readonly bool _development;

            /// <summary>AAB 输出开关原值。</summary>
            private readonly bool _buildAppBundle;

            /// <summary>脚本后端原值。</summary>
            private readonly ScriptingImplementation _scriptingBackend;

            /// <summary>私有构造：通过 <see cref="Capture"/> 创建，保证「先读后改」的顺序不被破坏。</summary>
            /// <param name="target">即将构建的目标平台。</param>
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

            /// <summary>拍摄当前设置快照。</summary>
            /// <param name="target">即将构建的目标平台。</param>
            /// <returns>快照实例。</returns>
            public static PlayerSettingsSnapshot Capture(BuildTarget target) => new(target);

            /// <summary>把所有字段写回原值。</summary>
            /// <remarks>
            /// 逐字段赋值而不是整体替换对象：PlayerSettings 是静态门面，没有「整体替换」的入口。
            /// </remarks>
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

        /// <summary>
        /// 落盘的构建报告结构。扁平化、全 public 字段，专为 <see cref="JsonUtility"/> 设计。
        /// </summary>
        /// <remarks>
        /// 字段必须初始化：<see cref="JsonUtility"/> 在 <c>prettyPrint</c> 模式下
        /// 对 null 字符串会输出 <c>""</c>，但显式给默认值能让报告在没有值时也保持结构稳定，
        /// 便于下游解析器按固定 schema 读取。
        /// </remarks>
        [Serializable]
        private sealed class SerializableBuildReport
        {
            /// <summary>产品名。</summary>
            public string Product = string.Empty;

            /// <summary>版本号。</summary>
            public string Version = string.Empty;

            /// <summary>构建号。</summary>
            public int BuildNumber;

            /// <summary>目标平台名。</summary>
            public string Target = string.Empty;

            /// <summary>是否为开发构建。</summary>
            public bool Development;

            /// <summary>脚本后端名。</summary>
            public string ScriptingBackend = string.Empty;

            /// <summary>是否启用热更。</summary>
            public bool HotUpdateEnabled;

            /// <summary>热更构建钩子标识。</summary>
            public string HotUpdateHook = string.Empty;

            /// <summary>打进热更包的程序集文件名列表。</summary>
            public string[] HotUpdateAssemblies = Array.Empty<string>();

            /// <summary>热更清单的绝对路径。</summary>
            public string HotUpdateManifest = string.Empty;

            /// <summary>构建结果枚举名。</summary>
            public string Result = string.Empty;

            /// <summary>总耗时（秒）。</summary>
            public double TotalSeconds;

            /// <summary>产物总字节数。</summary>
            public long OutputBytes;

            /// <summary>产物绝对路径。</summary>
            public string OutputPath = string.Empty;

            /// <summary>构建所用的 Unity 版本。</summary>
            public string UnityVersion = string.Empty;

            /// <summary>触发构建的提交号，本地构建时为空。</summary>
            public string CommitSha = string.Empty;
        }
    }
}
