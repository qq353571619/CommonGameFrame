#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 启动扩展点。用于在「读模块目录」与「真正启动内核」之间插入可变逻辑，
    /// 典型场景：按渠道追加模块、按平台裁剪模块、读取远端配置决定是否加载某个功能包。
    /// </summary>
    /// <remarks>
    /// 扩展只在启动阶段执行一次，不参与运行期。它的产出是「追加哪些模块」，而不是修改内核行为——
    /// 保持这个边界，才能让启动流程始终可推导。
    /// </remarks>
    public interface IBootstrapExtension
    {
        /// <summary>扩展唯一标识，用于排序与报错定位。</summary>
        string Id { get; }

        /// <summary>执行扩展逻辑，返回需要追加的模块。</summary>
        /// <param name="context">启动上下文，提供平台、持久化路径、基础模块列表等环境信息。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        Task<BootstrapContribution> PrepareAsync(BootstrapContext context, CancellationToken cancellationToken);
    }

    /// <summary>
    /// 启动上下文。把扩展需要用到的环境信息集中传入，
    /// 避免扩展内部直接调 <c>Application.xxx</c> 造成不可测试。
    /// </summary>
    public sealed class BootstrapContext
    {
        internal BootstrapContext(string persistentDataPath, RuntimePlatform platform, IReadOnlyList<string> baseModuleIds)
        {
            PersistentDataPath = persistentDataPath;

            // 拷贝一份，防止调用方后续改动集合影响到已构建的上下文。
            Platform = platform;
            BaseModuleIds = baseModuleIds.ToArray();
        }

        /// <summary>应用持久化目录，扩展可在此读写自己的配置文件。</summary>
        public string PersistentDataPath { get; }

        /// <summary>当前运行平台。</summary>
        public RuntimePlatform Platform { get; }

        /// <summary>模块目录中声明的原始模块 Id 列表（不含扩展追加的部分）。</summary>
        public IReadOnlyList<string> BaseModuleIds { get; }
    }

    /// <summary>
    /// 扩展的产出物：一组要追加到启动清单里的模块。
    /// </summary>
    public sealed class BootstrapContribution
    {
        /// <summary>空产出，供无需追加模块的扩展直接返回，省一次分配。</summary>
        public static BootstrapContribution Empty { get; } = new(Array.Empty<ModuleDescriptor>());

        public BootstrapContribution(IReadOnlyList<ModuleDescriptor> modules)
        {
            if (modules == null)
                throw new ArgumentNullException(nameof(modules));

            // 拷贝成数组，隔离外部集合的后续修改。
            Modules = modules.ToArray();
        }

        /// <summary>追加的模块描述。</summary>
        public IReadOnlyList<ModuleDescriptor> Modules { get; }
    }

    /// <summary>
    /// 启动扩展的序列化描述。与 <see cref="ModuleDescriptor"/> 同样的思路：
    /// 资产里存字符串类型名，解析时再做校验，避免 Unity 序列化对类型引用的限制。
    /// </summary>
    [Serializable]
    public sealed class BootstrapExtensionDescriptor
    {
        /// <summary>扩展唯一标识。</summary>
        public string Id = string.Empty;

        /// <summary>实现类型全名。</summary>
        public string TypeName = string.Empty;

        /// <summary>实现类型所在程序集名。</summary>
        public string AssemblyName = string.Empty;

        /// <summary>执行顺序，升序。影响多个扩展追加模块的先后。</summary>
        public int Order;

        /// <summary>是否启用。关闭后该扩展会被直接跳过，无需从资产里删除。</summary>
        public bool Enabled = true;

        /// <summary>解析并校验扩展类型。</summary>
        /// <exception cref="InvalidOperationException">未配置或类型不合法。</exception>
        public Type ResolveType()
        {
            if (string.IsNullOrWhiteSpace(TypeName) || string.IsNullOrWhiteSpace(AssemblyName))
                throw new InvalidOperationException($"Bootstrap extension '{Id}' has no serialized type.");

            // 与模块解析相同的三重校验：存在、非抽象、实现了约定接口。
            var type = Type.GetType($"{TypeName}, {AssemblyName}", throwOnError: false);
            if (type == null || type.IsAbstract || !typeof(IBootstrapExtension).IsAssignableFrom(type))
                throw new InvalidOperationException($"Bootstrap extension '{Id}' cannot resolve a concrete IBootstrapExtension type: {TypeName}, {AssemblyName}.");
            return type;
        }
    }

    /// <summary>
    /// 启动准备：把模块目录 + 所有扩展的产出合并成最终模块清单，并做一次整体校验。
    /// </summary>
    public static class BootstrapPreparation
    {
        /// <summary>执行所有启用的扩展，合成最终模块清单。</summary>
        /// <param name="catalog">模块目录资产。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>基础模块 + 扩展追加模块，已通过依赖图校验。</returns>
        /// <exception cref="InvalidOperationException">扩展创建失败、返回空产出，或合成后的依赖图非法。</exception>
        public static async Task<IReadOnlyList<ModuleDescriptor>> PrepareAsync(
            ModuleCatalog catalog,
            CancellationToken cancellationToken = default)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));

            // 目录里的模块声明即「基础模块」。
            var baseModules = (catalog.Modules ?? new List<ModuleDescriptor>()).ToArray();

            // 构建上下文。BaseModuleIds 过滤掉 null，避免脏数据传进扩展。
            var context = new BootstrapContext(
                Application.persistentDataPath,
                Application.platform,
                baseModules.Where(module => module != null).Select(module => module.Id).ToArray());

            var contributedModules = new List<ModuleDescriptor>();

            // 过滤 + 排序：先按 Order，再按 Id 兜底，保证多个扩展同序时结果仍然确定。
            var extensions = (catalog.BootstrapExtensions ?? new List<BootstrapExtensionDescriptor>())
                .Where(extension => extension != null && extension.Enabled)
                .OrderBy(extension => extension.Order)
                .ThenBy(extension => extension.Id, StringComparer.Ordinal)
                .ToArray();

            foreach (var descriptor in extensions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // nonPublic: true，与模块实例化保持一致，允许私有构造函数。
                var extension = Activator.CreateInstance(descriptor.ResolveType(), nonPublic: true) as IBootstrapExtension
                    ?? throw new InvalidOperationException($"Bootstrap extension '{descriptor.Id}' could not be created.");

                var contribution = await extension.PrepareAsync(context, cancellationToken);

                // 返回 null 说明扩展实现有问题，明确报错而不是当作「没追加」静默跳过。
                if (contribution == null)
                    throw new InvalidOperationException($"Bootstrap extension '{descriptor.Id}' returned no contribution.");
                contributedModules.AddRange(contribution.Modules);
            }

            // 基础模块在前、追加模块在后。顺序本身不影响结果（后面还要拓扑排序），
            // 但能让「重名模块」的报错更贴近直觉。
            var composedModules = baseModules.Concat(contributedModules).ToArray();

            // 合成后再统一校验一次：扩展可能引入重复 Id 或缺失依赖，必须在这里拦住，
            // 而不是等到内核启动到一半才崩。
            ModuleGraph.Validate(composedModules);
            return composedModules;
        }
    }
}
