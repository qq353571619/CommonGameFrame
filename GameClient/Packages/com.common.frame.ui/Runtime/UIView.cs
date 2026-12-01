#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Frame.UI
{
    /// <summary>
    /// 所有可视化对象的机械生命周期基类：创建、激活、回收、销毁，以及父子层级关系。
    /// </summary>
    /// <remarks>
    /// 这个类只负责「机械」部分，不含任何业务语义（业务语义在 <see cref="UIPanel"/> 与 <see cref="UIComponent"/> 里）。
    /// 之所以把生命周期做成 <c>Attach → (Activate/Deactivate)* → Recycle* → Destroy</c> 这一套显式状态机而不是
    /// 依赖 Unity 的 <c>Awake/OnEnable/OnDisable/OnDestroy</c> 回调，是因为 UI 实例会被缓存池复用：
    /// 复用时的「再次启用」与 Unity 的第一次 Awake 在时机上完全不同，靠引擎回调无法区分。
    ///
    /// 三条硬性不变量（整个包都依赖它们）：
    /// <list type="number">
    /// <item>一个实例只能 Attach 一次。要换宿主只能销毁重建，否则 <see cref="Host"/> 指向会飘。</item>
    /// <item><see cref="IsActive"/> 只反映「逻辑上是否激活」，即使宿主调用失败也会按逻辑值更新，
    /// 让后续修复操作有明确的状态依据。</item>
    /// <item>所有多步操作都收集异常后聚合抛出，保证中途某一步失败不会让后续清理被跳过。</item>
    /// </list>
    ///
    /// 线程约束：非线程安全，必须全部在 Unity 主线程调用。
    /// </remarks>
    public abstract class UIView : IDisposable
    {
        /// <summary>子视图列表。父节点拥有子节点的生命周期，销毁/回收时递归处理。</summary>
        private readonly List<UIView> _children = new();

        /// <summary><see cref="Children"/> 的只读包装缓存。延迟创建，避免每次访问都分配一个包装对象。</summary>
        private IReadOnlyList<UIView>? _childrenView;

        /// <summary>宿主视图。Attach 之前为 null，因此 <see cref="Host"/> 会抛异常而不是返回空。</summary>
        private IUIViewHost? _host;

        /// <summary>父视图。为 null 表示处于游离状态（尚未挂到任何父节点）。</summary>
        private UIView? _parent;

        /// <summary>是否已执行过创建流程。用于强制「一个实例只创建一次」。</summary>
        private bool _created;

        /// <summary>是否已销毁。销毁后所有操作都拒绝。</summary>
        private bool _destroyed;

        /// <summary>逻辑激活态（已叠加父节点状态后的结果）。</summary>
        private bool _active;

        /// <summary>自身期望的激活态（不含父节点影响）。与 <see cref="_active"/> 分开，才能实现「父节点关闭后重新打开时恢复原子节点状态」。</summary>
        private bool _selfActive = true;

        /// <summary>是否已被回收进池子。回收后仍可被 Activate 重新唤醒，因此与 <see cref="_destroyed"/> 是两个概念。</summary>
        private bool _recycled;

        /// <summary>控件工厂。由 <see cref="UIService"/> 或 <see cref="UIWidgetService"/> 在 Attach 前注入，供 <see cref="BindComponent{T}"/> 使用。</summary>
        internal UIComponentFactory? ComponentFactory { get; set; }

        /// <summary>宿主视图。</summary>
        /// <exception cref="InvalidOperationException">尚未 Attach 到宿主。</exception>
        /// <remarks>
        /// 这里抛异常而不是返回 null，是因为视图一旦创建就必然有宿主；
        /// 若允许返回 null，所有调用点都要写判空，而「视图没有宿主」在逻辑上根本不该出现。
        /// </remarks>
        public IUIViewHost Host => _host ?? throw new InvalidOperationException("The view has not been attached to a host.");

        /// <summary>子视图只读列表。首次访问时创建包装并缓存。</summary>
        public IReadOnlyList<UIView> Children => _childrenView ??= _children.AsReadOnly();

        /// <summary>是否已完成创建流程。</summary>
        public bool IsCreated => _created;

        /// <summary>当前是否处于激活态。</summary>
        public bool IsActive => _active;

        /// <summary>是否已销毁。销毁不可逆。</summary>
        public bool IsDestroyed => _destroyed;

        /// <summary>是否已被回收进池。注意：回收不等于销毁，实例仍可能被重新激活。</summary>
        public bool IsRecycled => _recycled;

        /// <summary>该视图类型的默认缓存策略。默认读类型上的 <see cref="UICachePolicyAttribute"/>。</summary>
        public virtual UICachePolicy CachePolicy => UICachePolicies.Resolve(GetType());

        /// <summary>
        /// 把视图绑定到宿主并执行创建流程。
        /// </summary>
        /// <param name="host">宿主视图，不可为 null。</param>
        /// <exception cref="InvalidOperationException">实例已经创建过。</exception>
        /// <exception cref="ObjectDisposedException">实例已销毁。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="host"/> 为 null。</exception>
        /// <remarks>
        /// 只允许创建一次：缓存池复用的是「同一个实例上的同一份宿主」，若允许重复 Attach，
        /// 旧宿主的资源就会失去归属而泄漏。需要换宿主时必须走 <c>DestroyView</c> 再新建。
        /// <c>_created</c> 在 <see cref="OnCreate"/> 之前置位，这样子类在 OnCreate 里调用 SetActive 等
        /// 依赖「已创建」判定的方法时不会被自己拦住。
        /// </remarks>
        internal void Attach(IUIViewHost host)
        {
            if (_created)
                throw new InvalidOperationException("A view instance can only be created once.");
            if (_destroyed)
                throw new ObjectDisposedException(GetType().Name);

            _host = host ?? throw new ArgumentNullException(nameof(host));
            _created = true;
            OnCreate();
        }

        /// <summary>
        /// 设置自身期望的激活态，并按父节点状态计算最终结果。
        /// </summary>
        /// <param name="active">期望的激活态。</param>
        /// <exception cref="ObjectDisposedException">实例已销毁。</exception>
        /// <exception cref="InvalidOperationException">实例尚未创建。</exception>
        /// <remarks>
        /// 记的是「期望值」而不是直接改 <see cref="_active"/>：父节点处于关闭状态时，
        /// 子节点即使期望激活也必须保持不激活；等父节点重新打开时，要靠这个期望值把子节点恢复回来。
        /// 这是缓存池能正确工作的前提 —— 否则一次「父关子」之后，子节点的意图就永久丢失了。
        /// </remarks>
        public void SetActive(bool active)
        {
            ThrowIfDestroyed();
            if (!_created)
                throw new InvalidOperationException("The view must be created before it can be activated.");

            _selfActive = active;

            // 用父节点的当前状态作为上界，保证「父未激活则子一定不激活」。
            var errors = new List<Exception>();
            UpdateActiveState(parentActive: _parent?.IsActive ?? true, errors);
            ThrowLifecycleErrors(errors);
        }

        /// <summary>
        /// 由框架调用：把视图设为「期望激活」并立即生效，同时清除回收标记。
        /// </summary>
        /// <exception cref="ObjectDisposedException">实例已销毁。</exception>
        /// <remarks>
        /// 与 <see cref="SetActive"/> 的区别在于两处，都是缓存池需要的：
        /// 一是忽略当前父节点状态（<c>parentActive: true</c>），因为出池时视图就是从池子里摘出来独立启用的；
        /// 二是强制重置 <see cref="_selfActive"/> 与 <see cref="_recycled"/>，避免复用的实例带着上一次的关闭状态醒来。
        /// </remarks>
        internal void Activate()
        {
            ThrowIfDestroyed();
            _selfActive = true;
            PrepareActivation();
            var errors = new List<Exception>();
            UpdateActiveState(parentActive: true, errors);
            ThrowLifecycleErrors(errors);
        }

        /// <summary>
        /// 由框架调用：把视图置为非激活。
        /// </summary>
        /// <remarks>
        /// 未创建或已销毁时静默返回而不是抛异常：这条路径常出现在「缓存归还失败后清理」的收尾代码里，
        /// 此时对象状态本就不确定，再抛异常只会掩盖真正的原因。
        /// 注意这里不改 <see cref="_selfActive"/>：这是「被父节点连带关闭」，不是「自己要求关闭」，
        /// 保留原意图，父节点重新激活时才能一起恢复。
        /// </remarks>
        internal void Deactivate()
        {
            if (!_created || _destroyed)
                return;

            var errors = new List<Exception>();
            UpdateActiveState(parentActive: false, errors);
            ThrowLifecycleErrors(errors);
        }

        /// <summary>
        /// 由框架调用：把视图及其全部子视图标记为已回收，执行 <see cref="OnRecycle"/>。
        /// </summary>
        /// <remarks>
        /// 回收前先递归关闭激活态，是为了让子类在 <see cref="OnRecycle"/> 里能安全地清理与「运行中」相关的资源
        /// （解绑定时器、注销事件），而不是先丢引用再回头发现回调还在触发。
        /// 异常全部收集后统一抛出：即使某个子节点回收失败，其余节点也必须被回收，否则池子里会留下半残留的实例。
        /// </remarks>
        internal void Recycle()
        {
            if (!_created || _destroyed || _recycled)
                return;

            var errors = new List<Exception>();
            try
            {
                // 先关激活态再回收：让子类在 OnRecycle 里看到的是「已停止」的世界。
                UpdateActiveState(parentActive: false, errors);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 子先于父回收：子节点可能持有父节点的引用，父节点尚未失效时处理更安全。
            foreach (var child in _children)
            {
                try
                {
                    child.Recycle();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                OnRecycle();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 标记放在最后：只有整个回收流程走完（哪怕有异常），才算真正进入回收态。
            _recycled = true;
            ThrowLifecycleErrors(errors);
        }

        /// <summary>销毁视图。等价于 <see cref="DestroyView"/>，满足 <see cref="IDisposable"/> 约定。</summary>
        public void Dispose() => DestroyView();

        /// <summary>
        /// 由框架调用：销毁视图及其全部子视图，执行 <see cref="OnDestroy"/>。
        /// </summary>
        /// <remarks>
        /// 「未创建就销毁」的情况被特殊处理成直接置位返回：此时没有宿主、没有 OnCreate 分配的资源，
        /// 调用 OnDestroy 反而会让子类在字段未初始化的状态下运行清理逻辑。
        /// 顺序上先递归子节点、再调 <see cref="OnDestroy"/>，保证父节点清理时子节点的资源已经归还完毕。
        /// </remarks>
        internal void DestroyView()
        {
            if (_destroyed)
                return;
            if (!_created)
            {
                _destroyed = true;
                return;
            }

            var errors = new List<Exception>();
            UpdateActiveState(parentActive: false, errors);
            foreach (var child in _children)
            {
                try
                {
                    child.DestroyView();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                OnDestroy();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 先走完所有回调再置位，子类的 OnDestroy 里仍可安全读取销毁前的状态。
            _destroyed = true;
            ThrowLifecycleErrors(errors);
        }

        /// <summary>
        /// 把子视图挂到当前视图下，并同步激活状态。
        /// </summary>
        /// <param name="child">要挂载的子视图。</param>
        /// <exception cref="ArgumentNullException"><paramref name="child"/> 为 null。</exception>
        /// <exception cref="InvalidOperationException">父或子状态不允许挂载，或子节点已有父节点。</exception>
        /// <remarks>
        /// 这里做了大量前置校验而不是「尽力而为」，因为挂载关系的错误一旦落地就会污染整棵树的销毁顺序，
        /// 表现为资源泄漏或「销毁了两次」这类极难定位的问题。宁可在这里直接报错。
        ///
        /// 挂载成功后立刻按父节点状态同步子节点；若同步过程抛异常，必须把关系回滚干净 ——
        /// 半挂载的子节点既不会被父节点释放（因为已移出列表），也不会被调用方释放（因为异常已抛）。
        /// </remarks>
        internal void AddChild(UIView child)
        {
            if (child == null)
                throw new ArgumentNullException(nameof(child));
            if (!_created || _destroyed)
                throw new InvalidOperationException("Children can only be added to a live view.");
            if (!child._created || child._destroyed)
                throw new InvalidOperationException("Children must be created and live before they are attached.");
            if (_children.Contains(child))
                throw new InvalidOperationException("The child view is already attached.");
            if (child._parent != null)
                throw new InvalidOperationException("The child view already has a parent.");

            child._parent = this;
            _children.Add(child);
            var errors = new List<Exception>();

            // 用父节点的实际激活态作为上界，让「父已关闭时挂入的子节点」立刻处于关闭态。
            child.UpdateActiveState(_active, errors);
            if (errors.Count == 0)
                return;

            // 回滚：先从父子关系中摘除，再按「游离视图」的语义恢复子节点。
            _children.Remove(child);
            child._parent = null;
            var restoreErrors = new List<Exception>();

            // 传 parentActive: true 表示没有父节点约束，子节点按自己的 _selfActive 决定状态 ——
            // 否则一个游离视图会因为「父亲已死」而永远无法被启用。
            child.UpdateActiveState(parentActive: true, restoreErrors);
            errors.AddRange(restoreErrors);
            ThrowLifecycleErrors(errors);
        }

        /// <summary>
        /// 清除整棵子树的回收标记，为出池做准备。
        /// </summary>
        /// <remarks>
        /// 必须递归：子节点在回收时也被标记为已回收，若只清自己，
        /// 子节点上的 <see cref="Recycle"/> 会因为「已回收」判定而直接返回，导致它的 OnRecycle 里解绑的事件再也绑不回来。
        /// </remarks>
        private void PrepareActivation()
        {
            _recycled = false;
            foreach (var child in _children)
                child.PrepareActivation();
        }

        /// <summary>
        /// 状态机的核心：根据「父是否激活」与「自身是否期望激活」计算最终状态，并在变化时驱动回调。
        /// </summary>
        /// <param name="parentActive">父节点上界。游离视图传 true。</param>
        /// <param name="errors">异常收集器。回调抛出的异常都记录在这里，由调用方统一抛出。</param>
        /// <remarks>
        /// 启用与禁用采用不同的传播顺序，这不是随意选择的：
        /// <list type="bullet">
        /// <item>启用时「父先子后」—— 子节点的 OnEnable 常常要读父节点的尺寸、层级或已初始化好的数据模型；
        /// 若先启用子节点，这些信息还不存在。</item>
        /// <item>禁用时「子先父后」—— 子节点的 OnDisable 往往还要通过父节点注销监听、
        /// 归还到父节点管理的容器里；父节点若先失效，这些收尾动作就找不到目标了。</item>
        /// </list>
        /// <see cref="_active"/> 的赋值位置也随之不同，目的都是让回调执行期间读到的状态自洽。
        /// </remarks>
        private void UpdateActiveState(bool parentActive, List<Exception> errors)
        {
            var nextActive = parentActive && _selfActive;
            if (_active != nextActive)
            {
                if (nextActive)
                {
                    // 先置位再调宿主与 OnEnable：OnEnable 内部可能触发重入（例如动态挂入子控件并查询本节点状态），
                    // 此时 IsActive 必须已经是 true，否则重入逻辑会做出错误判断。
                    _active = true;

                    // 出池激活时同时清回收标记，保证 OnEnable 里读到的 IsRecycled 是 false。
                    _recycled = false;
                    try
                    {
                        _host!.SetActive(true);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    try
                    {
                        OnEnable();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                else
                {
                    // 子先父后：见方法注释。
                    foreach (var child in _children)
                        child.UpdateActiveState(parentActive: false, errors);
                    try
                    {
                        _host!.SetActive(false);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    // 即使宿主调用失败也把逻辑状态置为 false：
                    // 逻辑状态必须可信，否则后续所有基于 IsActive 的判断都会错到底。
                    _active = false;
                    try
                    {
                        OnDisable();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    // 已经手动递归过子节点，直接返回，避免落到下面再遍历一次。
                    return;
                }
            }

            // 走到这里有两种情况：状态刚由关变开，或状态本来就没变。
            // 后者也要继续下发，因为子节点的期望态可能在这期间被单独改过，需要按新的上界重算。
            foreach (var child in _children)
                child.UpdateActiveState(nextActive, errors);
        }

        /// <summary>
        /// 按子节点路径绑定一个控件实例，并挂到当前视图下。
        /// </summary>
        /// <typeparam name="T">控件类型。</typeparam>
        /// <param name="childPath">相对当前宿主的子节点路径。</param>
        /// <param name="create">自定义构造器；为 null 时用无参反射构造。</param>
        /// <returns>已绑定的控件实例。</returns>
        /// <exception cref="InvalidOperationException">控件工厂未注入，或路径不存在。</exception>
        /// <remarks>
        /// 这是业务侧绑定「界面内固定子控件」的标准入口。
        /// 工厂由外部注入而不是每个视图自带，是为了让整个 UI 服务共用同一套绑定逻辑与失败回滚策略。
        /// </remarks>
        protected T BindComponent<T>(string childPath, Func<T>? create = null) where T : UIComponent
        {
            var factory = ComponentFactory ?? throw new InvalidOperationException("The component factory is not configured.");
            return factory.Bind(this, childPath, create);
        }

        /// <summary>创建回调。此时宿主已就绪、<see cref="Host"/> 可安全访问，适合在此查找子节点、初始化控件。</summary>
        protected virtual void OnCreate() { }

        /// <summary>启用回调。可能被多次调用（缓存池复用），因此必须是幂等的。</summary>
        protected virtual void OnEnable() { }

        /// <summary>禁用回调。可能被多次调用，注意与 <see cref="OnRecycle"/> 的分工：这里只停逻辑，不归还资源。</summary>
        protected virtual void OnDisable() { }

        /// <summary>回收回调。表示实例即将进池，应在此把自身状态恢复到「像新的一样」。</summary>
        protected virtual void OnRecycle() { }

        /// <summary>销毁回调。最后一次释放机会，此后实例不可再用。</summary>
        protected virtual void OnDestroy() { }

        /// <summary>销毁后拒绝操作，给出明确异常而不是静默忽略。</summary>
        private void ThrowIfDestroyed()
        {
            if (_destroyed)
                throw new ObjectDisposedException(GetType().Name);
        }

        /// <summary>把收集到的生命周期异常统一抛出：单个原样抛，多个聚合成 <see cref="AggregateException"/>。</summary>
        /// <param name="errors">异常列表。</param>
        private static void ThrowLifecycleErrors(List<Exception> errors)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more UI lifecycle callbacks failed.", errors);
        }
    }
}
