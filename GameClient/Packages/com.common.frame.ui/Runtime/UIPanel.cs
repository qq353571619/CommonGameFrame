#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.UI
{
    /// <summary>
    /// 面板基类：由 <see cref="UIService"/> 的栈驱动的一类全屏/浮层界面。
    /// </summary>
    /// <remarks>
    /// 面板的生命周期被刻意拆成四种语义，而不是简单的一个 OnShow/OnHide：
    /// <list type="bullet">
    /// <item><c>Open</c>：实例首次进入栈。</item>
    /// <item><c>Reveal</c>：上层面板关闭后重新回到栈顶，实例并没有销毁，只是重新露面。</item>
    /// <item><c>Cover</c>：被新面板压住，但仍然存在（可能仍在渲染，比如半透明弹窗的场景）。</item>
    /// <item><c>Focus / Unfocus</c>：是否持有用户输入焦点。</item>
    /// </list>
    /// 拆开的理由是它们的「恢复动作」代价不同：Reveal 只需要重算布局，而 Open 可能要重新请求数据。
    /// 合并成一个回调，会让恢复路径被迫做全量初始化，栈式导航就会明显卡顿。
    ///
    /// 所有权：面板实例可能来自缓存池，因此子类不应在 <c>OnCreate</c> 之外持有外部长期引用，
    /// 否则池化实例被复用时会把旧状态带进新一次展示。
    /// </remarks>
    public abstract class UIPanel : UIView
    {
        /// <summary>面板标识，默认取类型名。用于事件广播与日志定位，可以被缓存键之外的地方引用。</summary>
        public virtual string PanelId => GetType().Name;

        /// <summary>是否允许通过返回键关闭。默认允许；主界面、引导页等应覆盖为 false。</summary>
        public virtual bool CanGoBack => true;

        /// <summary>驱动 <see cref="OnOpenAsync"/>。internal 是为了让 UIService 能主动驱动，同时禁止业务代码绕过栈直接调用。</summary>
        internal Task OpenAsync() => OnOpenAsync();

        /// <summary>驱动 <see cref="OnCloseAsync"/>。internal 理由同上。</summary>
        internal Task CloseAsync() => OnCloseAsync();

        /// <summary>驱动 <see cref="OnRevealAsync"/>。internal 理由同上。</summary>
        internal Task RevealAsync() => OnRevealAsync();

        /// <summary>通知面板获得焦点。</summary>
        internal void NotifyFocused() => OnFocusGained();

        /// <summary>通知面板失去焦点。</summary>
        internal void NotifyUnfocused() => OnFocusLost();

        /// <summary>通知面板被新面板覆盖。</summary>
        internal void NotifyCovered() => OnCover();

        /// <summary>
        /// 询问面板是否同意响应一次返回请求。
        /// </summary>
        /// <returns>true 表示同意关闭，由调用方继续执行关闭。</returns>
        /// <remarks>
        /// 刻意设计成「询问」而不是「执行」：面板可能需要在返回前先弹二次确认，
        /// 这时它应该返回 false 并自己走确认流程，确认后再调用 <c>CloseAsync</c>。
        /// 如果让回调直接返回是否已关闭，面板就必须在这一步完成异步流程，语义会很别扭。
        /// 默认返回 false —— 没写回调的面板不响应返回键，避免误关掉正在填写表单的界面。
        /// </remarks>
        internal bool NotifyBackRequested() => OnBackRequested();

        /// <summary>面板进入栈后的初始化。适合在此请求数据、绑定子控件。</summary>
        /// <returns>表示异步完成的任务。默认立即完成。</returns>
        /// <remarks>此回调会被 <c>await</c>，因此耗时操作（网络请求）会直接阻塞入栈，栈在等待期间保持锁定。</remarks>
        protected virtual Task OnOpenAsync() => Task.CompletedTask;

        /// <summary>面板即将离开栈。适合在此提交数据、解绑事件、停止定时器。</summary>
        /// <returns>表示异步完成的任务。默认立即完成。</returns>
        /// <remarks>调用时面板已确定要关闭，无法通过抛异常阻止，因此这里只做收尾。</remarks>
        protected virtual Task OnCloseAsync() => Task.CompletedTask;

        /// <summary>重新回到栈顶时调用。通常用于刷新一次数据、重算布局。</summary>
        /// <returns>表示异步完成的任务。默认立即完成。</returns>
        protected virtual Task OnRevealAsync() => Task.CompletedTask;

        /// <summary>获得焦点时调用。适合恢复输入响应、继续播放循环动画。</summary>
        protected virtual void OnFocusGained() { }

        /// <summary>失去焦点时调用。适合暂停输入检测以省 CPU，注意此时面板可能仍然可见。</summary>
        protected virtual void OnFocusLost() { }

        /// <summary>被新面板覆盖时调用。可能紧接着收到 <see cref="OnFocusLost"/>，两者关注点不同：前者是层叠关系，后者是输入焦点。</summary>
        protected virtual void OnCover() { }

        /// <summary>
        /// 返回键请求。返回 true 表示同意被关闭。
        /// </summary>
        /// <returns>默认 false（不响应）。</returns>
        protected virtual bool OnBackRequested() => false;
    }

    /// <summary>
    /// UI 服务对外契约：栈式导航 + 控件服务 + 缓存管理。
    /// </summary>
    /// <remarks>
    /// 同时继承 <see cref="IDisposable"/> 与 <see cref="IAsyncDisposable"/>，是因为释放过程要 <c>await</c> 面板的
    /// <c>OnCloseAsync</c>；但很多调用点（例如 <c>using</c> 语句、容器统一释放）只认同步接口，
    /// 两个入口共用同一份内部任务，保证不会重复释放。
    /// </remarks>
    public interface IUIService : IDisposable, IAsyncDisposable
    {
        /// <summary>当前栈顶面板；栈空时为 null。</summary>
        UIPanel? CurrentPanel { get; }

        /// <summary>当前栈内面板的快照，索引 0 为栈底。返回的是副本，修改它不影响真实栈。</summary>
        IReadOnlyList<UIPanel> PanelStack { get; }

        /// <summary>全局排序基准。修改后会立刻对所有已打开面板重排。</summary>
        int SortingOrder { get; set; }

        /// <summary>控件服务，用于生成常驻/跟随类控件。</summary>
        IUIWidgetService Widgets { get; }

        /// <summary>按资源地址压入一个面板。</summary>
        /// <typeparam name="T">期望的面板类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="options">入栈选项，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板实例。</returns>
        Task<T> PushAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;

        /// <summary>压入一个模态面板：下层界面不会被隐藏，但会失去交互。</summary>
        /// <typeparam name="T">期望的面板类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="options">入栈选项，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板实例。</returns>
        Task<T> PushModalAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;

        /// <summary>用外部已经创建好的宿主压入面板，不再加载资源。</summary>
        /// <typeparam name="T">期望的面板类型。</typeparam>
        /// <param name="lease">外部宿主的租约，所有权转移给 UI 服务。</param>
        /// <param name="options">入栈选项，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板实例。</returns>
        Task<T> PushHostAsync<T>(IUIViewLease lease, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;

        /// <summary>弹出栈顶面板。栈内只剩一个时拒绝弹出，返回 false。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>是否真的弹出了面板。</returns>
        Task<bool> PopAsync(CancellationToken cancellationToken = default);

        /// <summary>关闭指定面板，不必是栈顶。</summary>
        /// <param name="panel">要关闭的面板。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        Task CloseAsync(UIPanel panel, CancellationToken cancellationToken = default);

        /// <summary>按返回键语义关闭栈顶面板：会先询问面板是否同意。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>是否真的关闭了面板。</returns>
        Task<bool> BackAsync(CancellationToken cancellationToken = default);

        /// <summary>同步地「询问」返回键是否可用，不执行关闭。用于让返回键按钮提前变灰。</summary>
        /// <returns>true 表示此刻按返回键会关闭栈顶面板。</returns>
        bool RequestBack();

        /// <summary>清空实例缓存并销毁所有空闲实例。</summary>
        void ClearCache();
    }

    /// <summary>
    /// 单次入栈的可选参数。
    /// </summary>
    /// <remarks>
    /// 全部字段可空/可选：不填就走「后端默认层 + 类型上声明的缓存策略 + 非模态 + 反射构造」。
    /// 这种「默认值集中在一处」的设计让绝大多数调用点只需要传地址，只有特殊场景才需要展开配置。
    /// </remarks>
    public sealed class UIPanelOptions
    {
        /// <summary>目标层 Id。为 null 时使用后端的默认面板层。</summary>
        public string? Layer;

        /// <summary>缓存策略。为 null 时使用类型上声明的策略。</summary>
        public UICachePolicy? CachePolicy;

        /// <summary>是否为模态。模态面板不会让下层界面 <c>SetActive(false)</c>，只是把它设为不可交互。</summary>
        public bool IsModal;

        /// <summary>
        /// 自定义面板构造器。为 null 时使用无参反射构造。
        /// </summary>
        /// <remarks>
        /// 用于面板需要构造注入（比如自带一个 Presenter）的场景。
        /// 注意返回值必须与泛型参数 T 兼容，否则会被运行时校验拒绝 —— 这类错误无法在编译期发现，
        /// 因为工厂的签名只承诺返回 <see cref="UIPanel"/>。
        /// </remarks>
        public Func<IUIViewHost, UIPanel>? Factory;
    }

    /// <summary>面板已显示事件。入栈成功、或被上层关闭后重新露出时都会广播。</summary>
    public readonly struct PanelShown
    {
        /// <summary>创建事件。</summary>
        /// <param name="panelId">面板标识。</param>
        public PanelShown(string panelId) => PanelId = panelId;

        /// <summary>面板标识，对应 <see cref="UIPanel.PanelId"/>。</summary>
        public string PanelId { get; }
    }

    /// <summary>面板已隐藏事件。面板离开栈时广播，用于埋点或解除与该面板相关的外部引用。</summary>
    public readonly struct PanelHidden
    {
        /// <summary>创建事件。</summary>
        /// <param name="panelId">面板标识。</param>
        public PanelHidden(string panelId) => PanelId = panelId;

        /// <summary>面板标识，对应 <see cref="UIPanel.PanelId"/>。</summary>
        public string PanelId { get; }
    }
}
