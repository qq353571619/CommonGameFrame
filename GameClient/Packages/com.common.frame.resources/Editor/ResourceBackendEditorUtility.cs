#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Frame.Resources.Editor
{
    /// <summary>
    /// 后端编辑器钩子：把「准备工程配置」「检查配置」「构建资源」三件事交给各后端自己实现。
    /// </summary>
    /// <remarks>
    /// 之所以做成接口 + 反射发现：本包同时支持 Addressables 与 YooAsset，
    /// 但两者不可能同时被安装。若在这一层直接引用两者的编辑器 API，缺包时整个程序集编译失败，
    /// 编辑器窗口也就打不开了。用接口 + 按需反射，缺哪个后端就只是没有对应实现而已。
    /// </remarks>
    public interface IResourceBackendEditorHook
    {
        /// <summary>钩子所属的后端。</summary>
        ResourceBackend Backend { get; }
        /// <summary>
        /// 把工程配置调整到「可构建」的状态（开启必要开关、补齐分组等）。必须幂等。
        /// </summary>
        /// <remarks>窗口的「安装/选择」流程、编译后的自动初始化、以及构建前都会调用它。</remarks>
        void Prepare();
        /// <summary>检查当前工程配置，把问题写进两个列表。</summary>
        /// <param name="errors">阻断性问题，存在时不应构建。</param>
        /// <param name="warnings">提示性问题，可以继续但可能得到不完整的结果。</param>
        /// <remarks>用列表收集而不是抛异常：一次检查要尽可能把所有问题都报出来，而不是修一个报一个。</remarks>
        void Validate(List<string> errors, List<string> warnings);
        /// <summary>执行资源构建，并产出可发布的版本清单。</summary>
        /// <param name="context">构建上下文（后端、包名、目标平台、版本三元组、输出目录）。</param>
        /// <returns>构建结果，含远端目录与清单路径。</returns>
        /// <remarks>实现方负责把中间产物清理干净，不要把构建垃圾留在输出目录里。</remarks>
        ResourceUpdateBuildResult Build(ResourceUpdateBuildContext context);
    }

    /// <summary>
    /// 资源后端配置资产的读写工具。
    /// </summary>
    /// <remarks>
    /// 编辑器侧直接按固定路径读写资产，而不是走 <c>Resources.Load</c>：
    /// 编辑器里资产可能尚未被导入到 Resources，用 AssetDatabase 才可靠。
    /// 路径必须与运行时 <see cref="ResourceProviderConfig.ResourcePath"/> 对应，
    /// 否则编辑器里配好了、运行时却读不到。
    /// </remarks>
    public static class ResourceProviderConfigUtility
    {
        /// <summary>配置资产所在目录。运行时通过 <c>Resources.Load</c> 读取，因此必须在 Resources 下。</summary>
        public const string ConfigDirectory = "Assets/_Project/Resources";
        /// <summary>配置资产的完整路径。</summary>
        public const string ConfigPath = ConfigDirectory + "/ResourceProviderConfig.asset";

        /// <summary>
        /// 取得配置资产，不存在则创建。
        /// </summary>
        /// <returns>配置资产。</returns>
        /// <remarks>
        /// 编辑器窗口与构建流程都需要「一定拿得到配置」，因此这里会自动创建，
        /// 而不是像 <see cref="LoadConfig"/> 那样允许返回 null。
        /// 先建目录再加载：<c>AssetDatabase.CreateAsset</c> 不会自动建父目录。
        /// </remarks>
        public static ResourceProviderConfig EnsureConfig()
        {
            // 目录可能不存在（新工程首次打开窗口），必须先建。
            Directory.CreateDirectory(ConfigDirectory);
            var config = AssetDatabase.LoadAssetAtPath<ResourceProviderConfig>(ConfigPath);
            if (config != null)
                return config;

            // 用 CreateInstance + CreateAsset 而不是 new：ScriptableObject 必须落成资产才能被序列化保存。
            config = ScriptableObject.CreateInstance<ResourceProviderConfig>();
            AssetDatabase.CreateAsset(config, ConfigPath);
            AssetDatabase.SaveAssets();
            return config;
        }

        /// <summary>读取配置资产，不存在时返回 null（不创建）。</summary>
        /// <returns>配置资产或 null。</returns>
        /// <remarks>只读场景（例如构建前校验）不应产生副作用，因此与 <see cref="EnsureConfig"/> 分开。</remarks>
        public static ResourceProviderConfig? LoadConfig()
            => AssetDatabase.LoadAssetAtPath<ResourceProviderConfig>(ConfigPath);
    }

    /// <summary>后端编辑器钩子的发现工具。</summary>
    /// <remarks>用 <see cref="TypeCache"/> 而不是遍历所有程序集：它是编辑器内置的索引，查询快得多。</remarks>
    public static class ResourceBackendEditorUtility
    {
        /// <summary>
        /// 找到指定后端的钩子实现。
        /// </summary>
        /// <param name="backend">目标后端。</param>
        /// <returns>钩子实例；未安装对应包时返回 null。</returns>
        /// <exception cref="InvalidOperationException">同一后端存在多个实现时抛出。</exception>
        /// <remarks>
        /// 过滤掉抽象类与开放泛型类型：它们无法实例化，出现在结果里只会让下面的 CreateInstance 抛异常。
        /// 多个实现直接失败而不是取第一个：静默选择会让「实际生效的是哪个」取决于类型枚举顺序。
        /// </remarks>
        public static IResourceBackendEditorHook? FindHook(ResourceBackend backend)
        {
            var types = TypeCache.GetTypesDerivedFrom<IResourceBackendEditorHook>()
                // 抽象类与含未绑定泛型参数的类型无法实例化，先排除。
                .Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
                .ToArray();
            IResourceBackendEditorHook? match = null;
            foreach (var type in types)
            {
                // nonPublic: true 允许钩子使用私有构造函数。
                var hook = (IResourceBackendEditorHook)Activator.CreateInstance(type, nonPublic: true)!;
                if (hook.Backend != backend)
                    continue;
                // 第二个匹配即视为配置错误：同一后端不该有两套钩子。
                if (match != null)
                    throw new InvalidOperationException($"Multiple editor hooks were found for resource backend '{backend}'.");
                match = hook;
            }
            return match;
        }

        /// <summary>
        /// 取得当前配置所选后端的钩子；未配置时按 Addressables 优先挑选。
        /// </summary>
        /// <returns>可用的钩子。</returns>
        /// <exception cref="InvalidOperationException">对应后端未安装或尚未编译完成时抛出。</exception>
        /// <remarks>
        /// 「未配置时优先 Addressables」与运行时 <see cref="ResourceProviderRegistry.CreateDefault"/> 的
        /// 选择顺序保持一致，避免编辑器与运行时的默认后端不一致。
        /// </remarks>
        public static IResourceBackendEditorHook GetSelectedHook()
        {
            var config = ResourceProviderConfigUtility.LoadConfig();
            var backend = config?.Backend;
            // 无配置时按可用性挑选，顺序必须与运行时一致。
            if (backend == null)
                backend = FindHook(ResourceBackend.Addressables) != null
                    ? ResourceBackend.Addressables
                    : ResourceBackend.YooAsset;
            // 找不到钩子说明对应 UPM 包没装或还没编译完，给出可操作的提示。
            // 注意这里用 backend 的可空值格式化：null 时输出空字符串，不会抛异常。
            return FindHook(backend.Value) ?? throw new InvalidOperationException(
                $"Resource backend '{backend}' is not ready. Open Common Frame > Resources, install the backend and wait for compilation.");
        }
    }
}
