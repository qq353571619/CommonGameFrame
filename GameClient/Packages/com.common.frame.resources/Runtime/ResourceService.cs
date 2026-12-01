#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    /// <summary>
    /// 资源服务的默认实现。对上层提供「加载 + 句柄」的稳定契约，对下层编排 <see cref="IResourceProvider"/>，
    /// 并在中间补齐三件事：句柄追踪、统计、以及热更激活时的加载闸门。
    /// </summary>
    /// <remarks>
    /// 三类并发风险在这里被集中处理：
    /// 1) 句柄的双重释放 —— 每个句柄用一个 <see cref="Interlocked"/> 标志保证只释放一次；
    /// 2) 关闭与在途加载竞争 —— 关闭时先置标志，再等待所有在途任务收敛，最后才释放句柄；
    /// 3) 激活期间加载到旧资源 —— 用 <see cref="_loadingSuspended"/> 闸门把加载请求挡在门外。
    ///
    /// 所有公开方法都应在主线程调用；内部的 <see cref="_gate"/> 只保证数据结构的一致性，
    /// 不保证 Provider 的线程安全（Unity 的资产加载本来就要求主线程）。
    /// 服务不可重入初始化：初始化失败后下一次调用会重试，但失败的那次不会留下半可用状态。
    /// </remarks>
    public sealed class ResourceService : IResourceService, IDisposable, IAsyncDisposable
    {
        /// <summary>保护下列所有集合与统计字段的互斥锁。锁的临界区都很短，只做集合操作，不执行用户代码。</summary>
        private readonly object _gate = new();
        /// <summary>
        /// 句柄的创建顺序链表。关闭时逆序遍历即得 LIFO 释放顺序：
        /// 后加载的资源通常依赖先加载的资源，先释放依赖方才能避免「父资源已卸载、子资源还在引用」的悬空访问。
        /// </summary>
        private readonly LinkedList<IResourceHandle> _handleOrder = new();
        /// <summary>句柄到其在链表中的节点。有了它，单个句柄释放时是 O(1) 摘除，而不是线性查找。</summary>
        private readonly Dictionary<IResourceHandle, LinkedListNode<IResourceHandle>> _activeHandles = new();
        /// <summary>
        /// 在途加载任务。激活与关闭都要等它们收敛：
        /// 激活时不等，加载可能带着旧路径落地；关闭时不等，句柄会在 Provider 释放之后才被创建出来。
        /// </summary>
        private readonly HashSet<Task> _pendingLoads = new();
        /// <summary>在途的热更操作任务。关闭时需要一并等待，避免 Provider 在下载中途被释放。</summary>
        private readonly HashSet<Task> _pendingUpdates = new();
        /// <summary>
        /// （key, 类型）维度的引用计数。仅用于统计缓存命中率，不参与实际的资源生命周期管理——
        /// 真正的引用计数由后端 Provider 负责。之所以用元组做键，是因为同一个 key 用不同泛型参数加载
        /// 会被后端当成两次独立请求，统计口径必须与之对齐。
        /// </summary>
        private readonly Dictionary<(string Key, Type Type), int> _references = new();
        /// <summary>底层 Provider。构造后不可更换：换后端意味着重建整个服务。</summary>
        private readonly IResourceProvider _provider;
        /// <summary>
        /// 延迟执行的释放任务。用 <see cref="Lazy{T}"/> 保证「多个线程/多次调用 Dispose 只真正释放一次」，
        /// 并且让异步释放也有一个所有调用方都能 await 的句柄。
        /// </summary>
        private readonly Lazy<Task> _disposeTask;
        /// <summary>Provider 的初始化任务。用于把并发的初始化请求合并成一次。</summary>
        private Task? _initializationTask;
        /// <summary>Provider 是否已初始化完成。与 <see cref="_initializationTask"/> 配合，避免重复进入初始化。</summary>
        private bool _providerInitialized;
        /// <summary>
        /// 加载闸门。热更激活期间置为 true，此时新的加载请求会被立即拒绝（抛 <see cref="ResourceUpdateInProgressException"/>），
        /// 防止玩家在新旧资源混合的状态下拿到不一致的资产。
        /// </summary>
        private bool _loadingSuspended;
        /// <summary>释放标志（0/1）。用 <see cref="Interlocked"/> 读写，让无锁路径也能安全判断。</summary>
        private int _disposed;

        /// <summary>统计快照。服务独占该实例并就地更新，外部只读。</summary>
        public ResourceServiceStats Stats { get; } = new();

        /// <summary>底层 Provider。internal 暴露给热更服务：它需要在同一实例上执行激活与清理。</summary>
        internal IResourceProvider Provider => _provider;

        /// <summary>便利构造：从配置或默认规则创建 Provider。供不经内核容器直接使用服务的场景。</summary>
        public ResourceService()
            : this(ResourceProviderRegistry.CreateDefault())
        {
        }

        /// <summary>以指定 Provider 构造服务。</summary>
        /// <param name="provider">底层实现，不能为 null。</param>
        /// <exception cref="ArgumentNullException">provider 为 null 时抛出。</exception>
        /// <remarks>
        /// 构造函数刻意不触发 Provider 初始化：初始化是异步的，放在构造函数里就无法把异常传给调用方。
        /// 真正的初始化推迟到首次加载或显式的 <see cref="InitializeAsync"/>。
        /// </remarks>
        public ResourceService(IResourceProvider provider)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <inheritdoc />
        /// <remarks>通过 <see cref="RunTrackedLoadAsync"/> 统一登记，因此会受加载闸门与关闭流程约束。</remarks>
        public Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object
            => RunTrackedLoadAsync(() => LoadAssetCoreAsync<T>(key, cancellationToken));

        /// <inheritdoc />
        /// <remarks>实例化同样登记为「资产」句柄，因此会占用 (key, GameObject) 的引用计数。</remarks>
        public Task<IObjectHandle<GameObject>> InstantiateAsync(string key, Transform? parent = null, CancellationToken cancellationToken = default)
            => RunTrackedLoadAsync(() => InstantiateCoreAsync(key, parent, cancellationToken));

        /// <inheritdoc />
        public Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default)
            => RunTrackedLoadAsync(() => LoadSceneCoreAsync(key, mode, cancellationToken));

        /// <summary>
        /// 批量预加载。
        /// </summary>
        /// <param name="keys">待预加载的 key 集合。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>全部加载（成功或失败）结束时完成的任务。</returns>
        /// <exception cref="ArgumentNullException">keys 为 null 时抛出。</exception>
        /// <remarks>
        /// 逐个串行加载且立即释放句柄：串行是为了避免瞬间打满 IO 造成卡顿尖刺，
        /// 立即释放是因为预加载的目的是「让后端把资源读进缓存」，服务自己不需要长期持有。
        /// 用 <c>Distinct</c> 去重：调用方常把配置表里的 key 直接拼起来，重复项很常见。
        /// </remarks>
        public async Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
        {
            if (keys == null)
                throw new ArgumentNullException(nameof(keys));

            // 每次迭代都检查取消：预加载列表可能很长，不能在取消后还傻傻跑完。
            foreach (var key in keys.Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                // using 保证即使加载抛异常，已创建的句柄也会被释放，不留泄漏。
                using var handle = await LoadAssetAsync<Object>(key, cancellationToken);
            }
        }

        /// <summary>
        /// 初始化 Provider。幂等，可并发调用。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。取消只影响本次等待，不影响已发起的初始化。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        /// <remarks>
        /// 初始化任务被缓存，失败的初始化在下一次调用时会被重新发起（<c>IsFaulted</c> 判断），
        /// 这样网络抖动导致的首次失败不会让整个服务永久不可用。
        /// </remarks>
        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task initialization;
            lock (_gate)
            {
                ThrowIfDisposed();
                // 已初始化完成则直接返回，走的是最常见的快路径，不加锁之外的开销。
                if (_providerInitialized)
                    return Task.CompletedTask;

                // 只在「从未开始」或「上次失败」时重建任务；正在进行的初始化会被复用，
                // 保证并发调用方等待的是同一个任务。
                if (_initializationTask == null || _initializationTask.IsFaulted)
                    _initializationTask = InitializeProviderAsync();
                initialization = _initializationTask;
            }
            // 只有等待阶段支持取消：底层初始化已发出，无法真正中断，也不能因为某个调用方取消
            // 就让其他调用方拿不到初始化结果。
            return AsyncUtility.WithCancellation(initialization, cancellationToken);
        }

        /// <summary>异步释放。多次调用返回同一个任务。</summary>
        /// <returns>代表释放完成的 <see cref="ValueTask"/>。</returns>
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>
        /// 同步释放（即发即忘）。异常会记录到日志而不是抛出。
        /// </summary>
        /// <remarks>
        /// 之所以不阻塞等待：在 Unity 主线程上同步等待一个可能包含网络/SDK 调用的释放流程会直接卡死界面，
        /// 甚至因为续体需要主线程而死锁。需要确定性时序的调用方请使用 <see cref="DisposeAsync"/>。
        /// </remarks>
        public void Dispose() => _ = ObserveAsync(DisposeAsync().AsTask());

        /// <summary>
        /// 资产加载的核心实现。顺序固定：校验参数 → 检查释放 → 等待初始化 → 统计命中 → 调后端 → 校验结果 → 登记句柄。
        /// </summary>
        /// <param name="key">资源地址。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <typeparam name="T">资产类型。</typeparam>
        /// <returns>资产句柄。</returns>
        /// <exception cref="ArgumentException">key 为空时抛出。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        /// <exception cref="InvalidOperationException">后端返回了空的资产或空的释放回调时抛出。</exception>
        private async Task<IAssetHandle<T>> LoadAssetCoreAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            // 性能标记：即便这里抛异常，using 也会把这一段计入耗时，便于定位慢加载。
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);
            var cacheKey = (key, typeof(T));
            lock (_gate)
            {
                // 命中判断与统计更新放在同一把锁里，避免两个并发请求都记成 miss 导致命中率失真。
                if (_references.TryGetValue(cacheKey, out var count) && count > 0)
                    Stats.CacheHits++;
                else
                    Stats.CacheMisses++;
            }

            // 这里不做并发合并：后端（Addressables / YooAsset）自身就有请求去重，
            // 在服务层再加一层只会让取消语义变复杂（一个调用方取消不该影响其他调用方）。
            var lease = await _provider.LoadAssetAsync<T>(key, cancellationToken);
            // 后端契约要求必须给出释放回调。缺失就意味着资源永远无法卸载，属于实现缺陷，直接失败比默默泄漏好。
            if (lease.Release == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned an asset lease without a release callback for '{key}'.");
            // 资产为空同样属于契约违例。注意这里必须先 Release 再抛：
            // 后端可能已经登记了引用计数，不释放会留下无法回收的句柄。
            if (lease.Asset == null)
            {
                lease.Release();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' did not produce a {typeof(T).Name} for '{key}'.");
            }

            var assetHandle = new AssetHandle<T>(this, key, lease);
            // Track 返回 false 说明服务在「加载完成」与「登记句柄」之间被释放了。
            // 此时句柄没有进入追踪表，必须由创建者立即释放，否则会绕过关闭流程泄漏。
            if (!Track(assetHandle, typeof(T), isAsset: true))
            {
                lease.Release();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return assetHandle;
        }

        /// <summary>
        /// 实例化的核心实现。与 <see cref="LoadAssetCoreAsync{T}"/> 流程一致，
        /// 差别在于结果必须是 <see cref="GameObject"/>，且释放语义包含销毁实例。
        /// </summary>
        /// <param name="key">预制体地址。</param>
        /// <param name="parent">父节点，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实例句柄。</returns>
        private async Task<IObjectHandle<GameObject>> InstantiateCoreAsync(string key, Transform? parent, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);

            var lease = await _provider.InstantiateAsync(key, parent, cancellationToken);
            if (lease.Release == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned an instance lease without a release callback for '{key}'.");
            if (lease.Asset == null)
            {
                lease.Release();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' did not produce a GameObject for '{key}'.");
            }

            var instanceHandle = new InstanceHandle(this, key, lease);
            // isAsset: true —— 实例化同样会占用底层对预制体资产的引用计数，
            // 若不计入，激活时可能在实例还在场景里时就卸载了预制体。
            if (!Track(instanceHandle, typeof(GameObject), isAsset: true))
            {
                lease.Release();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return instanceHandle;
        }

        /// <summary>
        /// 场景加载的核心实现。
        /// </summary>
        /// <param name="key">场景地址。</param>
        /// <param name="mode">加载模式。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>场景句柄。</returns>
        /// <remarks>
        /// 场景与资产的区别在于卸载必须异步，因此失败回滚也用 <c>await lease.Unload()</c> 而不是同步释放。
        /// 显式检查 <see cref="Scene.IsValid"/>：场景加载被取消或失败时后端可能返回默认场景而不报错，
        /// 若不加判断，调用方会拿到一个空场景句柄并在后续操作里以更难理解的方式崩溃。
        /// </remarks>
        private async Task<ISceneHandle> LoadSceneCoreAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            using var marker = PerformanceMarkers.ResourceLoad.Auto();
            ValidateKey(key);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            await InitializeAsync(cancellationToken);

            var lease = await _provider.LoadSceneAsync(key, mode, cancellationToken);
            if (lease.Unload == null)
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' returned a scene lease without an unload callback for '{key}'.");
            if (!lease.Scene.IsValid())
            {
                await lease.Unload();
                throw new InvalidOperationException($"Resource backend '{_provider.Backend}' produced an invalid scene for '{key}'.");
            }

            var sceneHandle = new SceneHandle(this, key, lease);
            // isAsset: false —— 场景单独计一类统计，且场景名不参与资产引用计数（两者 key 空间可能重叠）。
            // 登记失败时走 UnloadAsync 而不是 Dispose：Dispose 是即发即忘的，会把未完成的卸载丢在关闭流程之外。
            if (!Track(sceneHandle, typeof(Scene), isAsset: false))
            {
                await sceneHandle.UnloadAsync();
                throw new ObjectDisposedException(nameof(ResourceService));
            }
            return sceneHandle;
        }

        /// <summary>
        /// 把一次加载包装成受追踪的任务：先做闸门检查，再把任务登记到 <see cref="_pendingLoads"/>。
        /// </summary>
        /// <param name="operation">真正的加载逻辑。</param>
        /// <typeparam name="T">结果类型。</typeparam>
        /// <returns>结果任务。</returns>
        /// <remarks>
        /// 用 <see cref="TaskCompletionSource{T}"/> 而不是直接返回 <paramref name="operation"/> 的 Task，
        /// 是为了能在「任务登记」与「任务完成」之间插入计数与清理逻辑，同时保证异常不会被丢弃。
        /// </remarks>
        private Task<T> RunTrackedLoadAsync<T>(Func<Task<T>> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                // 已释放：不抛异常而是返回一个失败任务，让调用方以统一的方式处理（能 await 到）。
                // 这里不能直接 throw，否则调用点需要同时处理同步异常与异步异常两套路径。
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(ResourceService)));
                    return completion.Task;
                }
                // 热更激活中：同样返回失败任务。用专用异常类型，调用方能精确识别并决定是否重试。
                if (_loadingSuspended)
                {
                    completion.SetException(new ResourceUpdateInProgressException());
                    return completion.Task;
                }
                // 登记的是 completion.Task 而不是 operation 的 Task：
                // 等待方需要的正是「完成信号」，而 completion 的完成时机涵盖了统计与清理。
                _pendingLoads.Add(completion.Task);
                Stats.TotalLoads++;
                Stats.PendingLoads = _pendingLoads.Count;
            }

            // 即发即忘地启动：异常由 CompleteTrackedLoadAsync 捕获后转交给 completion，
            // 因此这里不会产生未观察的异常。
            _ = CompleteTrackedLoadAsync(operation(), completion);
            return completion.Task;
        }

        /// <summary>
        /// 收敛一次受追踪加载：无论成功、取消还是失败，都要先把任务从待处理集合摘除，再回填结果。
        /// </summary>
        /// <param name="operation">加载任务。</param>
        /// <param name="completion">对外的完成任务源。</param>
        /// <returns>无返回值的完成任务。</returns>
        /// <remarks>
        /// 顺序不能颠倒：必须先摘除再 SetResult，否则等待方的续体会在集合里看到自己这条已完成的记录，
        /// 关闭流程可能因此永远等不到「集合清空」。
        /// </remarks>
        private async Task CompleteTrackedLoadAsync<T>(Task<T> operation, TaskCompletionSource<T> completion)
        {
            try
            {
                var result = await operation;
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                }
                // 成功路径用 SetResult：此时 completion 一定还未完成，Set 是安全的。
                completion.SetResult(result);
            }
            catch (OperationCanceledException exception)
            {
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                    Stats.CanceledLoads++;
                }
                // 取消路径用 TrySetCanceled：等待方可能同时通过其它途径（例如父任务取消）完成了任务。
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    _pendingLoads.Remove(completion.Task);
                    Stats.PendingLoads = _pendingLoads.Count;
                    Stats.FailedLoads++;
                }
                // 失败路径同样用 SetException：与成功路径对称，此时 completion 必然未完成。
                completion.SetException(exception);
            }
        }

        /// <summary>
        /// 登记一次热更操作。与 <see cref="RunTrackedLoadAsync{T}"/> 的区别是它不检查加载闸门——
        /// 热更本身就是闸门的持有者，不能自己把自己挡住。
        /// </summary>
        /// <param name="operation">热更操作。</param>
        /// <typeparam name="T">结果类型。</typeparam>
        /// <returns>结果任务。</returns>
        internal Task<T> RunUpdateAsync<T>(Func<Task<T>> operation)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_disposed != 0)
                {
                    completion.SetException(new ObjectDisposedException(nameof(ResourceService)));
                    return completion.Task;
                }
                // 只登记不计数：热更任务不计入加载统计，避免污染 CacheHits / FailedLoads 这类业务指标。
                _pendingUpdates.Add(completion.Task);
            }

            _ = CompleteUpdateAsync(operation(), completion);
            return completion.Task;
        }

        /// <summary>
        /// 开启一次热更激活的临界区：关闭加载闸门，等待在途加载收敛，并确认没有活跃句柄。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>可释放的作用域，释放即重新打开闸门。</returns>
        /// <exception cref="InvalidOperationException">已有另一次激活在进行中时抛出。</exception>
        /// <exception cref="ResourceUpdateException">仍存在活跃句柄时抛出（错误码 <see cref="ResourceUpdateErrorCode.ActiveResources"/>）。</exception>
        /// <remarks>
        /// 为什么必须先关闸门再等在途加载：先等的话，等待期间新请求会源源不断地进来，永远等不完。
        /// 关闸后已经没有新请求，既有请求的长度是有限的。
        /// 活跃句柄检查是热更安全性的底线——如果玩家正看着某个资产，切换版本后旧引用会变成孤儿，
        /// 后续访问会得到已卸载对象。
        /// </remarks>
        internal async Task<IDisposable> BeginActivationAsync(CancellationToken cancellationToken)
        {
            await InitializeAsync(cancellationToken);
            Task[] pendingLoads;
            var activationStarted = false;
            try
            {
                lock (_gate)
                {
                    ThrowIfDisposed();
                    if (_loadingSuspended)
                        throw new InvalidOperationException("Another resource activation is already in progress.");
                    _loadingSuspended = true;
                    activationStarted = true;
                    // 在锁内做快照，避免遍历时集合被并发修改。
                    pendingLoads = _pendingLoads.ToArray();
                }

                if (pendingLoads.Length > 0)
                    await AsyncUtility.WithCancellation(Task.WhenAll(pendingLoads), cancellationToken);

                lock (_gate)
                {
                    ThrowIfDisposed();
                    // 这里用 ActiveResources 错误码而不是直接抛 InvalidOperationException，
                    // 让上层能把它和「已有激活在进行中」区分开，后者属于程序错误，前者属于可重试的用户行为。
                    if (_activeHandles.Count != 0)
                        throw new ResourceUpdateException(
                            ResourceUpdateErrorCode.ActiveResources,
                            $"Release all {_activeHandles.Count} active resource handles before activating content.");
                }
                return new ActivationScope(this);
            }
            catch
            {
                // 任何一步失败都要把闸门放回去，否则服务会永久拒绝加载。
                // 注意只有「闸门确实被本方法关上」时才需要回滚，否则会误开别人持有的闸门。
                if (activationStarted)
                {
                    lock (_gate)
                        _loadingSuspended = false;
                }
                throw;
            }
        }

        /// <summary>收敛一次热更操作：回填结果并摘除登记。</summary>
        /// <param name="operation">热更操作。</param>
        /// <param name="completion">对外的完成任务源。</param>
        /// <typeparam name="T">结果类型。</typeparam>
        /// <returns>无返回值的完成任务。</returns>
        private async Task CompleteUpdateAsync<T>(Task<T> operation, TaskCompletionSource<T> completion)
        {
            try
            {
                completion.SetResult(await operation);
            }
            catch (OperationCanceledException exception)
            {
                completion.TrySetCanceled(exception.CancellationToken);
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
            // 摘除放在 finally：即使 SetResult 抛出（理论上不会，但异常处理路径上可能被包装），
            // 也不能让任务永远留在集合里阻塞关闭。
            finally
            {
                lock (_gate)
                    _pendingUpdates.Remove(completion.Task);
            }
        }

        /// <summary>
        /// 释放主流程。顺序固定：置标志 → 等初始化 → 等在途加载 → 等在途热更 → 逆序释放句柄 → 释放 Provider → 清统计。
        /// </summary>
        /// <returns>释放完成的任务。</returns>
        /// <exception cref="AggregateException">任一环节失败时抛出，但所有环节都会被执行。</exception>
        /// <remarks>
        /// 先置 <see cref="_disposed"/> 再等待：标志一置，就不会再有新的加载/热更被登记进集合，
        /// 等待才可能收敛。这个顺序是关闭流程正确性的关键。
        /// 所有等待都吞掉异常：失败已经通过各自的 Task 报告给调用方，这里等待只是为了让资源在释放前收敛，
        /// 不是为了再次报告错误。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            Task? initialization;
            Task[] pendingLoads;
            Task[] pendingUpdates;
            lock (_gate)
            {
                // 置位与快照在同一把锁里完成，保证「此后再无新任务进入集合」与「快照包含全部未完成任务」两个事实同时成立。
                _disposed = 1;
                initialization = _initializationTask;
                pendingLoads = _pendingLoads.ToArray();
                pendingUpdates = _pendingUpdates.ToArray();
            }

            if (initialization != null)
            {
                try
                {
                    await initialization;
                }
                catch
                {
                    // Initialization failures are reported to their callers.
                }
            }

            // 若初始化还在跑，等它结束：Provider 的初始化可能已分配了内部资源，必须等它收敛才能 Dispose。
            if (pendingLoads.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pendingLoads);
                }
                catch
                {
                    // Load failures are reported to their callers; awaiting them here observes every task.
                }
            }

            if (pendingUpdates.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pendingUpdates);
                }
                catch
                {
                    // Update failures are reported to their callers; awaiting observes every task.
                }
            }

            IResourceHandle[] handles;
            lock (_gate)
                // 逆序（LIFO）释放：后创建的资源可能依赖先创建的资源，先释放依赖方是唯一安全的顺序。
                // 复制成数组是为了不持锁遍历——句柄的 Dispose 会回调 Untrack 再次获取 _gate（不可重入）。
                handles = _handleOrder.Reverse().ToArray();

            var errors = new List<Exception>();
            foreach (var handle in handles)
            {
                try
                {
                    // 场景必须走异步卸载，其余句柄走同步 Dispose。
                    if (handle is ISceneHandle sceneHandle)
                        await sceneHandle.UnloadAsync();
                    else
                        handle.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                // Provider 最后释放：此时所有句柄都已归还，引用计数应为 0。
                await _provider.DisposeAsync();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            lock (_gate)
            {
                // 清空所有集合，避免释放后的实例仍持有句柄引用（会延长资产生命周期，也让诊断面板显示假数据）。
                // Stats.IsInitialized 归位，便于面板显示「已关闭」而不是停留在 true。
                _references.Clear();
                _pendingLoads.Clear();
                _pendingUpdates.Clear();
                Stats.PendingLoads = 0;
                Stats.IsInitialized = false;
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more resources failed during disposal.", errors);
        }

        /// <summary>
        /// 登记一个新创建的句柄。
        /// </summary>
        /// <param name="handle">句柄。</param>
        /// <param name="assetType">资产类型，参与引用计数键。</param>
        /// <param name="isAsset">true 表示计入资产统计与引用计数；false 表示场景。</param>
        /// <returns>登记成功返回 true；服务已释放返回 false，调用方必须自行释放句柄。</returns>
        /// <remarks>
        /// 返回值而不是抛异常：调用方此刻已经持有资源，抛异常会让「释放」这段清理代码被跳过。
        /// </remarks>
        internal bool Track(IResourceHandle handle, Type assetType, bool isAsset)
        {
            lock (_gate)
            {
                if (_disposed != 0)
                    return false;
                // 同时登记到字典与链表：字典负责 O(1) 摘除，链表负责保持创建顺序。
                _activeHandles.Add(handle, _handleOrder.AddLast(handle));
                if (isAsset)
                {
                    var cacheKey = (handle.Key, assetType);
                    _references[cacheKey] = _references.TryGetValue(cacheKey, out var count) ? count + 1 : 1;
                    Stats.ActiveAssetHandles++;
                    if (handle is IObjectHandle<GameObject>)
                        Stats.ActiveObjectHandles++;
                }
                else if (handle is ISceneHandle)
                {
                    Stats.ActiveSceneHandles++;
                }
                return true;
            }
        }

        /// <summary>
        /// 注销句柄并回退统计。
        /// </summary>
        /// <param name="handle">句柄。</param>
        /// <param name="assetType">资产类型。</param>
        /// <remarks>
        /// 对未登记过的句柄静默返回：句柄的 Dispose 与服务的批量释放可能对同一个句柄各调一次，
        /// 这里必须幂等，否则关闭阶段会因为「重复注销」而抛异常并中断后续释放。
        /// 统计用 <see cref="Math.Max"/> 夹到 0：即便出现计数偏差，也不能让面板显示负数。
        /// </remarks>
        internal void Untrack(IResourceHandle handle, Type assetType)
        {
            lock (_gate)
            {
                if (!_activeHandles.Remove(handle, out var node))
                    return;
                _handleOrder.Remove(node);
                // 场景不参与 (key, 类型) 引用计数，提前返回。
                if (handle is ISceneHandle)
                {
                    Stats.ActiveSceneHandles = Math.Max(0, Stats.ActiveSceneHandles - 1);
                    return;
                }

                var cacheKey = (handle.Key, assetType);
                if (_references.TryGetValue(cacheKey, out var count))
                {
                    if (count <= 1)
                        _references.Remove(cacheKey);
                    else
                        _references[cacheKey] = count - 1;
                }
                Stats.ActiveAssetHandles = Math.Max(0, Stats.ActiveAssetHandles - 1);
                if (handle is IObjectHandle<GameObject>)
                    Stats.ActiveObjectHandles = Math.Max(0, Stats.ActiveObjectHandles - 1);
            }
        }

        /// <summary>
        /// 等待一个任务并吞掉异常（记录到日志）。供即发即忘的调用方使用。
        /// </summary>
        /// <param name="task">待观察的任务。</param>
        /// <returns>无返回值的完成任务。</returns>
        /// <remarks>
        /// <c>ConfigureAwait(false)</c> 是必须的：这里不需要回到主线程，
        /// 强制回主线程会在主线程被阻塞时形成死锁。
        /// </remarks>
        internal static async Task ObserveAsync(Task task)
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

        /// <summary>
        /// 真正的 Provider 初始化。
        /// </summary>
        /// <returns>初始化完成的任务。</returns>
        /// <remarks>
        /// 传 <see cref="CancellationToken.None"/>：初始化一旦开始就必须跑完，
        /// 半初始化的 Provider 既不能安全使用也不能安全释放。取消只作用于等待方。
        /// 成功后置 <see cref="_providerInitialized"/>，让后续调用走快路径。
        /// </remarks>
        private async Task InitializeProviderAsync()
        {
            await _provider.InitializeAsync(CancellationToken.None);
            lock (_gate)
            {
                _providerInitialized = true;
                Stats.IsInitialized = true;
            }
        }

        /// <summary>已释放则抛 <see cref="ObjectDisposedException"/>。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ResourceService));
        }

        /// <summary>校验资源 key 非空。</summary>
        /// <param name="key">待校验的 key。</param>
        /// <exception cref="ArgumentException">key 为 null、空串或全空白时抛出。</exception>
        private static void ValidateKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new ArgumentException("A resource key is required.", nameof(key));
        }

        /// <summary>
        /// 激活作用域的释放令牌。持有它期间加载被禁止，Dispose 即恢复。
        /// </summary>
        /// <remarks>
        /// 单独成类型而不是让调用方手动调用「结束激活」，是为了能配合 <c>using</c>，
        /// 保证激活失败或抛异常时闸门一定被打开。
        /// </remarks>
        private sealed class ActivationScope : IDisposable
        {
            /// <summary>所属服务，用于访问其闸门。</summary>
            private readonly ResourceService _owner;
            /// <summary>释放标志（0/1），保证闸门只被打开一次。</summary>
            private int _disposed;

            /// <summary>构造作用域。</summary>
            /// <param name="owner">所属服务。</param>
            public ActivationScope(ResourceService owner) => _owner = owner;

            /// <summary>释放作用域并重新打开加载闸门。重复调用无副作用。</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                // 直接访问 owner 的私有锁字段：嵌套类天然拥有对外部类私有成员的访问权，
                // 这样不必为「开闸」再额外暴露一个 internal 方法。
                lock (_owner._gate)
                    _owner._loadingSuspended = false;
            }
        }

        /// <summary>
        /// 资产句柄实现。持有后端租约，Dispose 时先归还引用再注销追踪。
        /// </summary>
        /// <typeparam name="T">资产类型，需与加载时指定的泛型参数一致。</typeparam>
        private sealed class AssetHandle<T> : IAssetHandle<T> where T : Object
        {
            /// <summary>所属服务，用于注销追踪。</summary>
            private readonly ResourceService _owner;
            /// <summary>后端租约，是实际引用计数的持有者。</summary>
            private readonly ResourceAssetLease<T> _lease;
            /// <summary>释放标志（0/1）。</summary>
            private int _released;

            /// <summary>构造句柄。</summary>
            /// <param name="owner">所属服务。</param>
            /// <param name="key">资源地址。</param>
            /// <param name="lease">后端租约。</param>
            public AssetHandle(ResourceService owner, string key, ResourceAssetLease<T> lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            /// <summary>资源地址。</summary>
            public string Key { get; }
            /// <summary>资产对象。</summary>
            public T Asset => _lease.Asset;
            /// <summary>是否已释放。</summary>
            public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>
            /// 释放资产。幂等。
        /// </summary>
        /// <remarks>
            /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 而不是先读后写：后者在并发释放时会让两次调用都进入释放逻辑，
            /// 导致后端引用计数被减两次，资产被提前卸载。
            /// 先 Release 再 Untrack 且用 finally 包住：即便 Release 抛异常，追踪表也必须被清理，
            /// 否则服务关闭时会再次释放这个已经失效的句柄。
        /// </remarks>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                try
                {
                    _lease.Release();
                }
                finally
                {
                    _owner.Untrack(this, typeof(T));
                }
            }
        }

        /// <summary>实例句柄实现。与资产句柄结构一致，区别是暴露 <see cref="Instance"/> 并承担销毁职责。</summary>
        private sealed class InstanceHandle : IObjectHandle<GameObject>
        {
            /// <summary>所属服务。</summary>
            private readonly ResourceService _owner;
            /// <summary>后端租约。</summary>
            private readonly ResourceAssetLease<GameObject> _lease;
            /// <summary>释放标志（0/1）。</summary>
            private int _released;

            /// <summary>构造句柄。</summary>
            /// <param name="owner">所属服务。</param>
            /// <param name="key">预制体地址。</param>
            /// <param name="lease">后端租约。</param>
            public InstanceHandle(ResourceService owner, string key, ResourceAssetLease<GameObject> lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            /// <summary>资源地址。</summary>
            public string Key { get; }
            /// <summary>实例化出来的 <see cref="GameObject"/>。</summary>
            public GameObject Instance => _lease.Asset;
            /// <summary>是否已释放。释放后实例已被销毁。</summary>
            public bool IsReleased => Volatile.Read(ref _released) != 0;

            /// <summary>销毁实例并释放引用。幂等。</summary>
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) != 0)
                    return;
                try
                {
                    _lease.Release();
                }
                finally
                {
                    _owner.Untrack(this, typeof(GameObject));
                }
            }
        }

        /// <summary>
        /// 场景句柄实现。场景卸载是异步的且必须幂等：
        /// 多次调用 <see cref="UnloadAsync"/> 都返回同一个任务，保证卸载只发生一次。
        /// </summary>
        private sealed class SceneHandle : ISceneHandle
        {
            /// <summary>所属服务。</summary>
            private readonly ResourceService _owner;
            /// <summary>后端场景租约。</summary>
            private readonly ResourceSceneLease _lease;
            /// <summary>保护 <see cref="_unloadTask"/> 的锁，保证并发调用只启动一次卸载。</summary>
            private readonly object _gate = new();
            /// <summary>卸载任务。首次调用时创建，之后复用。</summary>
            private Task? _unloadTask;
            /// <summary>释放标志（0/1）。</summary>
            private int _released;

            /// <summary>构造句柄。</summary>
            /// <param name="owner">所属服务。</param>
            /// <param name="key">场景地址。</param>
            /// <param name="lease">后端场景租约。</param>
            public SceneHandle(ResourceService owner, string key, ResourceSceneLease lease)
            {
                _owner = owner;
                Key = key;
                _lease = lease;
            }

            /// <summary>资源地址。</summary>
            public string Key { get; }
            /// <summary>已加载的场景。</summary>
            public Scene Scene => _lease.Scene;
            /// <summary>是否已请求卸载（不代表卸载已完成）。</summary>
            public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>
            /// 卸载场景。并发调用返回同一个任务。
        /// </summary>
            /// <returns>卸载完成的任务。</returns>
        /// <remarks>
            /// 标志位在锁内、创建任务之前就置位：这样即使 <c>UnloadCoreAsync</c> 同步执行到一半，
            /// 外部看到的 <see cref="IsReleased"/> 也已经变成 true，不会误判为「还能用」。
        /// </remarks>
            public Task UnloadAsync()
            {
                lock (_gate)
                {
                    if (_unloadTask != null)
                        return _unloadTask;
                    Volatile.Write(ref _released, 1);
                    _unloadTask = UnloadCoreAsync();
                    return _unloadTask;
                }
            }

        /// <summary>
            /// 同步释放接口。这里不等待卸载完成，仅发起卸载。
        /// </summary>
        /// <remarks>
            /// 场景卸载无法同步完成，硬等会阻塞主线程而场景卸载本身又需要主线程推进，必然死锁。
            /// 需要确定性时序的调用方应直接 await <see cref="UnloadAsync"/>。
        /// </remarks>
            public void Dispose() => _ = ResourceService.ObserveAsync(UnloadAsync());

            /// <summary>真正的卸载逻辑：调用租约并注销追踪。</summary>
            /// <returns>卸载完成的任务。</returns>
            private async Task UnloadCoreAsync()
            {
                // 卸载失败也必须注销追踪：场景此时已不可用，留在追踪表里只会在关闭时被二次卸载。
                try
                {
                    await _lease.Unload();
                }
                finally
                {
                    _owner.Untrack(this, typeof(Scene));
                }
            }
        }
    }
}
