#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>内核启动完成事件。订阅方可据此开始加载首个 UI 或进入主菜单。</summary>
    public readonly struct KernelReady
    {
        public KernelReady(double unscaledTime) => UnscaledTime = unscaledTime;

        /// <summary>内核就绪时刻的真实时间戳（秒），便于和启动日志对齐。</summary>
        public double UnscaledTime { get; }
    }

    /// <summary>内核已完全停止事件。此时所有模块已关闭，服务容器已释放。</summary>
    public readonly struct KernelStopped
    {
        public KernelStopped(double unscaledTime) => UnscaledTime = unscaledTime;

        /// <summary>内核停止时刻的真实时间戳（秒），可用于统计本次运行时长。</summary>
        public double UnscaledTime { get; }
    }

    /// <summary>
    /// 应用前后台切换事件。移动端切后台后网络与帧循环都会受影响，
    /// 业务层通常需要据此断线重连或暂停计时。
    /// </summary>
    public readonly struct ApplicationStateChanged
    {
        public ApplicationStateChanged(bool isPaused, bool isFocused)
        {
            IsPaused = isPaused;
            IsFocused = isFocused;
        }

        /// <summary>是否处于暂停（切后台）状态。</summary>
        public bool IsPaused { get; }

        /// <summary>窗口是否拥有焦点。</summary>
        public bool IsFocused { get; }
    }

    /// <summary>内核生命周期状态。</summary>
    public enum KernelState
    {
        /// <summary>刚创建，尚未启动。</summary>
        Created,

        /// <summary>正在启动：解析模块图、注册并初始化模块。</summary>
        Bootstrapping,

        /// <summary>启动完成，Tick 正常驱动。</summary>
        Running,

        /// <summary>正在关闭：逆序关闭模块。</summary>
        Stopping,

        /// <summary>已停止。可再次 <see cref="BootstrapAsync(IReadOnlyList{ModuleDescriptor}, CancellationToken)"/> 重启。</summary>
        Stopped
    }

    /// <summary>
    /// 框架内核。持有服务容器、事件总线、Tick 调度器与游戏时钟四件核心基建，
    /// 并按依赖顺序驱动所有模块的完整生命周期。
    /// </summary>
    /// <remarks>
    /// 采用单例是因为内核本身就是进程级唯一的基础设施，且启动时机早于任何模块。
    /// 但业务代码不应直接依赖 <see cref="Instance"/>，而应通过构造注入拿到具体服务接口。
    /// </remarks>
    public sealed class CommonKernel
    {
        /// <summary>保护内核状态位的同步锁。启动与关闭可能来自不同线程。</summary>
        private readonly object _gate = new();

        /// <summary>服务容器。每次重启都会重建。</summary>
        private ServiceContainer _services = null!;

        /// <summary>事件总线。跨重启保留，避免订阅方需要重新注册。</summary>
        private EventBus _events = null!;

        /// <summary>Tick 调度器。</summary>
        private TickDispatcher _ticks = null!;

        /// <summary>游戏时钟。</summary>
        private GameClock _clock = null!;

        /// <summary>本次启动解析出的模块（已按初始化顺序排列）。</summary>
        private IReadOnlyList<IModule> _modules = Array.Empty<IModule>();

        /// <summary>
        /// 已完成初始化的模块。关闭时按此列表逆序处理。
        /// 只记录「已经初始化过」的模块，保证启动中途失败时也能正确回滚。
        /// </summary>
        private readonly List<IModule> _initializedModules = new();

        /// <summary>当前生命周期状态。</summary>
        private KernelState _state;

        /// <summary>正在进行的关闭任务。用于合并并发的关闭请求。</summary>
        private Task? _shutdownTask;

        /// <summary>最近一次失败发生在哪个模块上。排查启动问题时第一个该看的信息。</summary>
        private string? _lastFailedModuleId;

        /// <summary>私有构造：只允许通过 <see cref="Instance"/> 获取。</summary>
        private CommonKernel()
        {
            // 先建好四件核心基建，让内核在 Created 状态下就能被解析。
            ResetCoreServices();

            // 应用退出时兜底关闭，避免模块资源泄漏、存档丢失。
            Application.quitting += OnApplicationQuitting;
        }

        /// <summary>
        /// 重建核心服务。启动与重启时调用，确保上一次运行残留的服务实例不会串到下一次。
        /// </summary>
        private void ResetCoreServices()
        {
            // 旧容器先释放，否则会漏掉上一次运行的服务资源。
            _services?.Dispose();
            _services = new ServiceContainer();

            // 事件总线只在首次创建时初始化：订阅关系跨重启保留。
            _events ??= new EventBus();

            // Tick 调度器与时钟每次都重建 —— 它们绑定单次运行周期。
            _ticks = new TickDispatcher();
            _clock = new GameClock();

            // 把容器自身注册进去，模块才能在工厂里继续解析其他服务。
            _services.RegisterFactory<IServiceRegistry>(() => _services);
            _services.RegisterFactory<IServiceResolver>(() => _services);

            // 事件总线是共享实例：所有权归内核，容器不负责释放。
            _services.RegisterSharedInstance<IEventBus>(_events);

            // Tick 调度器既以接口形式（供模块注册 Tickable）暴露，也以具体类型暴露（供内核驱动）。
            _services.RegisterInstance<ITickable>(_ticks);
            _services.RegisterFactory<TickDispatcher>(() => _ticks);

            // 时钟注册后立即挂到调度器上，保证它是最先更新时间的对象。
            _services.RegisterInstance<GameClock>(_clock);
            _ticks.Register(_clock);
        }

        /// <summary>内核单例。</summary>
        public static CommonKernel Instance { get; } = new();

        /// <summary>当前生命周期状态。</summary>
        public KernelState State => _state;

        /// <summary>是否处于运行态。Tick 只在运行态才分发。</summary>
        public bool IsRunning => _state == KernelState.Running;

        /// <summary>服务解析器视图。</summary>
        public IServiceResolver Services => _services;

        /// <summary>Tick 调度器。</summary>
        public TickDispatcher Ticks => _ticks;

        /// <summary>游戏时钟。</summary>
        public GameClock Clock => _clock;

        /// <summary>最近失败的模块 Id；启动正常时为 null。</summary>
        public string? LastFailedModuleId => _lastFailedModuleId;

        /// <summary>事件总线。internal 暴露：只允许框架内部发布内核事件，业务方通过订阅使用。</summary>
        internal IEventBus Events => _events;

        /// <summary>解析服务的快捷方式，等价于 <c>Services.Resolve&lt;T&gt;()</c>。</summary>
        public T Resolve<T>() where T : class => _services.Resolve<T>();

        /// <summary>尝试解析服务的快捷方式。</summary>
        public bool TryResolve<T>(out T service) where T : class => _services.TryResolve(out service);

        /// <summary>用模块目录资产启动内核。</summary>
        public Task BootstrapAsync(ModuleCatalog catalog, CancellationToken cancellationToken = default)
        {
            if (catalog == null)
                throw new ArgumentNullException(nameof(catalog));
            return BootstrapAsync(catalog.Modules, cancellationToken);
        }

        /// <summary>
        /// 启动内核：校验状态 → 解析模块图 → 挂载驱动器 → 逐模块注册服务 → 逐模块初始化 → 进入 Running。
        /// </summary>
        /// <param name="modules">模块描述清单，顺序无关。</param>
        /// <param name="cancellationToken">启动取消令牌。取消会触发已初始化模块的回滚。</param>
        public async Task BootstrapAsync(IReadOnlyList<ModuleDescriptor> modules, CancellationToken cancellationToken = default)
        {
            if (modules == null)
                throw new ArgumentNullException(nameof(modules));

            using var marker = PerformanceMarkers.KernelBootstrap.Auto();

            // ---- 阶段一：状态校验与模块图解析。全部在锁内，保证并发调用时只有一个能进入启动流程 ----
            lock (_gate)
            {
                // 上一次关闭还没结束，此时重建服务会与关闭线程抢资源。
                if (_state == KernelState.Stopped && _shutdownTask is { IsCompleted: false })
                    throw new InvalidOperationException("Kernel shutdown is still in progress.");

                // 只允许从「未启动」或「已停止」开始，避免重复启动或启动中再启动。
                if (_state is not (KernelState.Created or KernelState.Stopped))
                    throw new InvalidOperationException($"Kernel cannot bootstrap from state '{_state}'.");

                // 重启：重建容器、调度器、时钟。
                if (_state == KernelState.Stopped)
                    ResetCoreServices();

                _shutdownTask = null;
                _lastFailedModuleId = null;
                _state = KernelState.Bootstrapping;

                try
                {
                    // 先挂驱动器再解析模块：确保解析阶段写入的日志已有主线程上下文。
                    KernelDriver.Attach(this);

                    // 拓扑排序 + 实例化。任一步失败都会走到 catch 做状态回滚。
                    _modules = ModuleGraph.Resolve(modules);
                }
                catch
                {
                    // 回滚到一个「干净且可重试」的状态：Stopped，模块清空，驱动器卸载。
                    _state = KernelState.Stopped;
                    _modules = Array.Empty<IModule>();
                    try
                    {
                        KernelDriver.Detach(this);
                    }
                    catch (Exception detachException)
                    {
                        // 卸载失败不能覆盖原始异常，记录后继续向外抛原始异常。
                        Debug.LogException(detachException);
                    }
                    throw;
                }
            }

            // ---- 阶段二：注册与初始化。在锁外执行，因为模块内部可能耗时或异步 ----
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // 第一轮：全部模块先注册服务。
                // 分两轮而不是「注册一个初始化一个」，是为了让后初始化的模块也能解析到先注册的服务，
                // 避免模块初始化顺序影响可用性。
                foreach (var module in _modules)
                {
                    // 记录当前正在处理的模块，抛异常时能直接定位到是谁。
                    _lastFailedModuleId = module.Id;
                    module.ConfigureServices(_services);
                }
                _lastFailedModuleId = null;

                // 第二轮：按拓扑顺序逐个初始化。
                foreach (var module in _modules)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // 先加入「已初始化」列表再执行初始化：
                    // 即使 InitializeAsync 抛异常，该模块也可能已分配了部分资源，关闭时仍需被处理。
                    _initializedModules.Add(module);
                    _lastFailedModuleId = module.Id;
                    await module.InitializeAsync(_services, cancellationToken);
                    _lastFailedModuleId = null;
                }

                // 最后一次检查：取消发生在全部初始化之后，就不应再宣布启动成功。
                cancellationToken.ThrowIfCancellationRequested();

                lock (_gate)
                    _state = KernelState.Running;

                // 状态切到 Running 之后再发事件，订阅方收到时即可安全使用所有服务。
                _events.Publish(new KernelReady(_clock.UnscaledTime));
            }
            catch (Exception exception)
            {
                try
                {
                    // 启动失败必须回滚：把已经初始化的模块逆序关掉，否则会残留半个可用的框架。
                    // allowBootstrapping: true —— 允许在 Bootstrapping 状态下执行关闭。
                    await BeginShutdownAsync(CancellationToken.None, allowBootstrapping: true);
                }
                catch (Exception shutdownException)
                {
                    // 回滚本身失败时只记录，不能盖掉真正的启动异常。
                    Debug.LogException(shutdownException);
                }

                Debug.LogException(exception);
                throw;
            }
        }

        /// <summary>关闭内核并等待完成。</summary>
        public Task ShutdownAsync(CancellationToken cancellationToken = default)
            => BeginShutdownAsync(cancellationToken, allowBootstrapping: false);

        /// <summary>
        /// 发起关闭。设计成「同步决策 + 异步执行」：在锁内确定是否真的需要关闭、
        /// 谁负责执行，然后把实际工作抛给后台任务，保证并发调用只执行一次关闭。
        /// </summary>
        private Task BeginShutdownAsync(CancellationToken cancellationToken, bool allowBootstrapping)
        {
            TaskCompletionSource<bool> completion;
            lock (_gate)
            {
                // 关闭进行中：直接复用同一个任务，调用方一起等。
                if (_state == KernelState.Stopped && _shutdownTask is { IsCompleted: false })
                    return _shutdownTask!;

                // 从未启动或已停止：无事可做。
                if (_state is KernelState.Created or KernelState.Stopped)
                    return Task.CompletedTask;

                // 启动途中被要求关闭（非失败回滚场景）：拒绝，
                // 否则会和启动流程的 await 交错，导致模块状态错乱。正确做法是取消启动令牌。
                if (_state == KernelState.Bootstrapping && !allowBootstrapping)
                    return Task.FromException(new InvalidOperationException("Cancel the bootstrap token before requesting shutdown."));

                // 已有关闭任务在跑。
                if (_shutdownTask != null)
                    return _shutdownTask;

                _state = KernelState.Stopping;

                // 先把「表示关闭过程的 Task」占好位，后来者能立刻拿到同一个句柄。
                completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _shutdownTask = completion.Task;
            }

            // 锁外启动实际关闭流程，避免在持锁状态下执行用户代码。
            _ = RunShutdownAsync(completion, cancellationToken);
            return completion.Task;
        }

        /// <summary>发起关闭但不等待（即发即忘），异常会记录到日志。</summary>
        public void Shutdown()
        {
            _ = ObserveShutdownAsync(ShutdownAsync());
        }

        /// <summary>等待关闭完成并吞掉异常，供即发即忘的调用方使用。</summary>
        private async Task ObserveShutdownAsync(Task shutdown)
        {
            try
            {
                await shutdown;
            }
            catch (Exception exception)
            {
                // 即发即忘的场景没有调用方能接收异常，只能落日志。
                Debug.LogException(exception);
            }
        }

        /// <summary>把关闭结果写回 <paramref name="completion"/>，让所有等待者得到统一结论。</summary>
        private async Task RunShutdownAsync(TaskCompletionSource<bool> completion, CancellationToken cancellationToken)
        {
            try
            {
                await ShutdownCoreAsync(cancellationToken);
                completion.TrySetResult(true);
            }
            catch (Exception exception)
            {
                // 用 Try：并发路径可能已经设置过结果。
                completion.TrySetException(exception);
            }
        }

        /// <summary>转发应用前后台状态。由 <see cref="KernelDriver"/> 的 Unity 回调调用。</summary>
        public void PublishApplicationState(bool isPaused, bool isFocused)
            => _events.Publish(new ApplicationStateChanged(isPaused, isFocused));

        /// <summary>
        /// 关闭主流程。顺序固定：逆序关闭模块 → 恢复时间缩放 → 置 Stopped → 卸载驱动器 → 发事件 → 释放容器。
        /// </summary>
        private async Task ShutdownCoreAsync(CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.KernelShutdown.Auto();

            lock (_gate)
            {
                // 已经关了就直接返回，保证幂等。
                if (_state == KernelState.Stopped)
                    return;
                _state = KernelState.Stopping;
            }

            // 收集所有异常而不是遇错即停：关闭阶段每个模块都必须有机会释放资源。
            var errors = new List<Exception>();

            // 先抓住容器引用：关闭过程中若有人重启内核，_services 会被替换，这里仍要释放旧的那一个。
            var servicesToDispose = _services;

            // 标记驱动器是否已成功卸载，避免 finally 里重复卸载。
            var driverDetached = false;
            var stoppedAt = 0d;

            try
            {
                // 逆序关闭：最后初始化的模块最先关闭，符合依赖方向（依赖者先死，被依赖者后死）。
                for (var index = _initializedModules.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        await _initializedModules[index].ShutdownAsync(cancellationToken);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                _initializedModules.Clear();
                _modules = Array.Empty<IModule>();

                // 恢复时间缩放，否则下次启动可能一进去就是暂停状态。
                try
                {
                    _clock.SetPaused(false);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                lock (_gate)
                {
                    _state = KernelState.Stopped;

                    // 置空关闭任务，允许后续重启。
                    _shutdownTask = null;

                    // 在写状态的同时取时间戳，保证事件里的时间与状态切换时刻一致。
                    stoppedAt = _clock.UnscaledTime;
                }

                // 模块都关完了才能卸载驱动器：卸载后 Tick 不再分发。
                driverDetached = true;
                try
                {
                    KernelDriver.Detach(this);
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                try
                {
                    _events.Publish(new KernelStopped(stoppedAt));
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }

                // 最后释放容器：此时已无模块使用服务，可以安全 Dispose。
                try
                {
                    servicesToDispose.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            finally
            {
                // 兜底：无论上面在哪一步异常跳出，都不能把内核卡在 Stopping 状态。
                lock (_gate)
                {
                    if (_state == KernelState.Stopping)
                    {
                        _state = KernelState.Stopped;
                        _shutdownTask = null;
                    }
                }

                // 正常路径已卸载过，这里只处理异常跳出导致驱动器残留的情况。
                if (!driverDetached)
                {
                    try
                    {
                        KernelDriver.Detach(this);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
            }

            // 所有清理都跑完之后再统一报告失败，让调用方知道哪些模块关闭出了问题。
            if (errors.Count > 0)
                throw new AggregateException("One or more modules failed during shutdown.", errors);
        }

        /// <summary>应用退出时的兜底关闭。此路径不等待，只保证调用已发起。</summary>
        private void OnApplicationQuitting() => Shutdown();
    }
}
