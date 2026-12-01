// 整个文件被条件编译包住：没有安装 FairyGUI SDK 的工程里它根本不参与编译，
// 因此核心包不会因为「找不到 FairyGUI 类型」而整体编译失败。
// 这也是 UIBackendRegistry 用运行时扫描而不是静态注册表的原因 —— 少一个后端只是少一个候选。
#if FAIRYGUI_SDK
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FairyGUI;
using Frame.Core;
using Frame.Resources;
using UnityEngine;
using UnityEngine.Scripting;

namespace Frame.UI.FGUI
{
    /// <summary>
    /// FairyGUI 资源提供者：由业务项目实现，负责「按地址加载一个 GObject」与「归还它」。
    /// </summary>
    /// <remarks>
    /// 为什么框架不自己加载 FairyGUI 包：加载一个 FGUI 资源需要知道包名、包描述文件的放置位置、
    /// 图集与二进制资源的加载方式，这些在每个项目里都不一样（有的用 AssetBundle，有的用 Addressables，
    /// 有的直接放在 Resources 里）。框架若把这些写死，就只能服务于一种工程布局。
    ///
    /// 把这层抽象出来之后，后端只负责「层级、排序、宿主包装」这些与加载方式无关的事，
    /// 而项目只需实现两个方法就能接入自己的资源管线。
    /// </remarks>
    public interface IFGUIPackageProvider
    {
        /// <summary>
        /// 按地址加载一个 GObject。
        /// </summary>
        /// <param name="address">资源地址，格式由项目自行约定（通常包含包名与组件名）。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>加载出的 GObject，所有权交给调用方（由租约负责归还）。</returns>
        Task<GObject> LoadAsync(string address, CancellationToken cancellationToken = default);

        /// <summary>
        /// 归还一个此前加载的 GObject。
        /// </summary>
        /// <param name="view">要归还的对象。</param>
        /// <remarks>
        /// 必须与 <see cref="LoadAsync"/> 成对实现：FairyGUI 的包有引用计数，
        /// 只加载不归还会让整个包的资源常驻内存，即便界面上早已看不到它。
        /// </remarks>
        void Release(GObject view);
    }

    /// <summary>
    /// FairyGUI 后端的工厂。
    /// </summary>
    /// <remarks>
    /// 与 UGUI 工厂的关键差别：它必须先拿到 <see cref="IFGUIPackageProvider"/> 才能创建后端。
    /// 这里用 <see cref="IServiceResolver"/> 主动解析，而不是把 provider 作为参数传下去 ——
    /// 因为工厂是由注册表统一创建的，签名里只能有通用参数。
    ///
    /// 解析失败时的报错必须说清「缺什么」，否则用户只会看到「FairyGUI 后端创建失败」，
    /// 而真正的原因是忘记注册 provider。
    ///
    /// <see cref="Preserve"/> 同样是为了对抗 IL2CPP 裁剪：这个类只有无参构造，没有任何静态引用。
    /// </remarks>
    [Preserve]
    [UIBackendFactory(UIBackendKind.FGUI)]
    public sealed class FGUIBackendFactory : IUIBackendFactory
    {
        /// <summary>
        /// 创建 FairyGUI 后端。
        /// </summary>
        /// <param name="resources">资源服务。FairyGUI 路径下不使用（仍由 <see cref="IFGUIPackageProvider"/> 负责加载）。</param>
        /// <param name="settings">后端配置。</param>
        /// <param name="services">服务解析器，用于解析 <see cref="IFGUIPackageProvider"/>。</param>
        /// <returns>新建的后端，所有权归调用方。</returns>
        /// <exception cref="InvalidOperationException">未注册 <see cref="IFGUIPackageProvider"/>。</exception>
        public IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services)
        {
            if (!services.TryResolve<IFGUIPackageProvider>(out var provider))
                throw new InvalidOperationException("FairyGUI is selected, but no IFGUIPackageProvider is registered.");
            return new FGUIBackend(settings, provider);
        }
    }

    /// <summary>
    /// 基于 FairyGUI 的后端实现。
    /// </summary>
    /// <remarks>
    /// 与 UGUI 后端最大的不同：FairyGUI 没有「Canvas 分层」的概念，所有内容都挂在全局的
    /// <c>GRoot</c> 之下，靠每个 <c>GComponent</c> 的 <c>sortingOrder</c> 决定前后。
    /// 因此「层」在这里退化成一个纯粹的排序偏移量，换层的实现就是「重新挂到根下并改排序号」。
    ///
    /// 层级结构：<c>GRoot</c> → <c>[Frame.UI]</c>（由本后端创建）→ 界面与 <c>[UI.Pool]</c>。
    /// 自己再套一层而不是直接挂到 GRoot 下，是为了把所有框架 UI 收在一处：
    /// 项目自己也可能往 GRoot 里加东西，混在一起时调整整体排序会非常麻烦。
    ///
    /// 生命周期：构造时就 <c>GRoot.inst.AddChild</c>，因此 <c>GRoot</c> 必须已经初始化
    /// （FairyGUI 的 Stage 未创建时 <c>GRoot.inst</c> 会抛异常）。也就是说本后端只能在游戏启动后创建。
    /// </remarks>
    public sealed class FGUIBackend : IUIBackend
    {
        /// <summary>后端配置。</summary>
        private readonly UIBackendSettings _settings;

        /// <summary>资源提供者。</summary>
        private readonly IFGUIPackageProvider _provider;

        /// <summary>层名 → 排序偏移量。运行期只读。</summary>
        private readonly Dictionary<string, int> _layerOrders;

        /// <summary>框架 UI 的根容器。</summary>
        private readonly GComponent _root = new();

        /// <summary>对象池容器。作为根的子节点，随根一起释放。</summary>
        private readonly GComponent _pool = new();

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>
        /// 创建后端并搭建根容器。
        /// </summary>
        /// <param name="settings">后端配置，不可为 null。</param>
        /// <param name="provider">资源提供者，不可为 null。</param>
        /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
        /// <exception cref="ArgumentException">配置不合法。</exception>
        /// <remarks>
        /// 只把 <c>Layers</c> 的排序号抽成字典，不保留渲染模式：FairyGUI 没有 ScreenOverlay / WorldSpace 的区别，
        /// 世界空间显示需要项目自己提供容器渲染器（因此 <see cref="FGUIViewHost.SetWorldPosition"/> 直接拒绝）。
        ///
        /// <c>_pool.sortingOrder = 0</c> 是相对根容器的偏移，池里的东西本来就不显示，这里只是让它别意外盖住界面。
        /// </remarks>
        public FGUIBackend(UIBackendSettings settings, IFGUIPackageProvider provider)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _settings.Validate();
            _layerOrders = settings.Layers.ToDictionary(layer => layer.Id, layer => layer.SortingOrder);

            _root.name = "[Frame.UI]";
            _pool.name = "[UI.Pool]";
            GRoot.inst.AddChild(_root);
            _root.AddChild(_pool);
            _root.sortingOrder = _settings.BaseSortingOrder;
            _pool.sortingOrder = 0;
            PoolRoot = new FGUIViewHost(this, _pool);
        }

        /// <summary>后端标识，参与缓存键计算。</summary>
        public string Id => "FGUI";

        /// <summary>默认面板层。</summary>
        public string DefaultPanelLayer => _settings.DefaultPanelLayer;

        /// <summary>默认控件层。</summary>
        public string DefaultWidgetLayer => _settings.DefaultWidgetLayer;

        /// <summary>对象池根节点。构造时即建好，FairyGUI 下创建 GComponent 的成本可以接受。</summary>
        public IUIViewHost PoolRoot { get; }

        /// <summary>
        /// 加载一个界面并包装成租约。
        /// </summary>
        /// <param name="address">资源地址。</param>
        /// <param name="layerId">目标层级。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已隐藏的租约；由调用方负责激活与释放。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放（含加载期间被释放）。</exception>
        /// <exception cref="InvalidOperationException">加载结果不是 GComponent。</exception>
        /// <remarks>
        /// 必须是 <c>GComponent</c> 而不是任意 <c>GObject</c>：只有组件才能容纳子节点、参与层级管理，
        /// 一个纯图片或文本无法作为界面宿主。类型不对时先 <see cref="_provider.Release"/> 再抛异常，
        /// 保证加载出来的对象不会因为类型不符而遗失引用、永久占着包的引用计数。
        /// </remarks>
        public async Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var view = await _provider.LoadAsync(address, cancellationToken);

            // 加载期间后端可能已被释放，此时必须把对象还回去再报错。
            if (_disposed)
            {
                _provider.Release(view);
                throw new ObjectDisposedException(nameof(FGUIBackend));
            }

            if (view is not GComponent component)
            {
                _provider.Release(view);
                throw new InvalidOperationException($"FairyGUI resource '{address}' did not produce a GComponent.");
            }

            var host = new FGUIViewHost(this, component);
            try
            {
                SetHostLayer(host, layerId, 0);

                // 先隐藏：从加载完成到入栈激活之间还有构造面板、执行 OnCreate 等步骤，
                // 若此刻可见，界面会先在最初始的位置闪一帧。
                component.visible = false;

                // providerOwned: true —— 这个对象来自包，必须由 provider 归还而不是直接 Dispose。
                return new FGUIViewLease(host, _provider, providerOwned: true);
            }
            catch
            {
                // 走 provider 归还而不是 component.Dispose()：后者会绕过包的引用计数。
                _provider.Release(component);
                throw;
            }
        }

        /// <summary>
        /// 创建一个空的 GComponent 作为宿主。
        /// </summary>
        /// <param name="name">宿主名称。</param>
        /// <param name="layerId">目标层级。</param>
        /// <returns>已隐藏的租约。</returns>
        /// <exception cref="ObjectDisposedException">后端已释放。</exception>
        /// <remarks>
        /// <c>providerOwned: false</c>：这个组件是现场 new 出来的，与任何包无关，
        /// 释放时应该直接 <c>Dispose</c>，交给 provider 归还反而会破坏它自己的包管理逻辑。
        /// </remarks>
        public IUIViewLease CreateHost(string name, string layerId)
        {
            ThrowIfDisposed();
            var component = new GComponent
            {
                name = name
            };
            var host = new FGUIViewHost(this, component);
            try
            {
                SetHostLayer(host, layerId, 0);
                component.visible = false;
                return new FGUIViewLease(host, _provider, providerOwned: false);
            }
            catch
            {
                component.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 把宿主挂到根容器下并计算排序号。
        /// </summary>
        /// <param name="host">目标宿主。</param>
        /// <param name="layerId">层级 Id。</param>
        /// <param name="siblingOrder">层内排序位。</param>
        /// <exception cref="ObjectDisposedException">后端已释放。</exception>
        /// <exception cref="ArgumentException">层级未配置。</exception>
        /// <remarks>
        /// 先 <c>RemoveFromParent</c> 再 <c>AddChild</c>：FairyGUI 的 <c>AddChild</c> 不会自动把节点从原父节点上摘下来，
        /// 直接调用会让同一个显示对象同时存在于两个父节点下，表现为「界面出现在两个位置」或渲染异常。
        ///
        /// 排序号 = 基准 + 层偏移 + 层内序位，与 UGUI 后端的算法完全一致 ——
        /// 这样同一套配置在两个后端上能得到相同的叠放关系，切换后端时不必重排版。
        /// </remarks>
        internal void SetHostLayer(FGUIViewHost host, string layerId, int siblingOrder)
        {
            ThrowIfDisposed();
            if (!_layerOrders.ContainsKey(layerId))
                throw new ArgumentException($"UI layer '{layerId}' is not configured.", nameof(layerId));
            host.Component.RemoveFromParent();
            _root.AddChild(host.Component);
            host.Component.sortingOrder = _settings.BaseSortingOrder + _layerOrders[layerId] + Math.Max(0, siblingOrder);
        }

        /// <summary>
        /// 释放后端：把根容器从 GRoot 上摘下来并释放。
        /// </summary>
        /// <remarks>
        /// 必须先从 GRoot 摘除再 Dispose：直接 Dispose 一个仍挂在父节点上的组件，
        /// 会留下一个指向已释放对象的子节点引用，GRoot 下次遍历子节点时就会抛异常。
        ///
        /// 不单独释放 <c>_pool</c>：它是 <c>_root</c> 的子节点，随根一起释放。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _root.RemoveFromParent();
            _root.Dispose();
        }

        /// <summary>释放后拒绝操作。</summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FGUIBackend));
        }
    }

    /// <summary>
    /// FairyGUI 的宿主视图实现。
    /// </summary>
    /// <remarks>
    /// 与 UGUI 宿主的关键差异：这里维护三个状态位（active / visible / interactable），
    /// 因为 FairyGUI 没有 CanvasGroup 那样的「alpha + 交互」组合能力 ——
    /// 只有一个 <c>visible</c> 与一个 <c>touchable</c>，所以必须由本类自己把三个维度的语义合成到这两个属性上。
    ///
    /// 合成规则：<c>visible = active &amp;&amp; visible</c>，<c>touchable = interactable &amp;&amp; visible</c>。
    /// 也就是说 <c>SetActive(false)</c> 与 <c>SetVisible(false)</c> 在画面上等效，
    /// 区别只在于语义与将来可能的扩展（比如 active 为 false 时可以额外停止动画播放）。
    /// </remarks>
    internal sealed class FGUIViewHost : IUIViewHost
    {
        /// <summary>所属后端，用于层级操作。</summary>
        private readonly FGUIBackend _backend;

        /// <summary>是否处于活动状态。</summary>
        private bool _active = true;

        /// <summary>是否可交互。</summary>
        private bool _interactable = true;

        /// <summary>是否可见。</summary>
        private bool _visible = true;

        /// <summary>包装一个 GComponent。</summary>
        /// <param name="backend">所属后端。</param>
        /// <param name="component">目标组件。</param>
        public FGUIViewHost(FGUIBackend backend, GComponent component)
        {
            _backend = backend;
            Component = component;
        }

        /// <summary>被包装的组件。</summary>
        public GComponent Component { get; }

        /// <summary>原生对象。</summary>
        public object Native => Component;

        /// <summary>节点名称。</summary>
        public string Name
        {
            get => Component.name;
            set => Component.name = value;
        }

        /// <summary>
        /// 按相对路径查找子节点。
        /// </summary>
        /// <param name="path">相对路径。</param>
        /// <returns>找到时返回新的宿主包装；不存在或不是组件时返回 null。</returns>
        /// <remarks>
        /// 只接受 <c>GComponent</c>：路径命中一个 GImage / GTextField 时返回 null，
        /// 因为非组件无法容纳子节点，包装成宿主也没有意义（后续的 SetLayer、FindChild 全都无法工作）。
        /// </remarks>
        public IUIViewHost? FindChild(string path)
        {
            var child = string.IsNullOrEmpty(path) ? null : Component.GetChild(path);
            return child as GComponent is null ? null : new FGUIViewHost(_backend, (GComponent)child);
        }

        /// <summary>
        /// 改挂父节点。
        /// </summary>
        /// <param name="parent">父宿主；为 null 表示从当前父节点摘下。</param>
        /// <exception cref="InvalidOperationException">父宿主来自其他 UI 后端。</exception>
        /// <remarks>
        /// 与 <c>FGUIBackend.SetHostLayer</c> 一样，必须先 <c>RemoveFromParent</c>：
        /// FairyGUI 的 <c>AddChild</c> 不会自动摘除原有父子关系，不先移除就会让同一个显示对象挂到两处。
        /// </remarks>
        public void SetParent(IUIViewHost? parent)
        {
            if (parent != null && parent is not FGUIViewHost)
                throw new InvalidOperationException("FairyGUI hosts cannot be parented to a different UI backend.");
            Component.RemoveFromParent();
            if (parent is FGUIViewHost fguiParent)
                fguiParent.Component.AddChild(Component);
        }

        /// <summary>设置活动状态。</summary>
        /// <param name="active">是否活动。</param>
        public void SetActive(bool active)
        {
            _active = active;
            ApplyState();
        }

        /// <summary>设置可见性。</summary>
        /// <param name="visible">是否可见。</param>
        public void SetVisible(bool visible)
        {
            _visible = visible;
            ApplyState();
        }

        /// <summary>设置是否可交互。</summary>
        /// <param name="interactable">是否可交互。</param>
        public void SetInteractable(bool interactable)
        {
            _interactable = interactable;
            ApplyState();
        }

        /// <summary>
        /// 把三个状态位合成到 FairyGUI 的两个属性上。
        /// </summary>
        /// <remarks>
        /// 用 <c>Touchable.Off</c> 而不是单纯依赖 visible：
        /// 一个可见但不可交互的界面（例如背景变暗的弹窗）必须仍然显示，但不能吃掉点击，
        /// 这正是「模态」效果需要的组合 —— 上层可点、下层可见但穿透。
        /// 若不可见时不禁用 touchable，一个隐藏的全屏面板会像透明玻璃一样挡住下面所有界面。
        /// </remarks>
        private void ApplyState()
        {
            var effectiveVisible = _active && _visible;
            Component.visible = effectiveVisible;
            Component.touchable = _interactable && effectiveVisible ? Touchable.On : Touchable.Off;
        }

        /// <summary>把宿主挂到指定层并设置排序位，实际工作委托给后端。</summary>
        /// <param name="layerId">层级 Id。</param>
        /// <param name="siblingOrder">层内排序位。</param>
        public void SetLayer(string layerId, int siblingOrder) => _backend.SetHostLayer(this, layerId, siblingOrder);

        /// <summary>设置本地坐标。FairyGUI 用 <c>xy</c> 表示相对父容器的位置。</summary>
        /// <param name="position">本地坐标。</param>
        public void SetLocalPosition(Vector2 position) => Component.xy = position;

        /// <summary>
        /// 设置世界坐标。本实现不支持。
        /// </summary>
        /// <param name="position">世界坐标。</param>
        /// <exception cref="NotSupportedException">总是抛出。</exception>
        /// <remarks>
        /// FairyGUI 的显示对象最终都由 GRoot 统一绘制在一个屏幕空间的容器里，
        /// 要让它「出现在世界某处」需要项目自建一个世界空间容器（例如挂在相机上的 RenderTexture 方案）。
        /// 这种方案与项目的美术与相机设置强相关，框架无法给出通用实现，因此显式拒绝而不是悄悄做错。
        /// </remarks>
        public void SetWorldPosition(Vector3 position)
            => throw new NotSupportedException("FairyGUI WorldSpace widgets require a project-provided container renderer.");

        /// <summary>
        /// 按屏幕坐标定位。
        /// </summary>
        /// <param name="screenPosition">屏幕坐标。</param>
        /// <param name="camera">投影相机。</param>
        /// <param name="offset">像素偏移。</param>
        /// <exception cref="NotSupportedException"><paramref name="camera"/> 不为 null。</exception>
        /// <remarks>
        /// 传入相机意味着要做「世界坐标 → 屏幕坐标」的投影，而 FairyGUI 的坐标系以 <c>Stage</c> 为基准，
        /// 与 Unity 相机没有直接对应关系，需要项目提供适配层。这里只支持相机为 null 的简单情形：
        /// 以 <c>Stage</c> 中心为原点做平移。
        ///
        /// 注意 <c>Stage.inst.width/height</c> 是逻辑尺寸（受 FairyGUI 的适配策略影响），
        /// 不是 Unity 的像素尺寸 —— 这正是不能用 <c>Screen.width</c> 的原因。
        /// </remarks>
        public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset)
        {
            if (camera != null)
                throw new NotSupportedException("FairyGUI screen projection with a world camera requires a project adapter.");
            Component.xy = new Vector2(screenPosition.x - Stage.inst.width * 0.5f, screenPosition.y - Stage.inst.height * 0.5f) + offset;
        }
    }

    /// <summary>
    /// FairyGUI 的实例租约。
    /// </summary>
    /// <remarks>
    /// 与 UGUI 的租约相比，这里多一个 <see cref="_providerOwned"/> 维度：
    /// 来自包的对象必须经 provider 归还（维持包的引用计数），现场 new 出来的组件直接 Dispose。
    /// 两种来源共用同一个租约类型，是为了让上层的缓存与面板逻辑完全不用关心对象从哪来。
    /// </remarks>
    internal sealed class FGUIViewLease : IUIViewLease
    {
        /// <summary>资源提供者，归还时使用。</summary>
        private readonly IFGUIPackageProvider _provider;

        /// <summary>是否由 provider 拥有（即来自包）。</summary>
        private readonly bool _providerOwned;

        /// <summary>是否已释放。</summary>
        private int _released;

        /// <summary>创建租约。</summary>
        /// <param name="host">宿主。</param>
        /// <param name="provider">资源提供者。</param>
        /// <param name="providerOwned">对象是否来自包。</param>
        public FGUIViewLease(FGUIViewHost host, IFGUIPackageProvider provider, bool providerOwned)
        {
            Host = host;
            _provider = provider;
            _providerOwned = providerOwned;
        }

        /// <summary>实例宿主。</summary>
        public IUIViewHost Host { get; }

        /// <summary>
        /// 释放实例。重复调用只有第一次生效。
        /// </summary>
        /// <remarks>
        /// 先 <c>RemoveFromParent</c> 再归还：对象仍挂在层级上时被回收，
        /// 会在父容器的子列表里留下一个失效引用，下次渲染遍历时抛异常。
        ///
        /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 抢占释放权，避免缓存淘汰与面板关闭同时释放同一个对象，
        /// 那样会让包的引用计数被减两次。
        /// </remarks>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            var view = (GObject)Host.Native;
            view.RemoveFromParent();
            if (_providerOwned)
                _provider.Release(view);
            else
                view.Dispose();
        }
    }

    /// <summary>
    /// FairyGUI 面板基类：提供直接访问 <see cref="GComponent"/> 的能力。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="UGUIPanel"/> 对称的设计：后端专属的便利成员留在专属基类里，
    /// 公共基类只保留跨后端通用的生命周期。
    /// </remarks>
    public abstract class FGUIPanel : UIPanel
    {
        /// <summary>面板对应的 GComponent。</summary>
        /// <exception cref="InvalidOperationException">当前后端不是 FairyGUI。</exception>
        protected GComponent View => Host.Native as GComponent ?? throw new InvalidOperationException("The active backend is not FairyGUI.");
    }

    /// <summary>
    /// FairyGUI 控件基类：提供直接访问 <see cref="GComponent"/> 的能力。
    /// </summary>
    public abstract class FGUIComponent : UIComponent
    {
        /// <summary>控件对应的 GComponent。</summary>
        /// <exception cref="InvalidOperationException">当前后端不是 FairyGUI。</exception>
        protected GComponent View => Host.Native as GComponent ?? throw new InvalidOperationException("The active backend is not FairyGUI.");
    }
}
#endif
