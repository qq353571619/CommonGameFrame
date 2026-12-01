#nullable enable

using System;
using UnityEngine;

namespace Frame.Resources
{
    /// <summary>
    /// 资源后端类型。数值会被序列化进 ScriptableObject 资产，因此<b>不能重排或删除已有项</b>，
    /// 否则已提交的配置会指向错误的后端。新增后端只能追加。
    /// </summary>
    public enum ResourceBackend
    {
        /// <summary>Unity Addressables。功能完整、支持远程目录，代价是首次构建慢、包体较大。</summary>
        Addressables,
        /// <summary>YooAsset。国内项目常用，构建产物更可控，但需要额外的编辑器扩展。</summary>
        YooAsset
    }

    /// <summary>
    /// 资源模块的运行时配置，通过 <c>Resources.Load</c> 在启动时读取。
    /// </summary>
    /// <remarks>
    /// 之所以放在 <c>Resources</c> 目录而不是走资源系统自己加载，是为了打破先有鸡还是先有蛋的问题：
    /// 配置本身必须在资源系统初始化之前就能读到，而 <c>Resources</c> 是 Unity 唯一不依赖任何后端的加载方式。
    /// 这也意味着该资产会被无条件打进包体，必须保持极小，不要塞入资源列表之类的大数据。
    /// 读取失败（返回 null）是合法状态，此时走注册表的默认后端选择逻辑。
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/Resource Provider Config", fileName = "ResourceProviderConfig")]
    public sealed class ResourceProviderConfig : ScriptableObject
    {
        /// <summary><c>Resources.Load</c> 使用的路径，不含扩展名。与 <see cref="Load"/> 必须保持一致。</summary>
        public const string ResourcePath = "ResourceProviderConfig";
        /// <summary>未指定包名时使用的默认资源包名。</summary>
        public const string DefaultPackageName = "DefaultPackage";

        /// <summary>运行时实际使用的后端。切换后端需要重新构建资源，磁盘上的旧产物不会自动迁移。</summary>
        public ResourceBackend Backend = ResourceBackend.Addressables;
        /// <summary>资源包名。需满足状态存储的命名校验，否则启动时会在建目录阶段失败。</summary>
        public string PackageName = DefaultPackageName;
        /// <summary>热更配置的序列化字段。用私有字段是为了让属性能做 null 保护。</summary>
        [SerializeField] private ResourceUpdateConfig _update = new();
        /// <summary>
        /// 热更配置。setter 拒绝 null，因为下游 <see cref="ResourceUpdateService"/> 会直接解引用该对象。
        /// </summary>
        /// <exception cref="ArgumentNullException">赋值为 null 时抛出，且不会破坏原有配置。</exception>
        public ResourceUpdateConfig Update
        {
            get => _update;
            set => _update = value ?? throw new ArgumentNullException(nameof(value));
        }

        /// <summary>
        /// 从 <c>Resources</c> 读取配置。文件缺失时返回 null 而不是抛异常：
        /// 一个还没配过资源模块的项目应当能正常启动并走默认后端。
        /// </summary>
        /// <returns>配置实例；未找到时为 null。</returns>
        public static ResourceProviderConfig? Load()
            => UnityEngine.Resources.Load<ResourceProviderConfig>(ResourcePath);
    }
}
