#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;

namespace Frame.UI
{
    /// <summary>
    /// UI 后端抽象：把「实例化一个界面」与「具体用什么 UI 框架」解耦。
    /// </summary>
    /// <remarks>
    /// 整套 UI 框架只允许通过这五个能力操作渲染层，任何「取到原生控件再直接改」的代码都会把框架焊死在某一种后端上。
    /// 因此这里刻意只暴露最小集合：实例化、创建空宿主、查询默认层级、拿对象池根节点。
    /// 更细的操作（改颜色、设文本）都由具体后端的子类（<c>UGUIPanel</c> / <c>FGUIPanel</c>）在自己的类型里做，
    /// 让「跨后端」的代价限制在基类，而不是渗透到业务面板。
    ///
    /// 生命周期：由 <see cref="UIService"/> 决定是否拥有所有权（构造重载里的 <c>ownsBackend</c>）。
    /// 外部注入的后端不会被 UIService 释放，避免业务方共享一个后端时被 UI 服务提前销毁。
    /// </remarks>
    public interface IUIBackend : IDisposable
    {
        /// <summary>后端标识，参与缓存键计算，保证不同后端的实例不会互相命中。</summary>
        string Id { get; }

        /// <summary>未显式指定层级时，面板默认落在哪个层。</summary>
        string DefaultPanelLayer { get; }

        /// <summary>未显式指定层级时，控件（Widget）默认落在哪个层。</summary>
        string DefaultWidgetLayer { get; }

        /// <summary>对象池根节点，缓存实例空闲时挂到这里，使其脱离正常层级但仍被持有。</summary>
        IUIViewHost PoolRoot { get; }

        /// <summary>
        /// 按资源地址异步实例化一个视图宿主。
        /// </summary>
        /// <param name="address">资源地址，由具体后端的资源规范决定。</param>
        /// <param name="layerId">目标层级 Id，必须在后端配置里存在。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>持有实例所有权与宿主访问能力的租约；调用方负责释放。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放，或加载期间被释放。</exception>
        /// <exception cref="ArgumentException"><paramref name="layerId"/> 未在配置中定义。</exception>
        Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default);

        /// <summary>
        /// 创建一个空的宿主（不加载资源）。用于需要「先有容器、后填内容」的场景。
        /// </summary>
        /// <param name="name">宿主名称，会出现在层级/调试视图里。</param>
        /// <param name="layerId">目标层级 Id。</param>
        /// <returns>新建宿主的租约。</returns>
        IUIViewLease CreateHost(string name, string layerId);
    }

    /// <summary>
    /// 视图实例的「租约」：谁持有租约，谁负责这个实例的存亡。
    /// </summary>
    /// <remarks>
    /// 之所以用租约而不是直接返回宿主，是为了让所有权显式化：
    /// 缓存命中时实例来自池子，释放必须走 <c>Dispose</c> 交还给资源系统，而不是 <c>Destroy</c> 掉 ——
    /// 否则资源引用计数会被破坏。把「销毁/归还」的差异封在租约里，上层就不需要知道实例从哪来。
    /// 释放必须幂等：拖到下次使用才释放、或异常路径重复释放都很常见。
    /// </remarks>
    public interface IUIViewLease : IDisposable
    {
        /// <summary>实例的宿主视图，生命周期与租约绑定。</summary>
        IUIViewHost Host { get; }
    }

    /// <summary>
    /// 宿主视图抽象：对「一个可挂载的 UI 节点」做最小能力建模。
    /// </summary>
    /// <remarks>
    /// 这里的方法都刻意做成「立即生效、无返回值」的形式，因为 UGUI 与 FairyGUI 在
    /// 显隐、交互、排序上的语义差异很大（CanvasGroup 对比 GObject.touchable），
    /// 只有「最终状态」这个层面是两边都能对齐的。
    ///
    /// 注意 <see cref="SetActive"/> 与 <see cref="SetVisible"/> 是两个维度：
    /// 前者决定节点是否参与运行时（会影响动画与更新），后者只影响渲染与射线；
    /// 合并成一个会让「隐藏但保持更新」的界面无法实现。
    /// </remarks>
    public interface IUIViewHost
    {
        /// <summary>原生对象（UGUI 下是 GameObject，FairyGUI 下是 GComponent），供具体后端做类型转换。</summary>
        object Native { get; }

        /// <summary>宿主名称，可读写。UIWidgetService 会用名称作为「绑定已有宿主」时的缓存键。</summary>
        string Name { get; set; }

        /// <summary>
        /// 按相对路径查找子宿主。
        /// </summary>
        /// <param name="path">相对于当前宿主的子路径。</param>
        /// <returns>找到时返回新的宿主包装；未找到返回 null。</returns>
        /// <remarks>
        /// 返回的是「包装」而非原生对象，这样调用方拿到的宿主仍能通过 <see cref="SetLayer"/> 等操作参与层级管理。
        /// 找不到时返回 null 而不是抛异常，是为了让「可选子节点」的写法不必包 try。
        /// </remarks>
        IUIViewHost? FindChild(string path);

        /// <summary>
        /// 挂到父宿主下；传 null 表示从当前父节点摘下。
        /// </summary>
        /// <param name="parent">父宿主，可为 null。</param>
        /// <exception cref="InvalidOperationException">父宿主来自另一个 UI 后端。</exception>
        /// <remarks>跨后端挂载在两种实现里都不可能成立，因此显式拒绝而不是静默忽略。</remarks>
        void SetParent(IUIViewHost? parent);

        /// <summary>设置节点是否处于活动状态。会影响动画与逐帧更新，比 <see cref="SetVisible"/> 更重。</summary>
        /// <param name="active">是否活动。</param>
        void SetActive(bool active);

        /// <summary>设置节点是否可见。只影响渲染与射线命中，不中断更新。</summary>
        /// <param name="visible">是否可见。</param>
        void SetVisible(bool visible);

        /// <summary>设置节点是否响应交互。不可交互时通常会一并屏蔽射线，避免点穿到下层界面。</summary>
        /// <param name="interactable">是否可交互。</param>
        void SetInteractable(bool interactable);

        /// <summary>
        /// 把节点放到指定层级的指定排序位。
        /// </summary>
        /// <param name="layerId">层级 Id。</param>
        /// <param name="siblingOrder">层内排序位，数字越大越靠前。</param>
        /// <remarks>层级与排序位共同决定最终渲染顺序，这是 UI 叠放关系的唯一入口。</remarks>
        void SetLayer(string layerId, int siblingOrder);

        /// <summary>设置相对父节点的本地坐标（UI 坐标）。</summary>
        /// <param name="position">本地坐标。</param>
        void SetLocalPosition(Vector2 position);

        /// <summary>设置世界坐标。仅对世界空间 UI 有意义。</summary>
        /// <param name="position">世界坐标。</param>
        void SetWorldPosition(Vector3 position);

        /// <summary>
        /// 按屏幕坐标定位，常用于「跟随 3D 物体」的 HUD 控件。
        /// </summary>
        /// <param name="screenPosition">屏幕坐标。</param>
        /// <param name="camera">投影相机，可为 null（表示屏幕空间直接换算）。</param>
        /// <param name="offset">额外的像素偏移，用于让控件偏离锚点。</param>
        void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset);
    }

    /// <summary>
    /// 后端提供者：由业务项目实现，用于替换内置的工厂发现机制。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="IUIBackendFactory"/> 的区别在于「谁来选」：
    /// Factory 由框架扫描特性自动发现，适用于框架自带的 UGUI / FGUI 实现；
    /// Provider 由业务注册到服务容器，适用于项目自研后端，或需要在创建时做额外装配（例如注入自定义图集管理器）的场景。
    /// <see cref="UIModule"/> 会优先使用 Provider，找不到才回退到注册表。
    /// </remarks>
    public interface IUIBackendProvider
    {
        /// <summary>创建一个后端实例。</summary>
        /// <param name="resources">资源服务，后端用它加载界面资源。</param>
        /// <param name="settings">后端配置。</param>
        /// <returns>新建的后端，所有权归调用方。</returns>
        IUIBackend Create(IResourceService resources, UIBackendSettings settings);
    }

    /// <summary>
    /// 后端工厂：由框架按 <see cref="UIBackendFactoryAttribute"/> 自动发现并实例化。
    /// </summary>
    /// <remarks>
    /// 相比 <see cref="IUIBackendProvider"/> 多一个 <see cref="IServiceResolver"/> 参数，
    /// 因为有些后端自身需要别的服务（例如 FairyGUI 后端要一个包提供者）。
    /// 工厂实例由注册表通过无参构造创建，因此实现类必须有无参构造函数（可以是私有的）。
    /// </remarks>
    public interface IUIBackendFactory
    {
        /// <summary>创建一个后端实例。</summary>
        /// <param name="resources">资源服务。</param>
        /// <param name="settings">后端配置。</param>
        /// <param name="services">服务解析器，供后端解析自身依赖。</param>
        /// <returns>新建的后端，所有权归调用方。</returns>
        IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services);
    }
}
