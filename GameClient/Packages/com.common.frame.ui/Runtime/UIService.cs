#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;

namespace Frame.UI
{
    /// <summary>
    /// UI 服务实现：以「栈」为核心组织面板，并在面板之下提供控件服务与实例缓存。
    /// </summary>
    /// <remarks>
    /// 为什么是栈：移动端 UI 的绝大多数交互模型就是「进入下一层 / 返回上一层」，
    /// 用栈可以让「返回」这件事有确定的语义（关掉最上面那层并恢复下一层），而不需要业务代码维护导航历史。
    ///
    /// 三条关键约束：
    /// <list type="number">
    /// <item>栈底至少保留一个面板（通常是主界面）。<see cref="PopAsync"/> 与 <see cref="BackAsync"/> 都会拒绝弹空栈，
    /// 否则玩家会退到一个什么都没有的界面。</item>
    /// <item>所有栈操作串行化（<see cref="_gate"/>），而且加载资源的 <c>await</c> 也在锁内 ——
    /// 这样「谁先入栈」与「谁先加载完」是一致的；若把加载放到锁外，两个并发 Push 的入栈顺序会取决于加载速度，
    /// 界面叠放就会随机。</item>
    /// <item>释放是幂等的。<see cref="Dispose"/> 与 <see cref="DisposeAsync"/> 共享同一个 <see cref="Lazy{T}"/> 任务。</item>
    /// </list>
    ///
    /// 所有权：后端可能由外部注入（<c>ownsBackend: false</c>），此时本服务不释放它，
    /// 避免业务方共享同一个后端实例时被 UI 服务提前销毁。
    /// </remarks>
    public sealed class UIService : IUIService, IAsyncDisposable
    {
        /// <summary>事件总线，用于广播 <see cref="PanelShown"/> / <see cref="PanelHidden"/>。</summary>
        private readonly IEventBus _events;

        /// <summary>当前使用的渲染后端。</summary>
        private readonly IUIBackend _backend;

        /// <summary>已校验并从外部对象复制出来的配置快照，生命周期内不变。</summary>
        private readonly UIServiceOptions _options;

        /// <summary>空闲实例缓存。与 <see cref="UIWidgetService"/> 共享同一个实例，面板与控件才能复用同一批实例。</summary>
        private readonly UIInstanceCache _cache;

        /// <summary>面板内子控件的绑定工厂。</summary>
        private readonly UIComponentFactory _components = new();

        /// <summary>控件服务。</summary>
        private readonly UIWidgetService _widgets;

        /// <summary>面板栈，索引 0 为栈底。</summary>
        private readonly List<PanelEntry> _stack = new();

        /// <summary>栈操作的串行化闸门（信号量而非 lock，因为内部要 await）。</summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>释放任务。用 Lazy 保证同步/异步两条释放路径只真正执行一次。</summary>
        private readonly Lazy<Task> _disposeTask;

        /// <summary>是否拥有后端所有权。为 true 时释放流程会一并释放后端。</summary>
        private readonly bool _ownsBackend;

        /// <summary>是否已释放。用 int 而非 bool 是为了能用 <see cref="Interlocked"/> 原子置位。</summary>
        private int _disposed;

        /// <summary>全局排序基准，叠加在层级排序号之上。</summary>
        private int _sortingOrder;

        /// <summary>
        /// 用资源服务自动创建默认后端。
        /// </summary>
        /// <param name="resources">资源服务。</param>
        /// <param name="events">事件总线。</param>
        /// <remarks>
        /// 这是「零配置启动」路径：后端按 <see cref="UIBackendConfiguration"/> 创建，所有权归本服务。
        /// 由于拿不到服务容器，此处传的是一个空解析器，因此依赖注入的后端（例如需要 FairyGUI 包提供者的那个）
        /// 会失败 —— 那种场景必须改用接受现成后端的重载。
        /// </remarks>
        public UIService(IResourceService resources, IEventBus events)
            : this(events, UIBackendRegistry.CreateDefault(resources, new BackendServiceResolver()), new UIServiceOptions(), ownsBackend: true)
        {
        }

        /// <summary>
        /// 使用外部提供的后端。
        /// </summary>
        /// <param name="events">事件总线。</param>
        /// <param name="backend">后端实例。</param>
        /// <param name="options">缓存配置，可为 null（使用默认值）。</param>
        /// <remarks>
        /// 这个重载不接管后端所有权：调用方传进来的后端可能还有别的使用者，
        /// 由本服务释放会造成「别人还在用，后端已经没了」。需要转交所有权时请自行在服务释放后再释放后端。
        /// </remarks>
        public UIService(IEventBus events, IUIBackend backend, UIServiceOptions? options = null)
            : this(events, backend, options, ownsBackend: false)
        {
        }

        /// <summary>
        /// 统一构造入口：校验配置、创建缓存与控件服务、准备释放任务。
        /// </summary>
        /// <param name="events">事件总线。</param>
        /// <param name="backend">后端实例。</param>
        /// <param name="options">缓存配置，可为 null。</param>
        /// <param name="ownsBackend">是否由本服务释放后端。</param>
        /// <exception cref="ArgumentNullException"><paramref name="events"/> 或 <paramref name="backend"/> 为 null。</exception>
        /// <exception cref="ArgumentOutOfRangeException">配置数值非法。</exception>
        private UIService(IEventBus events, IUIBackend backend, UIServiceOptions? options, bool ownsBackend)
        {
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));

            // 先校验再复制：复制出来的是快照，外部之后再改原对象也影响不到这里。
            var configuredOptions = options ?? new UIServiceOptions();
            configuredOptions.Validate();
            _options = configuredOptions.Clone();
            _ownsBackend = ownsBackend;

            // 缓存与控件服务共享同一份缓存实例：面板内的控件与独立控件走同一套回收策略，
            // 否则同一份资源会有两条互不知情的生命周期。
            _cache = new UIInstanceCache(_backend, _options);
            _widgets = new UIWidgetService(_backend, _cache);

            // 释放任务延迟到第一次调用才开始，且多线程下只执行一次。
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>栈顶面板；栈空时为 null。</summary>
        /// <remarks><see cref="List{T}"/> 的索引器用 <c>[^1]</c> 取末尾，避免手写 <c>Count - 1</c> 在空栈时算成 -1。</remarks>
        public UIPanel? CurrentPanel => _stack.Count > 0 ? _stack[^1].Panel : null;

        /// <summary>面板栈快照。每次访问都会新建数组。</summary>
        /// <remarks>
        /// 刻意返回副本：调用方常常在遍历过程中关闭面板，若暴露内部列表会直接抛「集合已被修改」。
        /// 代价是每次访问都分配，因此不要在 Update 里高频调用。
        /// </remarks>
        public IReadOnlyList<UIPanel> PanelStack => _stack.Select(entry => entry.Panel).ToArray();

        /// <summary>控件服务。</summary>
        public IUIWidgetService Widgets => _widgets;

        /// <summary>
        /// 全局排序基准。修改后立刻对所有已打开面板重排。
        /// </summary>
        /// <remarks>
        /// 需要整体平移（例如「打开一个全屏特效时把所有 UI 提到它下面」）时改这里，
        /// 而不是逐个调 <c>SetLayer</c> —— 后者会让每个面板的排序位脱离统一基准，之后再调整就对不齐了。
        /// </remarks>
        public int SortingOrder
        {
            get => _sortingOrder;
            set
            {
                _sortingOrder = value;

                // 用栈内索引作为层内序位，保证「越靠栈顶越靠前」这一不变量在基准变化后依然成立。
                for (var index = 0; index < _stack.Count; index++)
                    ConfigureHost(_stack[index], index);
            }
        }

        /// <summary>
        /// 按资源地址压入面板。
        /// </summary>
        /// <typeparam name="T">面板类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="options">入栈选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板。</returns>
        /// <remarks>
        /// 把「怎么加载」做成委托传给 <see cref="PushInternalAsync{T}"/>，是为了让「从资源加载」与
        /// 「用外部宿主」两条路径共用同一套入栈、栈维护、失败回滚逻辑，只在加载这一步不同。
        /// </remarks>
        public Task<T> PushAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
            => PushInternalAsync<T>(() => _backend.InstantiateAsync(address, options?.Layer ?? _backend.DefaultPanelLayer, cancellationToken), address, options, cancellationToken);

        /// <summary>
        /// 压入模态面板。
        /// </summary>
        /// <typeparam name="T">面板类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="options">入栈选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板。</returns>
        /// <remarks>
        /// 必须重建一个 <see cref="UIPanelOptions"/> 而不是就地修改传入对象：
        /// 调用方的 options 可能被复用（甚至被缓存），改它的 <c>IsModal</c> 会让下一次 Push 意外变成模态。
        /// 其余字段逐个复制，保持调用方原本的意图不变。
        /// </remarks>
        public Task<T> PushModalAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
        {
            return PushAsync<T>(address, new UIPanelOptions
            {
                Layer = options?.Layer,
                CachePolicy = options?.CachePolicy,
                IsModal = true,
                Factory = options?.Factory
            }, cancellationToken);
        }

        /// <summary>
        /// 用外部已创建好的宿主压入面板，不再加载资源。
        /// </summary>
        /// <typeparam name="T">面板类型。</typeparam>
        /// <param name="lease">宿主租约，所有权转移给本服务。</param>
        /// <param name="options">入栈选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="lease"/> 为 null。</exception>
        /// <remarks>
        /// 用 <c>Task.FromResult</c> 直接包装已有租约，使这条路径与资源加载路径在下游完全一致。
        /// 注意所有权已经转移：压栈失败时租约会被本服务释放，调用方不应再持有它。
        /// </remarks>
        public Task<T> PushHostAsync<T>(IUIViewLease lease, UIPanelOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIPanel
        {
            if (lease == null)
                throw new ArgumentNullException(nameof(lease));
            return PushInternalAsync<T>(() => Task.FromResult(lease), lease.Host.Name, options, cancellationToken);
        }

        /// <summary>
        /// 弹出栈顶面板。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>是否真的弹出。</returns>
        /// <remarks>栈内只剩一个面板时返回 false，保护栈底界面不被弹掉。</remarks>
        public async Task<bool> PopAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();

                // <= 1 而不是 <= 0：栈底那一个是「根界面」，弹掉它之后整个 UI 就没有落脚点了。
                if (_stack.Count <= 1)
                    return false;
                await CloseAtAsync(_stack.Count - 1, cancellationToken);
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 关闭指定面板（不必是栈顶）。
        /// </summary>
        /// <param name="panel">要关闭的面板。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <exception cref="ArgumentNullException"><paramref name="panel"/> 为 null。</exception>
        /// <exception cref="ArgumentException">该面板不在栈中。</exception>
        /// <remarks>
        /// 用 <see cref="object.ReferenceEquals"/> 而不是 <c>Equals</c> 判等：面板没有重写 Equals，
        /// 但只要有人重写就会让「两个不同实例被当成同一个」，进而关错面板。
        /// </remarks>
        public async Task CloseAsync(UIPanel panel, CancellationToken cancellationToken = default)
        {
            if (panel == null)
                throw new ArgumentNullException(nameof(panel));

            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                var index = _stack.FindIndex(entry => ReferenceEquals(entry.Panel, panel));
                if (index < 0)
                    throw new ArgumentException("The panel is not open.", nameof(panel));
                await CloseAtAsync(index, cancellationToken);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 按返回键语义关闭栈顶面板。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>是否真的关闭了面板。</returns>
        /// <remarks>
        /// 三重前置条件缺一不可：栈里必须有可弹的层、面板必须允许返回、面板必须同意这次返回请求。
        /// 三者用短路与连写，任何一个不满足就不做任何改动 —— 这让「面板拒绝返回」变成一个零副作用的操作。
        /// </remarks>
        public async Task<bool> BackAsync(CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                if (_stack.Count <= 1 || !_stack[^1].Panel.CanGoBack || !_stack[^1].Panel.NotifyBackRequested())
                    return false;
                await CloseAtAsync(_stack.Count - 1, cancellationToken);
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 同步询问「此刻按返回键是否有效」。
        /// </summary>
        /// <returns>true 表示按返回键会关闭栈顶面板。</returns>
        /// <remarks>
        /// 与 <see cref="BackAsync"/> 的区别是只问不做：返回键按钮需要据此决定是否置灰，
        /// 若用 BackAsync 判断，按钮状态查询就会真的关掉界面。
        /// 注意面板的 <c>OnBackRequested</c> 可能被调用两次（一次查询、一次真正执行），实现里不要放副作用。
        /// </remarks>
        public bool RequestBack()
        {
            ThrowIfDisposed();
            var panel = CurrentPanel;
            return panel != null && _stack.Count > 1 && panel.CanGoBack && panel.NotifyBackRequested();
        }

        /// <summary>
        /// 清空实例缓存，销毁所有空闲实例。已打开的面板不受影响。
        /// </summary>
        /// <remarks>典型用途是切场景、收到内存告警、或主动进入低内存模式。</remarks>
        public void ClearCache()
        {
            ThrowIfDisposed();
            _cache.Clear();
        }

        /// <summary>
        /// 异步释放。多次调用返回同一个任务的包装。
        /// </summary>
        /// <returns>表示释放完成的可等待对象。</returns>
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>
        /// 同步释放。内部仍走异步流程，异常只记录日志。
        /// </summary>
        /// <remarks>
        /// 不能阻塞等待：释放过程要 await 面板的 <c>OnCloseAsync</c>，
        /// 在主线程上同步等待可能死锁（完成回调需要主线程继续执行）。
        /// 因此这里「发起即返回」，异常只能靠日志暴露。需要确定释放完成时请用 <see cref="DisposeAsync"/>。
        /// </remarks>
        public void Dispose() => _ = ObserveAsync(DisposeAsync().AsTask());

        /// <summary>
        /// 压栈的统一实现。
        /// </summary>
        /// <typeparam name="T">面板类型。</typeparam>
        /// <param name="load">实例加载委托，返回宿主租约。</param>
        /// <param name="address">资源地址，参与缓存键计算。</param>
        /// <param name="options">入栈选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已打开的面板。</returns>
        /// <exception cref="AggregateException">压栈失败且回滚过程中出现额外错误。</exception>
        /// <remarks>
        /// 整个方法都在 <see cref="_gate"/> 内，包括 <c>await load()</c>。
        /// 这是刻意的取舍：牺牲「并行加载多个界面」的吞吐，换取「入栈顺序 = 调用顺序」的确定性。
        /// 对 UI 而言顺序正确远比并发重要 —— 两个面板同时加载完的顺序是随机的，栈一旦乱序，返回行为就会错乱。
        ///
        /// 失败回滚的顺序也有讲究：先从栈里摘掉、再销毁视图、再释放租约、最后恢复下层界面。
        /// 恢复下层必须放在最后，因为恢复动作会让下层重新获得焦点并广播事件；
        /// 若新面板还挂在栈里就恢复下层，事件顺序会变成「下层显示 → 新面板隐藏」，与真实因果关系相反。
        /// </remarks>
        private async Task<T> PushInternalAsync<T>(
            Func<Task<IUIViewLease>> load,
            string address,
            UIPanelOptions? options,
            CancellationToken cancellationToken)
            where T : UIPanel
        {
            await _gate.WaitAsync(cancellationToken);
            IUIViewLease? lease = null;
            UIPanel? panel = null;
            UIInstanceKey key = default;

            // 策略与层级在进入 try 之前解析完：它们的解析过程不应受「加载失败」影响，
            // 也保证 catch 块里能拿到已经确定的值做回滚。
            var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));
            var layer = options?.Layer ?? _backend.DefaultPanelLayer;
            var modal = options?.IsModal == true;
            PanelEntry? entry = null;

            // 先记下当前栈顶：后面要用它做「失焦 + 变暗 + 恢复」这一串操作。
            var previous = _stack.Count > 0 ? _stack[^1] : null;

            try
            {
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                key = _cache.CreateKey(address, typeof(T), layer);

                // 可复用的策略才查缓存；DestroyOnClose 连查都不用查，省一次加锁与字典查找。
                if (policy != UICachePolicy.DestroyOnClose && _cache.TryRent(key, out lease, out var cachedView))
                {
                    // 缓存键里虽然带了类型，但仍要校验一次：地址与类型的组合可能被不同调用点复用，
                    // 一旦命中错误类型，强转失败在这里比在后面业务代码里崩要好定位得多。
                    panel = cachedView as T ?? throw new InvalidOperationException($"Cached view for '{address}' is not a {typeof(T).Name}.");
                }
                else
                {
                    lease = await load();

                    // 加载是异步的，期间服务可能已被释放、调用方可能已取消 —— 两者都要在拿到资源后立刻复查，
                    // 否则会把一个已经不该存在的面板压进栈。
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();

                    panel = options?.Factory?.Invoke(lease.Host) ?? Activator.CreateInstance<T>();
                    if (panel is not T)
                        throw new InvalidOperationException($"The panel factory must create a {typeof(T).Name}.");

                    // 先注入工厂再 Attach：OnCreate 里调 BindComponent 时需要它已经就位。
                    panel.ComponentFactory = _components;
                    panel.Attach(lease.Host);
                }

                entry = new PanelEntry(panel, lease, key, policy);

                // 用「即将占据的索引」配置层级：此时还没 Add，_stack.Count 正好是新元素的索引。
                ConfigureHost(entry, _stack.Count);

                if (previous != null)
                {
                    // 顺序是「先失焦、再覆盖、最后才真正关掉」：
                    // 失焦回调里可能还想读到界面处于可用状态下的数据；一旦 SetActive(false)，很多组件就取不到值了。
                    previous.Panel.NotifyUnfocused();
                    previous.Panel.NotifyCovered();

                    // 非模态时下层完全停掉（省开销、避免后台动画），模态时只断交互（下层画面仍需透出）。
                    if (!modal)
                        previous.Panel.SetActive(false);
                    previous.Lease.Host.SetInteractable(false);
                }

                _stack.Add(entry);
                panel.Activate();
                lease.Host.SetInteractable(true);

                // OpenAsync 放在入栈之后：面板在 OnOpenAsync 里可以安全地读 CurrentPanel、PanelStack，
                // 也能在打开过程中关闭自己（此时栈结构已经一致）。
                await panel.OpenAsync();

                // 打开过程同样可能耗时，复查一次：期间服务被释放时不能再广播事件。
                ThrowIfDisposed();
                cancellationToken.ThrowIfCancellationRequested();
                panel.NotifyFocused();
                _events.Publish(new PanelShown(panel.PanelId));
                return (T)panel;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };

                // 只有在确实入过栈时才需要摘除，避免把别的位置误删。
                if (entry != null && _stack.Contains(entry))
                    _stack.Remove(entry);

                // 视图销毁与租约释放各自独立 try：视图销毁失败也必须释放租约，否则宿主资源泄漏。
                if (panel != null)
                {
                    try
                    {
                        panel.DestroyView();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                if (lease != null)
                {
                    try
                    {
                        lease.Dispose();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                // 恢复下层：只有它还在栈里时才恢复。若它在这期间被别处关掉了，就不能再把它激活回来。
                if (previous != null && _stack.Contains(previous))
                {
                    try
                    {
                        RestorePrevious(previous);
                    }
                    catch (Exception restoreException)
                    {
                        errors.Add(restoreException);
                    }
                }

                ThrowErrors(errors, "The panel push failed and was rolled back.");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 关闭栈中指定索引的面板，并在必要时恢复新的栈顶。
        /// </summary>
        /// <param name="index">面板在栈中的索引。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <remarks>
        /// 关闭非栈顶面板不需要恢复任何东西（被它压着的界面本来就没被停用），
        /// 因此所有「恢复栈顶」的动作都挂在 <c>wasTop</c> 条件上。
        /// 全流程收集异常而不遇错即停：关一个面板可能触发数据提交、动画、网络请求，
        /// 其中任一失败都不应导致「栈里留着这个面板」这种更糟的状态。
        /// </remarks>
        private async Task CloseAtAsync(int index, CancellationToken cancellationToken)
        {
            var entry = _stack[index];
            var wasTop = index == _stack.Count - 1;
            var errors = new List<Exception>();

            // 只有栈顶才「持有焦点」，非栈顶面板早已在压栈时失焦，重复通知会让业务收到不成对的回调。
            if (wasTop)
            {
                try
                {
                    entry.Panel.NotifyUnfocused();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                await entry.Panel.CloseAsync();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 关闭回调是 await 的，期间可能发生整体释放（Dispose 会清空整个栈）。
            // 此时 index 已经失效，若继续 RemoveAt 会删错元素或越界，因此直接中止。
            if (Volatile.Read(ref _disposed) != 0)
            {
                errors.Add(new ObjectDisposedException(nameof(UIService)));
                ThrowErrors(errors, "The panel close was interrupted by UI disposal.");
                return;
            }

            _stack.RemoveAt(index);

            // 先广播隐藏再归还资源：订阅方可能需要在这个时刻读取面板状态，
            // 若先归还（尤其 DestroyOnClose）面板已经销毁，读到的就是空壳。
            try
            {
                _events.Publish(new PanelHidden(entry.Panel.PanelId));
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                ReleaseEntry(entry);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (wasTop && _stack.Count > 0)
            {
                try
                {
                    var restored = _stack[^1];

                    // 恢复时重算排序位：栈长度变了，原来的层内序位可能已经不对。
                    ConfigureHost(restored, _stack.Count - 1);
                    restored.Panel.Activate();
                    restored.Lease.Host.SetInteractable(true);

                    // 用 Reveal 而不是 Open：这个面板从未被销毁，只是被停用，
                    // 重新打开会重复执行数据请求与控件绑定，既慢又会把用户已有的输入状态冲掉。
                    await restored.Panel.RevealAsync();
                    restored.Panel.NotifyFocused();
                    _events.Publish(new PanelShown(restored.Panel.PanelId));
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            ThrowErrors(errors, "The panel closed with errors.");
        }

        /// <summary>
        /// 把一个被压住的面板恢复到可用状态。
        /// </summary>
        /// <param name="entry">要恢复的面板条目。</param>
        /// <remarks>
        /// 用于压栈失败后的回滚。刻意不调用 <c>RevealAsync</c>：回滚发生在「新面板从未成功显示」的场景，
        /// 下层界面的视觉状态其实没有真正变化过，再走一遍 Reveal 反而会触发多余的刷新与动画。
        /// </remarks>
        private void RestorePrevious(PanelEntry entry)
        {
            ConfigureHost(entry, _stack.Count - 1);
            entry.Panel.Activate();
            entry.Lease.Host.SetInteractable(true);
            entry.Panel.NotifyFocused();
            _events.Publish(new PanelShown(entry.Panel.PanelId));
        }

        /// <summary>
        /// 按栈内位置配置面板宿主的层级与可见性。
        /// </summary>
        /// <param name="entry">面板条目。</param>
        /// <param name="index">栈内索引，同时作为层内排序位。</param>
        /// <remarks>
        /// 排序位直接取栈索引，让「栈顺序」与「渲染叠放」天然一致 ——
        /// 这样任何栈操作之后只要按索引重排一遍，界面的前后关系就自动正确，不需要额外维护排序状态。
        /// </remarks>
        private void ConfigureHost(PanelEntry entry, int index)
        {
            entry.Lease.Host.SetLayer(entry.Key.LayerId, SortingOrder + index);
            entry.Lease.Host.SetVisible(true);
        }

        /// <summary>
        /// 归还一个已关闭面板占用的资源：销毁或放进缓存。
        /// </summary>
        /// <param name="entry">面板条目。</param>
        /// <exception cref="AggregateException">释放过程出现一个或多个错误。</exception>
        /// <remarks>
        /// 先断交互再处理资源：从「已关闭」到「真正不可见」之间存在一个极短窗口，
        /// 期间残留的交互能力可能让玩家点到即将消失的按钮（俗称「点到空气」），因此第一时间关掉。
        /// </remarks>
        private void ReleaseEntry(PanelEntry entry)
        {
            var errors = new List<Exception>();
            try
            {
                entry.Lease.Host.SetInteractable(false);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            if (entry.Policy == UICachePolicy.DestroyOnClose)
            {
                try
                {
                    entry.Panel.DestroyView();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                try
                {
                    entry.Lease.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            else
            {
                // 缓存路径把「停用/回收/挂到池根节点」全部交给缓存处理，
                // 保证面板与控件归还实例时的行为完全一致。
                var key = entry.Key;
                try
                {
                    _cache.Return(key, entry.Policy, entry.Lease, entry.Panel);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            ThrowErrors(errors, "The panel failed to release cleanly.");
        }

        /// <summary>
        /// 真正的释放流程：关闭并销毁全部面板，然后按依赖方向释放控件服务、缓存、后端。
        /// </summary>
        /// <remarks>
        /// 顺序不能调整：面板持有控件，控件依赖缓存，缓存依赖后端。
        /// 反过来（比如先释放后端）会让面板的 <c>OnCloseAsync</c> 与视图销毁操作作用在已失效的宿主上。
        ///
        /// 用 <c>Interlocked.Exchange</c> 而不是布尔判断：Dispose 可能被多个线程同时触发，
        /// 必须有一个原子竞争点，第二个进来的人直接返回。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _gate.WaitAsync();
            var errors = new List<Exception>();
            try
            {
                // 先整体取快照再清栈：销毁过程中若回调又触发栈操作（例如面板 OnDestroy 里关另一个面板），
                // 已经清空的栈能保证这些操作看到的是「已无面板」的一致视图。
                var entries = _stack.ToArray();
                _stack.Clear();

                // 逆序销毁：栈顶在最前，符合「最后打开的最先关闭」的直觉，
                // 也避免父级容器先于子级消失。
                for (var index = entries.Length - 1; index >= 0; index--)
                {
                    var entry = entries[index];
                    try
                    {
                        entry.Panel.DestroyView();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    try
                    {
                        entry.Lease.Dispose();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }

                // 控件服务必须先于缓存释放：它持有缓存引用，且自身归还实例的动作要走缓存。
                try
                {
                    await _widgets.DisposeAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                try
                {
                    _cache.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                // 只有拥有所有权时才释放后端。外部注入的后端由注入者负责，这里释放会对其他使用者造成「后端忽然消失」。
                if (_ownsBackend)
                {
                    try
                    {
                        _backend.Dispose();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }

            // 放在锁外抛出：调用方捕获异常后可能还会调用本服务，此时栈已清空但服务仍可响应查询。
            ThrowErrors(errors, "One or more UI resources failed during disposal.");
        }

        /// <summary>释放后拒绝操作，给出明确异常而不是返回空引用。</summary>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UIService));
        }

        /// <summary>
        /// 统一抛出收集到的异常。
        /// </summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">多个异常时用于聚合的说明。</param>
        /// <remarks>
        /// 只有一个异常时原样抛出，而不是包一层 <see cref="AggregateException"/>：
        /// 调用方往往按具体异常类型做分支（比如区分 <see cref="OperationCanceledException"/>），
        /// 多包一层会让这些判断全部失效。
        /// </remarks>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>
        /// 等待一个「即发即忘」的任务并把异常写进日志。
        /// </summary>
        /// <param name="task">要观察的任务。</param>
        /// <remarks>
        /// <c>ConfigureAwait(false)</c> 避免续体被拉回 Unity 主线程的同步上下文 ——
        /// 这里只是记录日志，不需要主线程，回到主线程反而可能因为帧循环卡住而延迟。
        /// </remarks>
        private static async Task ObserveAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        /// <summary>栈中的一条面板记录：面板实例、租约、缓存键与生效策略。</summary>
        /// <remarks>
        /// 把「策略」也存下来而不是关闭时重新解析，是为了保证入栈与出栈用同一套判定：
        /// 若中途有人改了类型上的特性（热更替换程序集），重新解析会得到不同结果，
        /// 可能出现「按 DestroyOnClose 打开、却按 PoolInstance 归还」这种既销毁又入池的矛盾行为。
        /// </remarks>
        private sealed class PanelEntry
        {
            /// <summary>创建一条栈记录。</summary>
            /// <param name="panel">面板实例。</param>
            /// <param name="lease">宿主租约。</param>
            /// <param name="key">缓存键。</param>
            /// <param name="policy">本次生效的缓存策略。</param>
            public PanelEntry(UIPanel panel, IUIViewLease lease, UIInstanceKey key, UICachePolicy policy)
            {
                Panel = panel;
                Lease = lease;
                Key = key;
                Policy = policy;
            }

            /// <summary>面板实例。</summary>
            public UIPanel Panel { get; }

            /// <summary>宿主租约，栈持有期间即代表实例所有权。</summary>
            public IUIViewLease Lease { get; }

            /// <summary>缓存键，归还时按它入池。</summary>
            public UIInstanceKey Key { get; }

            /// <summary>本次生效的缓存策略。</summary>
            public UICachePolicy Policy { get; }
        }

        /// <summary>
        /// 一个「解析不到任何服务」的空解析器，供无参创建后端的构造重载使用。
        /// </summary>
        /// <remarks>
        /// 之所以不传 null 而传这个空实现：<see cref="UIBackendRegistry.CreateDefault"/> 的签名要求一个解析器，
        /// 传 null 会让所有后端实现都要额外判空。空实现让「确实没有可用服务」这件事可被正常表达，
        /// 后端在需要依赖时自然会收到一个明确的失败信号而不是空引用异常。
        /// </remarks>
        private sealed class BackendServiceResolver : IServiceResolver
        {
            /// <summary>总是抛出：这个解析器不提供任何服务。</summary>
            /// <exception cref="InvalidOperationException">任何调用。</exception>
            public T Resolve<T>() where T : class => throw new InvalidOperationException("No service resolver is available.");

            /// <summary>总是返回 false。</summary>
            /// <param name="service">恒为 null。</param>
            /// <returns>恒为 false。</returns>
            public bool TryResolve<T>(out T service) where T : class
            {
                service = null!;
                return false;
            }
        }
    }
}
