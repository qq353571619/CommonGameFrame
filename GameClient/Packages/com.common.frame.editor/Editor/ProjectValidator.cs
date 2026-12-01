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
    /// <summary>
    /// 工程完整性校验器。构建前的「体检」：把一切会导致产出坏包或无法启动的问题一次列全。
    /// </summary>
    /// <remarks>
    /// 与 <c>HotUpdatePolicyValidator</c> 的分工：这里检查的是<b>工程级</b>前置条件
    /// （编译状态、PlayerSettings、启动场景、构建列表、资源后端），
    /// 后者只关心热更策略。两者在构建流程里顺序执行，任何一项失败都会中止构建。
    /// <para>
    /// 为什么必须先检查编译是否成功：Unity 允许在编译报错的状态下继续点构建，
    /// 此时 <see cref="BuildPipeline"/> 会用「上一次编译成功的程序集」打包，
    /// 产出的包与当前源码不一致——这是最容易被误判为「代码改了没生效」的陷阱。
    /// </para>
    /// <para>
    /// 返回值而非抛异常，是为了让菜单入口与构建流程共用同一套检查：
    /// 菜单只想看报告，构建需要据此决定是否继续。
    /// </para>
    /// </remarks>
    public static class ProjectValidator
    {
        /// <summary>菜单入口。结果只体现在 Console 日志与返回值上。</summary>
        [MenuItem("Common Frame/Validate Project", priority = 40)]
        public static void ValidateFromMenu() => Validate();

        /// <summary>
        /// 执行全量工程校验。
        /// </summary>
        /// <returns>没有任何错误时返回 <c>true</c>；仅存在警告时仍返回 <c>true</c>。</returns>
        /// <remarks>
        /// 错误与警告分开收集：错误阻断构建，警告只提示。
        /// 例如「构建配置缺失」只是警告——因为 <c>BuildRunner</c> 会自动创建默认配置，
        /// 属于可自愈情况，不该拦住构建。
        /// </remarks>
        public static bool Validate()
        {
            var errors = new List<string>();
            var warnings = new List<string>();

            // ---- 组一：编辑器与 PlayerSettings 的基本状态 ----
            // 编译失败时打包会用陈旧程序集，产出的包与源码不符，必须直接拦下。
            if (EditorUtility.scriptCompilationFailed)
                errors.Add("C# compilation failed. Fix compiler errors before continuing.");
            // 默认公司名会污染安装包元数据，且难以在发版后更正，视为错误。
            if (string.IsNullOrWhiteSpace(PlayerSettings.companyName) || PlayerSettings.companyName == "DefaultCompany")
                errors.Add("Set a real Company Name in Project Settings.");
            // 版本号必须是可解析的数字三段式：资源版本比较与热更清单都依赖这一点。
            if (!Frame.Resources.ResourceVersion.TryParse(PlayerSettings.bundleVersion, out _))
                errors.Add($"Bundle Version '{PlayerSettings.bundleVersion}' is not numeric SemVer.");

            // ---- 组二：构建配置资产 ----
            var config = AssetDatabase.LoadAssetAtPath<CommonBuildConfig>(ModuleCatalogFactory.ConfigDirectory + "/CommonBuildConfig.asset");
            if (config == null)
            {
                // 缺失可自愈（BuildRunner 会建默认配置），因此只是警告。
                warnings.Add("Build config is missing. BuildRunner will create the default config.");
            }
            else
            {
                // 存在时反而要严格：字段为空说明用户主动改坏了，不能靠默认值蒙混过关。
                if (string.IsNullOrWhiteSpace(config.ProductName))
                    errors.Add("Build Config ProductName is required.");
                if (config.BuildNumber <= 0)
                    errors.Add("Build Config BuildNumber must be greater than zero.");
                if (string.IsNullOrWhiteSpace(config.ApplicationIdentifier))
                    errors.Add("Build Config ApplicationIdentifier is required.");
                // 输出根目录的三连校验与 BuildRunner.ValidateConfig 保持一致：
                // 校验器与构建流程的判断标准必须完全相同，否则会出现「校验通过但构建报错」。
                if (string.IsNullOrWhiteSpace(config.OutputRoot) || Path.IsPathRooted(config.OutputRoot) ||
                    config.OutputRoot.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(segment => segment == ".."))
                    errors.Add("Build Config OutputRoot must be a relative path inside the Unity project.");
            }

            // ---- 组三：热更配置 ----
            var hotUpdateProfile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(HotUpdateProfileFactory.ProfilePath);
            if (hotUpdateProfile == null)
                warnings.Add("Hot Update Profile is missing. BuildRunner will create a disabled profile.");

            // ---- 组四：启动场景与模块目录（互相依赖，故放在同一分支） ----
            ModuleCatalog? catalog = null;
            if (!File.Exists(BootstrapSceneGenerator.ScenePath))
            {
                errors.Add($"Bootstrap scene is missing: {BootstrapSceneGenerator.ScenePath}");
            }
            else
            {
                ValidateBootstrapScene(BootstrapSceneGenerator.ScenePath, errors);
                // 场景存在但没进构建列表，等于构建出来的包根本不会加载它——黑屏包。
                if (!EditorBuildSettings.scenes.Any(scene => scene.enabled && scene.path == BootstrapSceneGenerator.ScenePath))
                    errors.Add("Bootstrap scene must be enabled in Build Settings.");
                catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(ModuleCatalogFactory.CatalogPath);
                if (catalog == null)
                    errors.Add($"Module catalog is missing: {ModuleCatalogFactory.CatalogPath}");
                else
                {
                    // 用 Resolve 而不是 Validate：Resolve 会真正实例化模块并做拓扑排序，
                    // 能发现「类型字符串拼错导致反射失败」这类 Validate 看不出的问题。
                    try
                    {
                        ModuleGraph.Resolve(catalog.Modules);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception.Message);
                    }

                    // 热更只在启用时校验：关闭热更的工程不该被热更规则约束。
                    if (hotUpdateProfile is { Enabled: true })
                    {
                        var target = EditorUserBuildSettings.activeBuildTarget;
                        var namedTarget = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(target));
                        var scriptingBackend = PlayerSettings.GetScriptingBackend(namedTarget);
                        errors.AddRange(HotUpdatePolicyValidator.Validate(hotUpdateProfile, target, scriptingBackend, catalog));
                        try
                        {
                            // 插件可用性检查单独 try：反射失败会抛异常，
                            // 但不应因此跳过后面资源后端的检查（后面的 try 是独立的）。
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

            // ---- 组五：资源后端 ----
            // 资源后端是插件提供的，其校验接口直接接收 errors/warnings 列表就地追加，
            // 因此必须整体 try 住：后端在未配置时可能抛异常而不是往列表里写。
            try
            {
                ResourceBackendEditorUtility.GetSelectedHook().Validate(errors, warnings);
            }
            catch (Exception exception)
            {
                errors.Add(exception.Message);
            }
            // Unity 新建工程的默认应用标识，发布前必须改掉，否则会与应用商店/其它应用冲突。
            if (PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android) == "com.DefaultCompany.GameClient")
                warnings.Add("Change the Android application identifier before publishing.");

            // 逐条输出：Console 里按级别着色，错误一眼可见。
            // 前缀统一加 [Project Validation]，便于在大量日志中过滤。
            foreach (var warning in warnings)
                Debug.LogWarning($"[Project Validation] {warning}");
            foreach (var error in errors)
                Debug.LogError($"[Project Validation] {error}");
            if (errors.Count == 0)
                Debug.Log($"[Project Validation] Passed with {warnings.Count} warning(s).");
            return errors.Count == 0;
        }

        /// <summary>
        /// 静态检查启动场景文件内容：必须含 CommonBootstrap 组件，且不含丢失的脚本引用。
        /// </summary>
        /// <param name="scenePath">场景资产路径。</param>
        /// <param name="errors">错误收集列表，就地追加。</param>
        /// <remarks>
        /// 为什么要直接读 YAML 文本而不是打开场景检查：打开场景会切换当前编辑场景，
        /// 在构建流程中这样做既慢又有副作用（可能触发用户场景的保存提示）。
        /// 文本匹配虽然粗暴，但对「组件是否存在」「脚本 GUID 是否失效」这两件事足够可靠，
        /// 而且完全无副作用、可在批处理模式下运行。
        /// <para>
        /// 丢失脚本是打包后最常见的「空场景/空对象」根因：脚本被删或程序集被移除后，
        /// Unity 只会在 Inspector 里显示 Missing，构建时不报错，运行期才是一堆空引用。
        /// </para>
        /// </remarks>
        private static void ValidateBootstrapScene(string scenePath, List<string> errors)
        {
            var sceneText = File.ReadAllText(scenePath);

            // 这个标识由 Unity 序列化 MonoBehaviour 时写入，含命名空间与类型全名，
            // 只要组件挂在场景里就必然出现。用它判定比解析 YAML 结构简单得多。
            const string bootstrapIdentifier = "m_EditorClassIdentifier: Frame.Core::Frame.Core.CommonBootstrap";
            if (!sceneText.Contains(bootstrapIdentifier, StringComparison.Ordinal))
                errors.Add($"Bootstrap scene does not contain a CommonBootstrap component: {scenePath}");

            // 扫描所有 MonoBehaviour 的脚本引用（classID 11500000 即 MonoBehaviour），
            // 逐个确认 GUID 还能映射到资产。用 HashSet 去重：
            // 同一个脚本挂在多个对象上时，报一次就够，不必刷屏。
            var missingScripts = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in Regex.Matches(sceneText, @"m_Script:\s*\{fileID:\s*11500000,\s*guid:\s*([0-9a-fA-F]{32})"))
            {
                var guid = match.Groups[1].Value;
                // GUIDToAssetPath 返回空串表示该 GUID 已无对应资产。
                if (string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(guid)))
                    missingScripts.Add(guid);
            }
            foreach (var guid in missingScripts)
                errors.Add($"Bootstrap scene references missing script GUID {guid}: {scenePath}");
        }
    }
}
