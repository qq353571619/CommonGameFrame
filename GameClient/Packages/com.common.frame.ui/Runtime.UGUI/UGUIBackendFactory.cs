#nullable enable

using Frame.Core;
using Frame.Resources;
using UnityEngine.Scripting;

namespace Frame.UI.UGUI
{
    /// <summary>
    /// UGUI 后端的工厂。由 <see cref="UIBackendRegistry"/> 通过特性扫描发现。
    /// </summary>
    /// <remarks>
    /// 这个类本身几乎没有逻辑，但它的存在是关键：注册表只认「带 <see cref="UIBackendFactoryAttribute"/> 的类型」，
    /// 没有它，UGUI 后端就不会出现在候选列表里，即使 <see cref="UGUIBackend"/> 就在同一个程序集里。
    ///
    /// <see cref="Preserve"/> 是必须的：整个类只有无参构造、没有任何静态引用，
    /// IL2CPP 的代码裁剪会认为它「从未被使用」而删掉，运行时就扫描不到这个工厂，
    /// 表现为「编辑器里正常、真机上后端找不到」。
    /// </remarks>
    [Preserve]
    [UIBackendFactory(UIBackendKind.UGUI)]
    public sealed class UGUIBackendFactory : IUIBackendFactory
    {
        /// <summary>
        /// 创建 UGUI 后端。
        /// </summary>
        /// <param name="resources">资源服务。</param>
        /// <param name="settings">后端配置。</param>
        /// <param name="services">服务解析器。UGUI 后端不需要额外服务，因此这里不使用。</param>
        /// <returns>新建的 UGUI 后端，所有权归调用方。</returns>
        /// <remarks>
        /// 参数 <paramref name="services"/> 未被使用是正常的：那是为需要依赖注入的后端（如 FairyGUI）准备的，
        /// 接口统一签名才能让注册表用一套代码创建任意后端。
        /// </remarks>
        public IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services)
            => new UGUIBackend(resources, settings);
    }
}
