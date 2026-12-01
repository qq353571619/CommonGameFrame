#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.UI
{
    /// <summary>
    /// 控件服务契约：管理「不属于面板栈、但需要在世界/屏幕上持续存在」的可视化元素。
    /// </summary>
    /// <remarks>
    /// 控件与面板的核心差别是「所有权模型」：面板由 UI 服务按栈管理，
    /// 控件由某个业务对象（<c>owner</c>）持有，业务对象消失时应该连带回收它的全部控件。
    /// 因此这里每个生成入口都强制要求传 owner，并提供 <see cref="ReleaseByOwner"/> 做批量回收 ——
    /// 这是防泄漏的主力手段，避免「弹出一个血条后忘了关」这类积累性问题。
    /// </remarks>
    public interface IUIWidgetService
    {
        /// <summary>按资源地址异步生成控件。</summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="owner">所有者，用于批量回收。</param>
        /// <param name="options">控件选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已激活的控件。</returns>
        Task<T> SpawnAsync<T>(string address, object owner, UIWidgetOptions? options = null, CancellationToken cancellationToken = default) where T : UIComponent;

        /// <summary>把一个控件绑定到已存在的宿主上，不加载资源。</summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="host">已存在的宿主，所有权仍属于外部。</param>
        /// <param name="owner">所有者。</param>
        /// <param name="options">控件选项。</param>
        /// <returns>已激活的控件。</returns>
        T Bind<T>(IUIViewHost host, object owner, UIWidgetOptions? options = null) where T : UIComponent;

        /// <summary>释放单个控件。</summary>
        /// <param name="widget">要释放的控件；不在管理中时静默返回。</param>
        void Release(UIComponent widget);

        /// <summary>释放某个所有者名下的全部控件。</summary>
        /// <param name="owner">所有者。</param>
        void ReleaseByOwner(object owner);

        /// <summary>驱动所有控件的位置与可见性刷新。需要每帧调用一次。</summary>
        void Tick();
    }

    /// <summary>
    /// 控件生成选项。
    /// </summary>
    /// <remarks>
    /// 位置与可见性都用 <see cref="Func{TResult}"/> 而非直接值，是这里最重要的设计点：
    /// 控件的跟随目标通常每帧都在动，若用值传递就要求调用方自己每帧调用 setter；
    /// 用委托把「怎么算位置」交给控件服务，<see cref="IUIWidgetService.Tick"/> 就能统一驱动，
    /// 调用方只需在生成时描述一次规则。这也让「跟随 3D 物体但偶尔隐藏」这类逻辑不必写在业务 Update 里。
    /// </remarks>
    public sealed class UIWidgetOptions
    {
        /// <summary>目标层 Id。为 null 时使用后端默认控件层。</summary>
        public string? Layer;

        /// <summary>缓存策略。为 null 时使用类型上声明的策略。</summary>
        public UICachePolicy? CachePolicy;

        /// <summary>世界坐标提供者。优先于 <see cref="ScreenPosition"/>。</summary>
        public Func<Vector3>? WorldPosition;

        /// <summary>屏幕坐标提供者。用于「把 3D 坐标投影到屏幕后跟随」的场景。</summary>
        public Func<Vector3>? ScreenPosition;

        /// <summary>屏幕投影使用的相机；为 null 表示屏幕空间直接换算。</summary>
        public Camera? ScreenCamera;

        /// <summary>屏幕坐标的额外像素偏移，常用于让血条浮在头顶上方。</summary>
        public Vector2 ScreenOffset;

        /// <summary>可见性提供者。返回 false 时控件会被隐藏但仍存在于层级中。</summary>
        public Func<bool>? Visibility;

        /// <summary>自定义控件构造器；为 null 时用无参反射构造。</summary>
        public Func<IUIViewHost, UIComponent>? Factory;
    }

    /// <summary>
    /// 控件服务实现。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="UIService"/> 共享同一个 <see cref="UIInstanceCache"/>，因此控件与面板的实例复用策略、
    /// 容量上限、过期规则完全一致 —— 否则同一个资源经两条路径产生的实例会有两套互不知情的生命周期。
    ///
    /// 位置刷新采用「集中式 Tick」而不是给每个控件挂一个 MonoBehaviour：
    /// 集中式只有一个循环，顺序确定、无 GC 压力、也不依赖 Unity 的脚本执行顺序；
    /// 而每个控件一个组件会让「控件数量」直接转化为「每帧回调数量」，控件多时开销明显。
    /// 代价是必须有人每帧调 <see cref="Tick"/>，这个责任由 UI 模块的 Tick 驱动承担。
    ///
    /// 线程约束：全部在主线程调用。只有 <see cref="_disposed"/> 用原子操作保护，
    /// 因为同步/异步两条释放路径可能来自不同线程。
    /// </remarks>
    public sealed class UIWidgetService : IUIWidgetService, IDisposable, IAsyncDisposable
    {
        /// <summary>渲染后端。</summary>
        private readonly IUIBackend _backend;

        /// <summary>与面板服务共享的实例缓存。</summary>
        private readonly UIInstanceCache _cache;

        /// <summary>控件内子控件的绑定工厂。</summary>
        private readonly UIComponentFactory _components = new();

        /// <summary>所有者 → 其名下控件集合。用于按所有者批量回收。</summary>
        private readonly Dictionary<object, HashSet<WidgetEntry>> _byOwner = new(new OwnerComparer());

        /// <summary>全部控件记录，按生成顺序排列。这个顺序同时用作层内排序位。</summary>
        private readonly List<WidgetEntry> _entries = new();

        /// <summary>生成流程的串行化闸门（需要跨 await，因此用信号量）。</summary>
        private readonly SemaphoreSlim _gate = new(1, 1);

        /// <summary>是否已释放。用 int 以支持 <see cref="Interlocked"/>。</summary>
        private int _disposed;

        /// <summary>由 <see cref="UIService"/> 创建，外部不应直接实例化。</summary>
        /// <param name="backend">后端。</param>
        /// <param name="cache">共享缓存。</param>
        internal UIWidgetService(IUIBackend backend, UIInstanceCache cache)
        {
            _backend = backend;
            _cache = cache;
        }

        /// <summary>
        /// 按资源地址异步生成控件。
        /// </summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="address">资源地址。</param>
        /// <param name="owner">所有者。</param>
        /// <param name="options">控件选项。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已激活的控件。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="owner"/> 为 null。</exception>
        /// <exception cref="AggregateException">生成失败且回滚过程中出现额外错误。</exception>
        /// <remarks>
        /// 加载期间持有闸门，理由与面板压栈相同：控件虽然不组成栈，但「同一时刻批量生成多个控件」时
        /// 并发加载会让层内排序位取决于完成顺序，视觉上表现为控件前后关系随机跳动。
        /// </remarks>
        public async Task<T> SpawnAsync<T>(string address, object owner, UIWidgetOptions? options = null, CancellationToken cancellationToken = default)
            where T : UIComponent
        {
            ValidateOwner(owner);
            await _gate.WaitAsync(cancellationToken);
            IUIViewLease? lease = null;
            UIComponent? widget = null;
            WidgetEntry? entry = null;
            try
            {
                ThrowIfDisposed();
                var layer = options?.Layer ?? _backend.DefaultWidgetLayer;
                var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));
                var key = _cache.CreateKey(address, typeof(T), layer);

                // DestroyOnClose 不查缓存：查了也用不上，白付一次加锁成本。
                if (policy != UICachePolicy.DestroyOnClose && _cache.TryRent(key, out lease, out var cachedView))
                {
                    widget = cachedView as T ?? throw new InvalidOperationException($"Cached widget for '{address}' is not a {typeof(T).Name}.");
                }
                else
                {
                    lease = await _backend.InstantiateAsync(address, layer, cancellationToken);

                    // 加载是异步的，期间服务可能已释放或调用方已取消，拿到资源后必须立即复查。
                    ThrowIfDisposed();
                    cancellationToken.ThrowIfCancellationRequested();
                    widget = options?.Factory?.Invoke(lease.Host) ?? Activator.CreateInstance<T>();
                    if (widget is not T)
                        throw new InvalidOperationException($"The widget factory must create a {typeof(T).Name}.");

                    // 先注入工厂再 Attach：OnCreate 里的 BindComponent 依赖它。
                    widget.ComponentFactory = _components;
                    widget.Attach(lease.Host);
                }

                entry = Add(widget, lease, owner, options, policy, key);

                // 先登记再配置：配置过程（含 UpdatePlacement）抛异常时，回滚能通过 entry 找到并摘除记录。
                Configure(entry, activate: true);
                return (T)widget;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                if (entry != null)
                    Remove(entry);

                if (widget != null)
                {
                    try
                    {
                        widget.DestroyView();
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

                ThrowErrors(errors, "The widget spawn failed and was rolled back.");
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// 把控件绑定到已存在的宿主。
        /// </summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="host">已存在的宿主，所有权不属于控件服务。</param>
        /// <param name="owner">所有者。</param>
        /// <param name="options">控件选项。</param>
        /// <returns>已激活的控件。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="owner"/> 或 <paramref name="host"/> 为 null。</exception>
        /// <remarks>
        /// 这个方法不进闸门：整条路径是纯同步的，中间没有 await，主线程调用不可能被打断，
        /// 因此不存在「需要串行化的临界区」。闸门是为跨 await 的流程准备的，滥用只会增加无谓的等待。
        ///
        /// 由于宿主不属于本服务（租约记录里 Lease 为 null），释放时只销毁控件自身，不会去释放宿主 ——
        /// 宿主的所有权在传入方手里，替它释放会导致外部持有失效的引用。
        /// </remarks>
        public T Bind<T>(IUIViewHost host, object owner, UIWidgetOptions? options = null) where T : UIComponent
        {
            ValidateOwner(owner);
            ThrowIfDisposed();
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            UIComponent? widget = null;
            WidgetEntry? entry = null;
            try
            {
                widget = options?.Factory?.Invoke(host) ?? Activator.CreateInstance<T>();
                if (widget is not T)
                    throw new InvalidOperationException($"The widget factory must create a {typeof(T).Name}.");
                widget.ComponentFactory = _components;
                widget.Attach(host);

                var policy = options?.CachePolicy ?? UICachePolicies.Resolve(typeof(T));

                // 用宿主名字当缓存键的地址部分：绑定路径没有资源地址，名字是唯一稳定的标识。
                var key = _cache.CreateKey(host.Name, typeof(T), options?.Layer ?? _backend.DefaultWidgetLayer);
                entry = Add(widget, null, owner, options, policy, key);
                Configure(entry, activate: true);
                return (T)widget;
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
                if (entry != null)
                    Remove(entry);

                if (widget != null)
                {
                    try
                    {
                        widget.DestroyView();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }

                ThrowErrors(errors, "The widget bind failed and was rolled back.");
                throw;
            }
        }

        /// <summary>
        /// 释放单个控件。
        /// </summary>
        /// <param name="widget">要释放的控件。</param>
        /// <exception cref="ArgumentNullException"><paramref name="widget"/> 为 null。</exception>
        /// <remarks>
        /// 找不到记录时静默返回而不是抛异常：控件可能已被 <see cref="ReleaseByOwner"/> 连带释放，
        /// 调用方（通常是控件自身的关闭逻辑）无法可靠地知道这件事，报错只会制造噪音。
        /// </remarks>
        public void Release(UIComponent widget)
        {
            if (widget == null)
                throw new ArgumentNullException(nameof(widget));
            ThrowIfDisposed();

            // 用引用比较：控件可能重写 Equals，值相等不代表是同一个实例。
            var entry = _entries.FirstOrDefault(candidate => ReferenceEquals(candidate.Widget, widget));
            if (entry == null)
                return;

            ReleaseEntry(entry);
        }

        /// <summary>
        /// 释放某个所有者名下的全部控件。
        /// </summary>
        /// <param name="owner">所有者。</param>
        /// <exception cref="ArgumentNullException"><paramref name="owner"/> 为 null。</exception>
        /// <exception cref="AggregateException">部分控件释放失败。</exception>
        /// <remarks>
        /// 遍历前先 <c>ToArray()</c> 复制快照：<see cref="ReleaseEntry"/> 会修改 <c>_byOwner</c> 与 <c>_entries</c>，
        /// 直接遍历原集合会抛「集合已被修改」。
        /// </remarks>
        public void ReleaseByOwner(object owner)
        {
            ValidateOwner(owner);
            ThrowIfDisposed();
            if (!_byOwner.TryGetValue(owner, out var entries))
                return;

            var errors = new List<Exception>();
            foreach (var entry in entries.ToArray())
            {
                try
                {
                    ReleaseEntry(entry);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to release.", errors);
        }

        /// <summary>
        /// 刷新所有控件的位置与可见性。
        /// </summary>
        /// <exception cref="AggregateException">部分控件刷新失败。</exception>
        /// <remarks>
        /// 同样先复制快照：位置委托来自业务代码，理论上可能在里面调用 <see cref="Release"/>，
        /// 那样就会在遍历中修改集合。
        /// 单个控件刷新失败不中断其余控件 —— 位置计算是每帧动作，一个坏控件不应该让所有 HUD 都冻住。
        /// </remarks>
        public void Tick()
        {
            ThrowIfDisposed();
            var errors = new List<Exception>();
            foreach (var entry in _entries.ToArray())
            {
                try
                {
                    UpdatePlacement(entry);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to update.", errors);
        }

        /// <summary>
        /// 同步释放。
        /// </summary>
        /// <remarks>
        /// 若释放任务恰好已经同步完成，就直接把结果（含异常）抛出去，保持同步语义；
        /// 否则退回「发起即忘」并记日志 —— 在主线程上阻塞等待异步释放可能死锁。
        /// </remarks>
        public void Dispose()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var disposal = DisposeAsync();
            if (disposal.IsCompleted)
            {
                // 已完成时用 GetResult 而不是 await，让异常以原始类型冒泡给同步调用方。
                disposal.GetAwaiter().GetResult();
                return;
            }
            _ = ObserveAsync(disposal.AsTask());
        }

        /// <summary>
        /// 异步释放：释放全部控件并清空所有索引。
        /// </summary>
        /// <exception cref="AggregateException">部分控件释放失败。</exception>
        /// <remarks>
        /// 清空索引放在 finally 里：即使某个控件释放抛异常，也不能把记录留在字典里 ——
        /// 否则之后的释放流程会重复处理已经残破的条目。
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            await _gate.WaitAsync();
            var errors = new List<Exception>();
            try
            {
                foreach (var entry in _entries.ToArray())
                {
                    try
                    {
                        ReleaseEntry(entry);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }
            finally
            {
                _entries.Clear();
                _byOwner.Clear();
                _gate.Release();
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more UI widgets failed to release.", errors);
        }

        /// <summary>登记一条控件记录，并挂进所有者索引。</summary>
        /// <param name="widget">控件实例。</param>
        /// <param name="lease">宿主租约；绑定路径为 null。</param>
        /// <param name="owner">所有者。</param>
        /// <param name="options">控件选项，运行时刷新位置时还要用到，因此必须常驻保存。</param>
        /// <param name="policy">缓存策略。</param>
        /// <param name="key">缓存键。</param>
        /// <returns>新建的记录。</returns>
        private WidgetEntry Add(UIComponent widget, IUIViewLease? lease, object owner, UIWidgetOptions? options, UICachePolicy policy, UIInstanceKey key)
        {
            var entry = new WidgetEntry(widget, lease, owner, options, policy, key);
            _entries.Add(entry);
            if (!_byOwner.TryGetValue(owner, out var owned))
            {
                owned = new HashSet<WidgetEntry>();
                _byOwner.Add(owner, owned);
            }
            owned.Add(entry);
            return entry;
        }

        /// <summary>从两个索引里移除记录；某所有者名下再无控件时连键一起删，避免字典无限增长。</summary>
        /// <param name="entry">要移除的记录。</param>
        private void Remove(WidgetEntry entry)
        {
            _entries.Remove(entry);
            if (_byOwner.TryGetValue(entry.Owner, out var owned))
            {
                owned.Remove(entry);
                if (owned.Count == 0)
                    _byOwner.Remove(entry.Owner);
            }
        }

        /// <summary>
        /// 释放一条记录。
        /// </summary>
        /// <param name="entry">要释放的记录。</param>
        /// <remarks>
        /// 先摘记录再释放资源：释放过程会触发控件的销毁回调，回调里若再次调用 <see cref="Release"/>
        /// 会因为记录已不存在而安全返回，避免无限递归。
        ///
        /// 绑定路径（<c>Lease == null</c>）只销毁控件自身，宿主交还给外部所有者；
        /// 生成路径则走缓存，与其他实例共用同一套回收与淘汰规则。
        /// </remarks>
        private void ReleaseEntry(WidgetEntry entry)
        {
            Remove(entry);
            if (entry.Lease == null)
            {
                entry.Widget.DestroyView();
                return;
            }

            _cache.Return(entry.Key, entry.Policy, entry.Lease, entry.Widget);
        }

        /// <summary>
        /// 首次配置控件：设层级、可见、可交互，必要时执行一次位置刷新并激活。
        /// </summary>
        /// <param name="entry">控件记录。</param>
        /// <param name="activate">是否立即激活。目前调用方总是传 true，保留参数是为了让「先配置后激活」的流程可读。</param>
        /// <remarks>
        /// 层内排序位取控件在全集中的索引，即「后生成的控件盖住先生成的」，与大多数 HUD 的直觉一致。
        /// 这里用 <c>IndexOf</c> 是 O(n) 查找，但控件数量通常是个位到几十，换一个「记录自排序位」的字段
        /// 就要在每次移除时维护全部后续项，反而更容易出错。
        /// </remarks>
        private void Configure(WidgetEntry entry, bool activate)
        {
            entry.Widget.Host.SetLayer(entry.Options?.Layer ?? _backend.DefaultWidgetLayer, _entries.IndexOf(entry));
            entry.Widget.Host.SetVisible(true);
            entry.Widget.Host.SetInteractable(true);
            if (activate)
            {
                // 激活前先摆好位置：否则会先在最初始的坐标闪一帧，再跳到目标位置。
                UpdatePlacement(entry);
                entry.Widget.Activate();
            }
        }

        /// <summary>
        /// 按选项里的委托刷新位置与可见性。
        /// </summary>
        /// <param name="entry">控件记录。</param>
        /// <remarks>
        /// 世界坐标优先于屏幕坐标：两者同时提供时，世界坐标是更直接的意图，
        /// 而屏幕坐标通常是「世界坐标投影」的结果，再算一遍既多余又可能因相机变化而不一致。
        /// 可见性最后应用，保证「这一帧不可见」的控件仍然会更新位置，重新可见时不会先闪到旧位置。
        /// </remarks>
        private static void UpdatePlacement(WidgetEntry entry)
        {
            if (entry.Options?.WorldPosition != null)
                entry.Widget.Host.SetWorldPosition(entry.Options.WorldPosition());
            else if (entry.Options?.ScreenPosition != null)
                entry.Widget.Host.SetScreenPosition(entry.Options.ScreenPosition(), entry.Options.ScreenCamera, entry.Options.ScreenOffset);
            if (entry.Options?.Visibility != null)
                entry.Widget.Host.SetVisible(entry.Options.Visibility());
        }

        /// <summary>校验所有者非空。owner 为 null 时批量回收会退化成「无人认领」，等效于泄漏。</summary>
        /// <param name="owner">所有者。</param>
        /// <exception cref="ArgumentNullException"><paramref name="owner"/> 为 null。</exception>
        private static void ValidateOwner(object owner)
        {
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
        }

        /// <summary>释放后拒绝操作。</summary>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(UIWidgetService));
        }

        /// <summary>等待即发即忘的任务并把异常写进日志。</summary>
        /// <param name="task">要观察的任务。</param>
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

        /// <summary>统一抛出收集到的异常：单个原样抛，多个聚合。</summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">聚合说明。</param>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>
        /// 按「引用身份」比较所有者。
        /// </summary>
        /// <remarks>
        /// 必须这样做：owner 通常是业务层的数据对象，很可能重写了 <c>Equals</c>（例如按 Id 判等的实体）。
        /// 一旦用值相等做键，两个不同实例（比如实体的两个快照）就会被当成同一个所有者，
        /// 释放其中一个会连带销毁另一个的控件，表现为「某个血条无故消失」。
        /// </remarks>
        private sealed class OwnerComparer : IEqualityComparer<object>
        {
            /// <summary>用 <see cref="object.ReferenceEquals"/> 判等。</summary>
            /// <param name="x">左值。</param>
            /// <param name="y">右值。</param>
            /// <returns>是否同一个实例。</returns>
            /// <remarks>这里用 <c>new</c> 是必要的：它隐藏了基类返回 bool 的 <c>Equals</c>，避免装箱比较。</remarks>
            public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);

            /// <summary>
            /// 用对象身份哈希。
            /// </summary>
            /// <param name="obj">对象。</param>
            /// <returns>身份哈希值。</returns>
            /// <remarks>
            /// 必须用 <see cref="RuntimeHelpers.GetHashCode"/> 而不是 <c>obj.GetHashCode()</c>：
            /// 后者会调用被重写的哈希实现，与「引用判等」不匹配 ——
            /// 两个值相等但引用不同的对象会得到相同哈希、判等却为 false，字典语义就崩了。
            /// </remarks>
            public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
        }

        /// <summary>一条控件记录。</summary>
        /// <remarks>
        /// 需要保存 <see cref="Options"/> 原件，因为位置/可见性刷新是每帧进行的，
        /// 那些委托只在生成时给了一次。</remarks>
        private sealed class WidgetEntry
        {
            /// <summary>创建一条记录。</summary>
            /// <param name="widget">控件实例。</param>
            /// <param name="lease">宿主租约；绑定路径为 null。</param>
            /// <param name="owner">所有者。</param>
            /// <param name="options">控件选项。</param>
            /// <param name="policy">缓存策略。</param>
            /// <param name="key">缓存键。</param>
            public WidgetEntry(UIComponent widget, IUIViewLease? lease, object owner, UIWidgetOptions? options, UICachePolicy policy, UIInstanceKey key)
            {
                Widget = widget;
                Lease = lease;
                Owner = owner;
                Options = options;
                Policy = policy;
                Key = key;
            }

            /// <summary>控件实例。</summary>
            public UIComponent Widget { get; }

            /// <summary>宿主租约。为 null 表示宿主由外部提供，本服务不负责释放。</summary>
            public IUIViewLease? Lease { get; }

            /// <summary>所有者，决定批量回收的粒度。</summary>
            public object Owner { get; }

            /// <summary>生成时传入的选项，每帧刷新位置时仍需要。</summary>
            public UIWidgetOptions? Options { get; }

            /// <summary>缓存策略。</summary>
            public UICachePolicy Policy { get; }

            /// <summary>缓存键。</summary>
            public UIInstanceKey Key { get; }
        }
    }
}
