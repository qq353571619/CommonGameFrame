#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Frame.Core;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor.HotUpdate
{
    /// <summary>
    /// 一次热更构建所需的全部上下文参数。只读快照，构建过程中不再回读全局状态。
    /// </summary>
    /// <remarks>
    /// 为什么要显式打包成对象：钩子（如 HybridCLR）需要在多个阶段（校验、生成）使用同一组参数。
    /// 如果每处都去读 <c>EditorUserBuildSettings</c>，中途状态被改动就会导致
    /// 「校验时是 A 平台、生成时是 B 平台」这类错位，产出的包与清单对不上。
    /// <para>
    /// 因此这里把参数固化，构建流程中所有下游都只读这一份。
    /// </para>
    /// </remarks>
    public sealed class HotUpdateBuildContext
    {
        /// <summary>构造上下文。两个引用型必需参数为空时立即失败。</summary>
        /// <param name="profile">热更配置资产。</param>
        /// <param name="baseCatalog">AOT 模块目录（基线模块清单）。</param>
        /// <param name="target">目标平台。</param>
        /// <param name="development">是否为开发构建。</param>
        /// <param name="scriptingBackend">已解析的脚本后端。</param>
        /// <param name="version">版本号，写入热更清单。</param>
        /// <param name="buildNumber">构建号，写入热更清单。</param>
        /// <exception cref="ArgumentNullException">profile 或 baseCatalog 为 null。</exception>
        /// <remarks>
        /// 用 <c>?? throw</c> 在构造函数里直接失败，而不是延迟到使用处：
        /// 构建上下文里出现 null 一定意味着上游串了流程，越早暴露越好。
        /// </remarks>
        public HotUpdateBuildContext(
            HotUpdateProfile profile,
            ModuleCatalog baseCatalog,
            BuildTarget target,
            bool development,
            ScriptingImplementation scriptingBackend,
            string version,
            int buildNumber)
        {
            Profile = profile ?? throw new ArgumentNullException(nameof(profile));
            BaseCatalog = baseCatalog ?? throw new ArgumentNullException(nameof(baseCatalog));
            Target = target;
            Development = development;
            ScriptingBackend = scriptingBackend;
            Version = version;
            BuildNumber = buildNumber;
        }

        /// <summary>热更配置资产。</summary>
        public HotUpdateProfile Profile { get; }

        /// <summary>AOT 基线模块目录。策略校验需要它来判断「哪些模块不该出现在热更里」。</summary>
        public ModuleCatalog BaseCatalog { get; }

        /// <summary>目标平台。</summary>
        public BuildTarget Target { get; }

        /// <summary>是否为开发构建。</summary>
        public bool Development { get; }

        /// <summary>脚本后端。热更要求 IL2CPP，该值来自校验通过的解析结果。</summary>
        public ScriptingImplementation ScriptingBackend { get; }

        /// <summary>版本号。</summary>
        public string Version { get; }

        /// <summary>构建号。</summary>
        public int BuildNumber { get; }
    }

    /// <summary>
    /// 热更构建产物集合。持有可选的「还原委托」，用于撤销钩子在生成过程中造成的全局副作用。
    /// </summary>
    /// <remarks>
    /// 关键设计是 <see cref="IDisposable"/>：钩子在生成时通常会临时改写第三方插件的全局配置
    /// （HybridCLR 需要把热更程序集列表写进它自己的 Settings 资产才能执行 Prebuild）。
    /// 这些改动必须在构建结束后还原，否则工程会长期处于「构建态配置」。
    /// <para>
    /// 采用「产物自带还原委托」而不是「调用方手动两步操作」，
    /// 是为了让 <c>using</c> / <c>try-finally</c> 成为唯一的正确用法，
    /// 减少忘记还原的机会。<see cref="Dispose"/> 可重复调用。
    /// </para>
    /// </remarks>
    public sealed class HotUpdateBuildArtifacts : IDisposable
    {
        /// <summary>还原委托。为 null 表示本次构建没有需要撤销的副作用。</summary>
        private readonly Action? _restore;

        /// <summary>构造产物集。</summary>
        /// <param name="hotUpdateAssemblyPaths">热更程序集路径列表。</param>
        /// <param name="metadataPaths">补充元数据（AOT 泛型实例化）程序集路径列表。</param>
        /// <param name="manifestPath">清单路径。生成后才有值，因此可为 null。</param>
        /// <param name="codePackagePath">代码包输出目录。钩子可能直接产出到固定目录。</param>
        /// <param name="restore">还原委托，可为 null。</param>
        /// <remarks>
        /// 入参用 <see cref="IReadOnlyList{T}"/> 接收但内部存为数组：对外只读、对内不可变，
        /// 防止调用方在构建中途修改集合内容。
        /// </remarks>
        public HotUpdateBuildArtifacts(
            IReadOnlyList<string> hotUpdateAssemblyPaths,
            IReadOnlyList<string> metadataPaths,
            string? manifestPath,
            string? codePackagePath,
            Action? restore = null)
        {
            HotUpdateAssemblyPaths = hotUpdateAssemblyPaths.ToArray();
            MetadataPaths = metadataPaths.ToArray();
            ManifestPath = manifestPath;
            CodePackagePath = codePackagePath;
            _restore = restore;
        }

        /// <summary>热更程序集的路径列表。</summary>
        public IReadOnlyList<string> HotUpdateAssemblyPaths { get; }

        /// <summary>补充元数据程序集的路径列表。</summary>
        public IReadOnlyList<string> MetadataPaths { get; }

        /// <summary>清单路径；清单尚未生成时为 null。</summary>
        public string? ManifestPath { get; }

        /// <summary>代码包目录；钩子未指定时为 null。</summary>
        public string? CodePackagePath { get; }

        /// <summary>执行还原。可重复调用，具体幂等性由钩子提供的委托保证。</summary>
        public void Dispose() => _restore?.Invoke();

        /// <summary>
        /// 生成一个「仅清单路径不同」的新产物集，原实例保持不变。
        /// </summary>
        /// <param name="manifestPath">新的清单路径。</param>
        /// <returns>新的产物集，共享同一份还原委托。</returns>
        /// <remarks>
        /// 不可变替换而非原地赋值：构建流程中同一份产物可能被多次传递，
        /// 原地改字段会让持有旧引用的下游看到意料之外的新值。
        /// </remarks>
        internal HotUpdateBuildArtifacts WithManifestPath(string manifestPath)
            => new(HotUpdateAssemblyPaths, MetadataPaths, manifestPath, CodePackagePath, _restore);
    }

    /// <summary>
    /// 热更构建钩子接口。把「具体热更方案」与「构建流程」解耦。
    /// </summary>
    /// <remarks>
    /// 框架本身不绑定 HybridCLR，只约定三件事：能否构建（校验）、怎么产出（生成）、
    /// 关闭时如何清理（禁用）。换方案只需新增一个实现并把 <see cref="HotUpdateProfile.BuildHookId"/>
    /// 指过去，构建流程代码无需改动。
    /// <para>
    /// 实现类必须有无参（含非 public）构造函数：框架通过
    /// <see cref="Activator.CreateInstance(Type, bool)"/> 反射创建，以便在编译期不依赖具体插件。
    /// </para>
    /// </remarks>
    public interface IHotUpdateBuildHook
    {
        /// <summary>钩子唯一标识，与 <see cref="HotUpdateProfile.BuildHookId"/> 精确匹配。</summary>
        string Id { get; }

        /// <summary>校验运行环境是否满足该方案的前置条件；不满足应抛异常。</summary>
        /// <param name="context">构建上下文。</param>
        void Validate(HotUpdateBuildContext context);

        /// <summary>产出热更程序集与元数据。</summary>
        /// <param name="context">构建上下文。</param>
        /// <returns>产物集合，必须携带还原委托（若有副作用）。</returns>
        HotUpdateBuildArtifacts Generate(HotUpdateBuildContext context);

        /// <summary>关闭热更时调用，用于把插件自身的全局开关复位。</summary>
        void Disable();
    }

    /// <summary>
    /// 钩子的发现与调度。基于 <see cref="TypeCache"/> 反射扫描所有实现。
    /// </summary>
    /// <remarks>
    /// 用 <see cref="TypeCache"/> 而不是自己遍历程序集：它是 Unity 维护的增量索引，
    /// 在大型工程上比手工反射快一个数量级，且能正确处理域重载后的缓存失效。
    /// <para>
    /// 所有解析都采用「必须恰好匹配一个」的策略。热更方案只能有一个生效，
    /// 若同时装了两套适配器却都声明同一个 Id，静默取第一个会让产出的包来源不明，
    /// 因此宁可报错要求人工消除歧义。
    /// </para>
    /// </remarks>
    public static class HotUpdateBuildHooks
    {
        /// <summary>
        /// 按配置解析出唯一的钩子实例。
        /// </summary>
        /// <param name="profile">热更配置。</param>
        /// <returns>匹配到的钩子；未启用热更时返回 null。</returns>
        /// <exception cref="InvalidOperationException">
        /// 启用了热更但未配置 BuildHookId，或匹配到的实现数量不为 1。
        /// </exception>
        /// <remarks>
        /// 未启用热更时返回 null 而不是抛异常，让调用方可以用 <c>?.</c> 串起来，
        /// 构建流程无需到处判断「热更开没开」。
        /// </remarks>
        public static IHotUpdateBuildHook? Resolve(HotUpdateProfile profile)
        {
            if (profile == null || !profile.Enabled)
                return null;
            // 启用热更却没写钩子名：配置错误，无法猜测用户意图。
            if (string.IsNullOrWhiteSpace(profile.BuildHookId))
                throw new InvalidOperationException("Hot Update Profile requires a BuildHookId.");

            // 过滤掉抽象类与开放泛型：它们无法实例化，扫描时出现属于正常情况。
            var matches = TypeCache.GetTypesDerivedFrom<IHotUpdateBuildHook>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .Select(type => (IHotUpdateBuildHook)Activator.CreateInstance(type, nonPublic: true)!)
                .Where(hook => string.Equals(hook.Id, profile.BuildHookId, StringComparison.Ordinal))
                .ToArray();
            // 数量不为 1 都视为错误：0 说明插件没装，>1 说明有重复实现。
            if (matches.Length != 1)
                throw new InvalidOperationException($"Hot update build hook '{profile.BuildHookId}' resolved to {matches.Length} implementations. Install and configure exactly one adapter.");
            return matches[0];
        }

        /// <summary>转发校验；未启用热更时为空操作。</summary>
        /// <param name="profile">热更配置。</param>
        /// <param name="context">构建上下文。</param>
        public static void Validate(HotUpdateProfile profile, HotUpdateBuildContext context)
            => Resolve(profile)?.Validate(context);

        /// <summary>
        /// 转发产物生成，并补上清单。清单生成失败时会先释放产物再抛出。
        /// </summary>
        /// <param name="profile">热更配置。</param>
        /// <param name="context">构建上下文。</param>
        /// <returns>带清单路径的产物；未启用热更时返回 null。</returns>
        /// <remarks>
        /// 失败路径必须显式 <c>Dispose</c>：钩子已经改过全局配置，
        /// 若因为写清单失败就直接抛出，那些改动就再也没人还原了。
        /// 这里用裸 <c>catch</c> 是为了不区分异常类型——任何失败都需要同样处理。
        /// </remarks>
        public static HotUpdateBuildArtifacts? Generate(HotUpdateProfile profile, HotUpdateBuildContext context)
        {
            var artifacts = Resolve(profile)?.Generate(context);
            if (artifacts == null)
                return null;
            try
            {
                return HotUpdateManifestGenerator.Write(context, artifacts);
            }
            catch
            {
                artifacts.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 调用所有已安装钩子的 <see cref="IHotUpdateBuildHook.Disable"/>。
        /// </summary>
        /// <remarks>
        /// 遍历<b>全部</b>实现而不是只处理配置指定的那一个：用户可能刚从 A 方案切到 B 方案，
        /// 此时 A 的全局开关仍然是打开的，只禁用当前方案会把 A 的残留状态留进包体。
        /// <para>
        /// 这里不构造失败处理：Disable 是尽力而为的清理动作，
        /// 若某个插件连类型都不存在，实例化会失败——但那种情况下它也不可能有残留状态。
        /// </para>
        /// </remarks>
        public static void DisableAll()
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<IHotUpdateBuildHook>()
                         .Where(type => !type.IsAbstract && !type.ContainsGenericParameters))
            {
                var hook = (IHotUpdateBuildHook)Activator.CreateInstance(type, nonPublic: true)!;
                hook.Disable();
            }
        }
    }
}
