#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 模块的序列化描述。Asset 里只存字符串类型名，不存类型引用，
    /// 这样包被裁掉或改名时得到的是可读的报错，而不是 Unity 序列化丢失。
    /// </summary>
    [Serializable]
    public sealed class ModuleDescriptor
    {
        /// <summary>模块唯一 Id，参与依赖解析与日志输出。</summary>
        public string Id = string.Empty;

        /// <summary>实现类型的全名（含命名空间）。</summary>
        public string TypeName = string.Empty;

        /// <summary>实现类型所在程序集名，与 <see cref="TypeName"/> 组合后交给 <see cref="Type.GetType(string, bool)"/>。</summary>
        public string AssemblyName = string.Empty;

        /// <summary>同层排序权重，越小越先初始化。</summary>
        public int InitializeOrder;

        /// <summary>依赖的模块 Id。缺失依赖会在图校验阶段直接报错，不会静默降级。</summary>
        public string[] Dependencies = Array.Empty<string>();

        /// <summary>
        /// 把字符串描述解析成可实例化的具体类型，并做三重校验：
        /// 类型存在、实现了 <see cref="IModule"/>、且不是抽象类。
        /// </summary>
        /// <returns>校验通过的具体模块类型。</returns>
        /// <exception cref="InvalidOperationException">类型未配置或校验不通过。</exception>
        public Type ResolveType()
        {
            // 空配置是常见的编辑器手误，先单独给出更明确的提示。
            if (string.IsNullOrWhiteSpace(TypeName) || string.IsNullOrWhiteSpace(AssemblyName))
                throw new InvalidOperationException($"Module '{Id}' has no serialized type.");

            // throwOnError: false —— 找不到时返回 null，由下面统一抛业务语义更清晰的异常。
            var type = Type.GetType($"{TypeName}, {AssemblyName}", throwOnError: false);

            // 抽象类型无法 Activator 实例化，也要在解析阶段就拦住。
            if (type == null || !typeof(IModule).IsAssignableFrom(type) || type.IsAbstract)
                throw new InvalidOperationException($"Module '{Id}' cannot resolve a concrete IModule type: {TypeName}, {AssemblyName}.");
            return type;
        }
    }

    /// <summary>
    /// 模块目录资产：一张「本项目要启动哪些模块」的清单。
    /// 内核只读这份清单，不扫描程序集，因此增删模块是显式的、可评审的。
    /// </summary>
    [CreateAssetMenu(menuName = "Common Frame/Module Catalog", fileName = "ModuleCatalog")]
    public sealed class ModuleCatalog : ScriptableObject
    {
        /// <summary>启动时要加载的模块列表，顺序无关（由拓扑排序决定实际顺序）。</summary>
        public List<ModuleDescriptor> Modules = new();

        /// <summary>启动期的扩展钩子，用于在标准流程外插入自定义步骤。</summary>
        public List<BootstrapExtensionDescriptor> BootstrapExtensions = new();
    }
}
