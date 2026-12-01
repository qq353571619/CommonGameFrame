#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// 热更策略校验器。在真正构建之前，静态地拦截所有「会让热更包在运行期失效」的配置错误。
    /// </summary>
    /// <remarks>
    /// 热更的失败模式极其昂贵：配错不会在构建时报错，而是表现为玩家更新后启动黑屏、
    /// 类型找不到、或者 AOT 泛型实例化崩溃——这类问题往往只能靠回滚线上版本挽回。
    /// 因此这里采取<b>宁可误报不可漏报</b>的策略：能静态判定的一律拒绝构建。
    /// <para>
    /// 校验的四个维度：
    /// <list type="number">
    /// <item>环境前提：平台在白名单内、后端为 IL2CPP、策略枚举有效。</item>
    /// <item>程序集边界：AOT 不得引用热更、框架与 Editor/Test 程序集必须留在 AOT。</item>
    /// <item>asmdef 约束：热更程序集必须 <c>autoReferenced = false</c> 且非 Platform-Only(Editor)。</item>
    /// <item>模块图约束：模块归属分明、热更模块不得被 AOT 模块依赖、合并后的图必须可拓扑排序。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 返回错误列表而不是抛异常：一次构建可能同时存在多个配置问题，
    /// 一次性全部列出能避免「改一个、再构建、再报下一个」的反复试错。
    /// </para>
    /// </remarks>
    public static class HotUpdatePolicyValidator
    {
        /// <summary>
        /// 校验热更配置是否允许在当前目标平台上构建。
        /// </summary>
        /// <param name="profile">热更配置；为 null 表示未配置。</param>
        /// <param name="target">目标平台。</param>
        /// <param name="scriptingBackend">已解析的脚本后端。</param>
        /// <param name="baseCatalog">AOT 模块目录，可能为 null（目录缺失时上层已有告警）。</param>
        /// <returns>错误消息列表；为空表示通过。</returns>
        /// <remarks>
        /// 该方法<b>不</b>检查「配置为空」这类问题：未启用热更时直接返回空列表，
        /// 由调用方决定是否需要提示「你其实没开热更」。这样同一个方法既能用于
        /// 「校验热更是否配置正确」，也能安全地在热更关闭时被无条件调用。
        /// </remarks>
        public static IReadOnlyList<string> Validate(
            HotUpdateProfile? profile,
            BuildTarget target,
            ScriptingImplementation scriptingBackend,
            ModuleCatalog? baseCatalog)
        {
            var errors = new List<string>();
            // 未启用热更：没有任何策略需要校验，直接通过。
            if (profile == null || !profile.Enabled)
                return errors;

            // ---- 维度一：环境前提 ----
            // 平台白名单是显式的：热更方案（尤其 AOT 相关）在不同平台上的成熟度差异很大，
            // 框架不替用户假设「应该都能用」。
            if (!(profile.SupportedTargets ?? new List<BuildTarget>()).Contains(target))
                errors.Add($"Hot update is not enabled for build target '{target}'.");
            // IL2CPP 是硬性要求：Mono 的解释执行模型与热更的 AOT+补充元数据机制不兼容。
            if (scriptingBackend != ScriptingImplementation.IL2CPP)
                errors.Add("Hot update requires the IL2CPP scripting backend.");
            // 枚举可能因为配置资产被手工改坏而取到非法值，此时 ToString 会得到数字，
            // 运行期按名解析就会失败。
            if (!Enum.IsDefined(typeof(HotUpdateFailurePolicy), profile.FailurePolicy))
                errors.Add("Hot Update Profile has an invalid failure policy.");
            // 包名会拼进磁盘路径，必须有值（更严格的字符校验在运行期由路径工具完成）。
            if (string.IsNullOrWhiteSpace(profile.CodePackageName))
                errors.Add("Hot Update Profile requires a code package name.");

            // ---- 维度二：程序集边界 ----
            var assemblies = (profile.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                .Where(assembly => assembly != null && assembly.Enabled)
                .ToArray();
            // 一个都没有意味着「开了热更但什么都不热更」，构建出的包与普通包无异，
            // 却带着热更的复杂度。视为配置错误。
            if (assemblies.Length == 0)
                errors.Add("Hot update requires at least one explicitly enabled assembly.");

            var assemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in assemblies)
            {
                var name = assembly.AssemblyName?.Trim() ?? string.Empty;
                // 名字带 .dll 是常见误填：后续按程序集名查表会全部落空。
                // 这里不做自动裁剪，而是明确报错，让配置保持唯一写法。
                if (string.IsNullOrWhiteSpace(name) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add("Hot update assembly names must be non-empty and omit the .dll suffix.");
                    continue;
                }
                // 重名会让后续字典构建抛异常，提前报出更友好的错误。
                if (!assemblyNames.Add(name))
                    errors.Add($"Duplicate hot update assembly '{name}'.");
            }

            // 框架自身的程序集默认受保护，必须留在 AOT；只有显式列入 Overrides 才放行。
            // 这个「白名单式放宽」是为了防止有人图省事把整个框架扔进热更，
            // 那会让内核与热更加载器形成自举依赖，运行期无法启动。
            var frameworkOverrides = new HashSet<string>(
                (profile.FrameworkAssemblyOverrides ?? new List<string>()).Where(name => !string.IsNullOrWhiteSpace(name)),
                StringComparer.OrdinalIgnoreCase);
            foreach (var name in assemblyNames)
            {
                if (IsProtectedAssembly(name))
                    errors.Add($"Assembly '{name}' is protected and must remain AOT.");
                else if (name.StartsWith("Frame.", StringComparison.Ordinal) && !frameworkOverrides.Contains(name))
                    errors.Add($"Framework assembly '{name}' requires an explicit FrameworkAssemblyOverrides entry.");
            }

            // ---- 维度三：asmdef 约束 ----
            var definitions = LoadAssemblyDefinitions();
            foreach (var name in assemblyNames)
            {
                if (!definitions.TryGetValue(name, out var definition))
                {
                    errors.Add($"Hot update assembly definition '{name}' was not found.");
                    continue;
                }
                // autoReferenced=true 会让所有程序集自动引用它，
                // 等价于把热更程序集暴露成 AOT 可编译期引用，直接破坏热更边界。
                if (definition.AutoReferenced)
                    errors.Add($"Hot update assembly '{name}' must set autoReferenced to false.");
                // 只在 Editor 平台编译的程序集不会进入 Player，自然谈不上热更。
                if (definition.IncludePlatforms.Length == 1 && definition.IncludePlatforms[0] == "Editor")
                    errors.Add($"Hot update assembly '{name}' cannot be Editor-only.");
            }

            // 反向检查：任何 AOT 程序集都不能引用热更程序集。
            // IL2CPP 在 AOT 编译期就把引用固化进代码，若引用的是热更程序集，
            // 运行期加载的是另一份实现，类型标识对不上会直接崩溃。
            foreach (var definition in definitions.Values)
            {
                if (assemblyNames.Contains(definition.Name))
                    continue;
                var invalidReferences = (definition.References ?? Array.Empty<string>())
                    .Select(ResolveAssemblyReference)
                    .Where(name => name != null && assemblyNames.Contains(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (invalidReferences.Length > 0)
                    errors.Add($"AOT assembly '{definition.Name}' references hot update assembly(ies): {string.Join(", ", invalidReferences)}.");
            }

            // ---- 维度四：模块图约束 ----
            var baseModules = baseCatalog?.Modules ?? new List<ModuleDescriptor>();
            var hotModules = assemblies.SelectMany(assembly => assembly.Modules ?? new List<ModuleDescriptor>()).ToArray();
            var hotModuleIds = new HashSet<string>(
                hotModules.Where(module => module != null && !string.IsNullOrWhiteSpace(module.Id)).Select(module => module.Id),
                StringComparer.Ordinal);

            foreach (var module in baseModules)
            {
                if (module == null)
                    continue;
                // 属于热更程序集的模块不能同时出现在 AOT 目录里：
                // 两份描述会指向同一个模块 Id，内核启动时不知道用哪份。
                if (assemblyNames.Contains(module.AssemblyName))
                    errors.Add($"Module '{module.Id}' belongs to hot update assembly '{module.AssemblyName}' and must not be stored in the base ModuleCatalog.");
                // AOT 模块依赖热更模块是禁止的：AOT 模块在热更包加载之前就可能被初始化，
                // 依赖一个「还不存在」的模块必然失败。
                var invalidDependencies = (module.Dependencies ?? Array.Empty<string>()).Where(hotModuleIds.Contains).ToArray();
                if (invalidDependencies.Length > 0)
                    errors.Add($"AOT module '{module.Id}' cannot depend on hot update module(s): {string.Join(", ", invalidDependencies)}.");
            }

            // Bootstrap 扩展在内核启动前运行，此时热更程序集尚未加载，
            // 因此它们必须全部位于 AOT 程序集。
            foreach (var extension in baseCatalog?.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
            {
                if (extension != null && assemblyNames.Contains(extension.AssemblyName))
                    errors.Add($"Bootstrap extension '{extension.Id}' must remain in an AOT assembly.");
            }

            // 热更模块必须自报归属于其所在程序集：内核按程序集名决定从哪份 dll 反射创建类型，
            // 写错会导致「清单里说在 A 程序集、实际类型在 B 程序集」而加载失败。
            foreach (var assembly in assemblies)
            {
                foreach (var module in assembly.Modules ?? new List<ModuleDescriptor>())
                {
                    if (module == null)
                    {
                        errors.Add($"Hot update assembly '{assembly.AssemblyName}' contains a null module descriptor.");
                        continue;
                    }
                    if (!string.Equals(module.AssemblyName, assembly.AssemblyName, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"Hot module '{module.Id}' must reference its owning assembly '{assembly.AssemblyName}'.");
                }
            }

            // 最后把 AOT 与热更模块合起来做一次完整拓扑校验：
            // 前面检查的是「分区内部」的关系，这里检查合并后是否存在环或依赖缺失。
            try
            {
                ModuleGraph.Validate(baseModules.Concat(hotModules));
            }
            catch (Exception exception)
            {
                // 图校验抛出的异常消息本身已包含足够信息（哪个模块缺依赖/成环），
                // 直接转成错误条目，不再包一层。
                errors.Add(exception.Message);
            }

            return errors;
        }

        /// <summary>
        /// 判断某个程序集是否是「绝对不允许热更」的受保护程序集。
        /// </summary>
        /// <param name="name">程序集名。</param>
        /// <returns>受保护返回 <c>true</c>。</returns>
        /// <remarks>
        /// 三类受保护：
        /// <list type="bullet">
        /// <item><c>Frame.Core</c>：热更加载器本身，把自己热更等于自举，无解。</item>
        /// <item><c>Frame.Editor</c> 与所有 <c>*.Editor</c>：Editor 程序集不进 Player。</item>
        /// <item>名字含 <c>Test</c>/<c>Tests</c> 段：测试程序集不应随包分发。</item>
        /// </list>
        /// <para>
        /// 按「点分段全等」判断而不是 <c>Contains("Test")</c>，避免把
        /// <c>MyGame.LatestFeature</c> 这类正常名字误判为测试程序集。
        /// </para>
        /// </remarks>
        private static bool IsProtectedAssembly(string name)
        {
            if (string.Equals(name, "Frame.Core", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Frame.Editor", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".Editor", StringComparison.OrdinalIgnoreCase))
                return true;

            return name.Split('.').Any(part =>
                string.Equals(part, "Test", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(part, "Tests", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 扫描工程内全部 asmdef，建立「程序集名 → 关键属性」索引。
        /// </summary>
        /// <returns>以程序集名为键的只读字典。</returns>
        /// <remarks>
        /// 必须扫描全工程而不只是热更清单里列出的那些：判定「AOT 是否引用了热更」
        /// 需要知道所有 asmdef 的引用关系。
        /// <para>
        /// 用 <see cref="AssetDatabase.FindAssets"/> 而不是自己遍历文件系统：
        /// 前者只返回 Unity 已导入的资产，天然排除了被忽略目录，且能拿到 GUID 映射。
        /// </para>
        /// </remarks>
        private static IReadOnlyDictionary<string, AssemblyDefinitionData> LoadAssemblyDefinitions()
        {
            // 大小写不敏感：程序集名在 .NET 中不区分大小写，配置里大小写不一致不应视为错误。
            var definitions = new Dictionary<string, AssemblyDefinitionData>(StringComparer.OrdinalIgnoreCase);
            foreach (var guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                // 类型筛选理论上已保证是 asmdef，这里再确认一次后缀，
                // 防止某些插件把自定义资产也注册成同一类型。
                if (!path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                    continue;
                var document = LoadAssemblyDefinition(path);
                if (document == null || string.IsNullOrWhiteSpace(document.name))
                    continue;
                // 转存为全非空的强类型结构，后续判断不必到处判 null。
                definitions[document.name] = new AssemblyDefinitionData
                {
                    Name = document.name,
                    AutoReferenced = document.autoReferenced,
                    IncludePlatforms = document.includePlatforms ?? Array.Empty<string>(),
                    References = document.references ?? Array.Empty<string>()
                };
            }
            return definitions;
        }

        /// <summary>
        /// 把 asmdef 里的一条引用解析成程序集名。支持裸名与 <c>GUID:</c> 两种写法。
        /// </summary>
        /// <param name="reference">原始引用字符串。</param>
        /// <returns>程序集名；无法解析时返回 null。</returns>
        /// <remarks>
        /// 新版 Unity 默认把 asmdef 引用写成 <c>GUID:xxxx</c> 形式，这样重命名程序集不会断引用；
        /// 但老工程仍可能用裸名。两种都要支持，否则依赖分析会漏掉大量引用。
        /// <para>
        /// 解析失败返回 null 而不是抛异常：引用可能指向已被删除的资产，
        /// 这属于「引用失效」，由 Unity 自己报警，不该阻断热更校验。
        /// </para>
        /// </remarks>
        internal static string? ResolveAssemblyReference(string? reference)
        {
            if (string.IsNullOrWhiteSpace(reference))
                return null;
            // 裸名形式：直接返回。
            if (!reference.StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
                return reference.Trim();
            // GUID 形式：先转资产路径，再读 asmdef 拿名字。
            var path = AssetDatabase.GUIDToAssetPath(reference.Substring("GUID:".Length).Trim());
            return string.IsNullOrEmpty(path) ? null : LoadAssemblyDefinition(path)?.name;
        }

        /// <summary>读取并反序列化单个 asmdef 文件。</summary>
        /// <param name="path">资产路径。</param>
        /// <returns>文档模型；文件不存在或不是合法 JSON 时返回 null。</returns>
        /// <remarks>
        /// 优先用 <see cref="AssetDatabase.LoadAssetAtPath{T}"/> 读 <see cref="TextAsset"/>：
        /// 走 Unity 的缓存更快。但 asmdef 并不总是以 TextAsset 形式可加载（例如刚创建、
        /// 尚未导入时），因此回退到直接读磁盘文件。
        /// </remarks>
        private static AssemblyDefinitionDocument? LoadAssemblyDefinition(string path)
        {
            var json = AssetDatabase.LoadAssetAtPath<TextAsset>(path)?.text;
            if (json == null)
            {
                var fullPath = Path.GetFullPath(path);
                if (!File.Exists(fullPath))
                    return null;
                json = File.ReadAllText(fullPath);
            }
            return JsonUtility.FromJson<AssemblyDefinitionDocument>(json);
        }

        /// <summary>asmdef 文件的 JSON 映射。只声明校验需要的字段。</summary>
        /// <remarks>
        /// 字段名必须与 asmdef 的 JSON 键完全一致（小驼峰），<see cref="JsonUtility"/> 按名匹配。
        /// 可空数组字段保留 <c>?</c>：asmdef 允许省略这些键，用空数组兜底会把
        /// 「未声明」与「声明为空」混为一谈。
        /// </remarks>
        [Serializable]
        private sealed class AssemblyDefinitionDocument
        {
            /// <summary>程序集名。</summary>
            public string name = string.Empty;

            /// <summary>是否被所有程序集自动引用。默认值是 Unity 的默认值 <c>true</c>。</summary>
            public bool autoReferenced = true;

            /// <summary>限定编译平台列表；为空表示全平台。</summary>
            public string[]? includePlatforms;

            /// <summary>引用的其它程序集（裸名或 GUID 形式）。</summary>
            public string[]? references;
        }

        /// <summary>asmdef 的规整化副本。所有字段均有非空默认值，便于无条件使用。</summary>
        [Serializable]
        private sealed class AssemblyDefinitionData
        {
            /// <summary>程序集名。</summary>
            public string Name = string.Empty;

            /// <summary>是否被自动引用。</summary>
            public bool AutoReferenced = true;

            /// <summary>限定编译平台列表。</summary>
            public string[] IncludePlatforms = Array.Empty<string>();

            /// <summary>引用列表。</summary>
            public string[] References = Array.Empty<string>();
        }
    }
}
