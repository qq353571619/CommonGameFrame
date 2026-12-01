#nullable enable

using System;

namespace Frame.Core
{
    /// <summary>
    /// 热更包清单。由构建流程生成、随包分发，是运行期判断「这个包能不能用」的唯一依据。
    /// </summary>
    /// <remarks>
    /// 字段全部用普通公共字段而非属性，是为了统一走 Unity 的 JsonUtility / 自定义序列化，
    /// 属性在部分序列化器下不生效。
    /// </remarks>
    [Serializable]
    public sealed class HotUpdateManifest
    {
        /// <summary>清单结构版本。将来字段有破坏性变更时用它做兼容分支。</summary>
        public int SchemaVersion = 1;

        /// <summary>语义化版本号，展示与比较都基于它。</summary>
        public string Version = string.Empty;

        /// <summary>构建号。同版本号下的递增序号，用于「同版本重发」场景。</summary>
        public int BuildNumber;

        /// <summary>目标平台标识，避免把 Android 的包装到 iOS 上。</summary>
        public string Target = string.Empty;

        /// <summary>代码包逻辑名称，与运行时配置的包名必须一致。</summary>
        public string CodePackageName = string.Empty;

        /// <summary>清单里记录的策略名，用于核对运行时配置是否与打包时一致。</summary>
        public string FailurePolicy = string.Empty;

        /// <summary>可加载的业务程序集列表。</summary>
        public HotUpdateAssemblyManifest[] Assemblies = Array.Empty<HotUpdateAssemblyManifest>();

        /// <summary>补充元数据程序集列表。HybridCLR 泛型实例化需要它，必须与业务程序集一起加载。</summary>
        public HotUpdateMetadataManifest[] Metadata = Array.Empty<HotUpdateMetadataManifest>();
    }

    /// <summary>单个热更程序集的描述。</summary>
    [Serializable]
    public sealed class HotUpdateAssemblyManifest
    {
        /// <summary>程序集逻辑名（不含扩展名），用于加载与依赖匹配。</summary>
        public string AssemblyName = string.Empty;

        /// <summary>包内相对文件名。</summary>
        public string FileName = string.Empty;

        /// <summary>文件内容的 SHA-256，加载前用于完整性校验。</summary>
        public string Sha256 = string.Empty;

        /// <summary>依赖的其他热更程序集名，加载时用于确定顺序。</summary>
        public string[] Dependencies = Array.Empty<string>();

        /// <summary>本程序集向内核注册的模块。热更可以动态增删模块就靠这里。</summary>
        public ModuleDescriptor[] Modules = Array.Empty<ModuleDescriptor>();
    }

    /// <summary>补充元数据程序集的描述。结构比业务程序集简单：不需要依赖与模块声明。</summary>
    [Serializable]
    public sealed class HotUpdateMetadataManifest
    {
        /// <summary>程序集逻辑名。</summary>
        public string AssemblyName = string.Empty;

        /// <summary>包内相对文件名。</summary>
        public string FileName = string.Empty;

        /// <summary>文件内容的 SHA-256。</summary>
        public string Sha256 = string.Empty;
    }
}
