#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Frame.Core;
using Frame.Editor.HotUpdate;
using UnityEditor;
using UnityEngine;

namespace Frame.Editor
{
    /// <summary>
    /// 模块目录工厂。负责「按约定自动发现模块」并生成/维护 <see cref="ModuleCatalog"/> 资产。
    /// </summary>
    /// <remarks>
    /// 核心取舍是<b>发现靠约定、配置靠资产</b>：类只要实现 <see cref="IModule"/> 且位于 AOT 程序集，
    /// 就会被扫描出来；但最终哪些真正启用由目录资产里的列表决定，不由自动发现决定。
    /// 这样新增模块时不必改代码清单，而删除/禁用模块也不需要动源码——
    /// 只改一份可版本管理的资产即可，评审时 diff 也清晰。
    /// <para>
    /// 发现结果必须<b>排序</b>：<see cref="TypeCache"/> 的返回顺序不作保证，
    /// 不排序会让每次生成的目录资产顺序抖动，产生无意义的版本差异。
    /// 这里统一按 <c>FullName</c> 的序数序排列，保证结果可复现。
    /// </para>
    /// <para>
    /// 三类发现彼此互斥：AOT 模块、热更模块、Bootstrap 扩展。
    /// 互斥判定依赖热更配置里的程序集白名单，因此热更配置会反向影响 AOT 目录的发现结果，
    /// 修改热更程序集清单后必须重新生成模块目录。
    /// </para>
    /// </remarks>
    public static class ModuleCatalogFactory
    {
        /// <summary>配置资产目录（相对工程根）。模块目录、热更配置、构建配置都放在这里。</summary>
        public const string ConfigDirectory = "Assets/_Project/Config";

        /// <summary>模块目录资产的固定路径。</summary>
        public const string CatalogPath = ConfigDirectory + "/ModuleCatalog.asset";

        /// <summary>
        /// 确保模块目录资产存在；不存在则自动发现并创建。
        /// </summary>
        /// <returns>始终返回一个可用的目录资产。</returns>
        /// <remarks>
        /// 只在「不存在」时自动发现。「已存在」时直接返回原样资产，
        /// 即使发现了新的模块类也不会自动加进去——这是刻意的：
        /// 新模块默认不启用，必须经人工在 <see cref="ModuleCatalogWindow"/> 里勾选，
        /// 避免「写了个类就被悄悄塞进启动流程」。
        /// </remarks>
        public static ModuleCatalog EnsureCatalog()
        {
            // 目录不存在时 CreateAsset 会失败，必须先建。
            Directory.CreateDirectory(ConfigDirectory);
            var catalog = AssetDatabase.LoadAssetAtPath<ModuleCatalog>(CatalogPath);
            if (catalog != null)
                return catalog;
            catalog = ScriptableObject.CreateInstance<ModuleCatalog>();
            // 首次创建时把当前发现到的全部模块作为初始集合，省去逐个勾选。
            catalog.Modules = DiscoverModules().Select(CreateDescriptor).ToList();
            AssetDatabase.CreateAsset(catalog, CatalogPath);
            AssetDatabase.SaveAssets();
            return catalog;
        }

        /// <summary>发现所有应归属于 AOT 目录的模块类型。</summary>
        /// <returns>按类型全名排序的模块类型列表。</returns>
        /// <remarks>
        /// 必须排除热更程序集里的模块：它们的类型在 Player 启动时并不存在
        /// （要等热更包加载），若写进 AOT 目录，内核启动第一步就会抛
        /// <see cref="TypeLoadException"/>。
        /// </remarks>
        public static IReadOnlyList<Type> DiscoverModules()
            => TypeCache.GetTypesDerivedFrom<IModule>()
                .Where(IsDiscoverableModule)
                .Where(type => !GetHotUpdateAssemblyNames().Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();

        /// <summary>发现所有归属于热更程序集的模块类型。</summary>
        /// <returns>按类型全名排序的模块类型列表。</returns>
        /// <remarks>
        /// 结果用于在编辑器里勾选「哪些热更模块要注册」，
        /// 勾选结果最终写入 <see cref="HotUpdateProfile.Assemblies"/> 各自的 Modules 列表。
        /// </remarks>
        public static IReadOnlyList<Type> DiscoverHotUpdateModules()
        {
            var assemblyNames = GetHotUpdateAssemblyNames();
            return TypeCache.GetTypesDerivedFrom<IModule>()
                .Where(IsDiscoverableModule)
                .Where(type => assemblyNames.Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>发现所有 Bootstrap 扩展类型。</summary>
        /// <returns>按类型全名排序的扩展类型列表。</returns>
        /// <remarks>
        /// Bootstrap 扩展在内核启动<b>之前</b>运行，用于在装配阶段补充模块描述
        /// （例如根据远端配置决定加载哪些模块）。因此它必须位于 AOT 程序集：
        /// 那时热更包还没加载，热更程序集里的类型根本无法实例化。
        /// <para>
        /// 这里额外排除测试程序集，与模块发现的规则保持一致。
        /// </para>
        /// </remarks>
        public static IReadOnlyList<Type> DiscoverBootstrapExtensions()
        {
            var assemblyNames = GetHotUpdateAssemblyNames();
            return TypeCache.GetTypesDerivedFrom<IBootstrapExtension>()
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .Where(type => !IsTestAssembly(type.Assembly.GetName().Name!))
                .Where(type => !assemblyNames.Contains(type.Assembly.GetName().Name!))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToArray();
        }

        /// <summary>
        /// 为 Bootstrap 扩展类型生成描述符。
        /// </summary>
        /// <param name="type">扩展类型。</param>
        /// <returns>描述符，含 Id、类型全名与所在程序集名。</returns>
        /// <exception cref="ArgumentException">类型未实现 <see cref="IBootstrapExtension"/>。</exception>
        /// <remarks>
        /// 描述符只存 <b>类型全名 + 程序集名</b> 而不是类型引用：
        /// 序列化类型引用在程序集重命名/移动后会变成丢失引用（Missing Script），
        /// 而字符串在运行期可以给出明确的「找不到类型」错误。
        /// <para>
        /// 这里会实例化一次扩展只为读取其 <c>Id</c>。扩展的构造函数因此必须无副作用、
        /// 无外部依赖——这是接口约定的一部分。
        /// </para>
        /// </remarks>
        public static BootstrapExtensionDescriptor CreateBootstrapExtensionDescriptor(Type type)
        {
            if (!typeof(IBootstrapExtension).IsAssignableFrom(type))
                throw new ArgumentException($"Type '{type}' is not an IBootstrapExtension.", nameof(type));
            var extension = (IBootstrapExtension)Activator.CreateInstance(type, nonPublic: true)!;
            return new BootstrapExtensionDescriptor
            {
                Id = extension.Id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!
            };
        }

        /// <summary>判断某个类型是否是可被发现的模块。</summary>
        /// <param name="type">待判断的类型。</param>
        /// <returns>可发现返回 <c>true</c>。</returns>
        /// <remarks>
        /// 排除抽象类与开放泛型（无法实例化）、<see cref="ModuleBase"/> 自身
        /// （它是基类，<see cref="IModule"/> 反射会把它也算进来）、以及测试程序集。
        /// </remarks>
        private static bool IsDiscoverableModule(Type type)
            => !type.IsAbstract && !type.ContainsGenericParameters && type != typeof(ModuleBase) && !IsTestAssembly(type.Assembly.GetName().Name!);

        /// <summary>按「点分段」判断程序集是否属于测试程序集。</summary>
        /// <param name="assemblyName">程序集名。</param>
        /// <returns>属于测试程序集返回 <c>true</c>。</returns>
        /// <remarks>
        /// 按段全等而不是子串匹配，避免把 <c>MyGame.Contest</c> 之类误判为测试程序集。
        /// </remarks>
        private static bool IsTestAssembly(string assemblyName)
            => assemblyName.Split('.').Any(part => part == "Test" || part == "Tests");

        /// <summary>读取热更配置里的程序集白名单。</summary>
        /// <returns>程序集名集合（大小写不敏感）。</returns>
        /// <remarks>
        /// 直接读资产而不走 <see cref="HotUpdateProfileFactory.Load"/>：
        /// 发现逻辑不应有「顺手创建配置文件」的副作用，否则每次刷新窗口都会写盘。
        /// 配置不存在时返回空集合，等价于「没有热更程序集」，全部模块都算 AOT。
        /// <para>
        /// 这里<b>不</b>区分 <see cref="HotUpdateAssemblyDefinition.Enabled"/>：
        /// 一个程序集只要被声明为热更，它的模块就不该出现在 AOT 目录里，
        /// 哪怕本次构建禁用了热更——否则切换开关时目录会来回变动，容易漏掉同步。
        /// </para>
        /// </remarks>
        private static HashSet<string> GetHotUpdateAssemblyNames()
        {
            var profile = AssetDatabase.LoadAssetAtPath<HotUpdateProfile>(HotUpdateProfileFactory.ProfilePath);
            return new HashSet<string>(
                (profile?.Assemblies ?? new List<HotUpdateAssemblyDefinition>())
                    .Where(assembly => assembly != null && !string.IsNullOrWhiteSpace(assembly.AssemblyName))
                    .Select(assembly => assembly.AssemblyName.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 为模块类型生成描述符。
        /// </summary>
        /// <param name="type">模块类型。</param>
        /// <returns>描述符，含 Id、类型全名、程序集名、初始化顺序与依赖列表。</returns>
        /// <exception cref="ArgumentException">类型未实现 <see cref="IModule"/>。</exception>
        /// <remarks>
        /// 与扩展描述符同理，存字符串而非类型引用。
        /// <para>
        /// <see cref="ModuleDescriptor.Dependencies"/> 用 <c>ToArray()</c> 复制一份：
        /// 模块实例每次都是新建的，但 <c>Dependencies</c> 可能返回共享的静态集合，
        /// 直接持有会让描述符与模块产生意外耦合。
        /// </para>
        /// </remarks>
        public static ModuleDescriptor CreateDescriptor(Type type)
        {
            if (!typeof(IModule).IsAssignableFrom(type))
                throw new ArgumentException($"Type '{type}' is not an IModule.", nameof(type));
            var module = (IModule)Activator.CreateInstance(type, nonPublic: true)!;
            return new ModuleDescriptor
            {
                // Id 是模块在内核里的唯一键，也是依赖声明的目标，必须来自模块自身而非类型名。
                Id = module.Id,
                TypeName = type.FullName!,
                AssemblyName = type.Assembly.GetName().Name!,
                InitializeOrder = module.InitializeOrder,
                Dependencies = module.Dependencies.ToArray()
            };
        }
    }
}
