#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Resources
{
    /// <summary>
    /// 资源热更服务的默认实现。负责把「检查 → 下载 → 激活 → 清理」编排成一条可恢复的流水线，
    /// 并保证任何一步失败都不会破坏当前可用的版本。
    /// </summary>
    /// <remarks>
    /// 核心不变量是<b>「指针最后改」</b>：磁盘上的状态文件只在两步改两次——
    /// 一次写入 PendingActivation（表示「正在激活，可能半途而废」），一次写入最终状态。
    /// 中途崩溃时，下次启动看到 PendingActivation 就能识别出「上次没激活完」，于是回退到 Previous 并清理残留。
    ///
    /// 两把锁分工明确：<see cref="_gate"/> 只保护内存字段（临界区极短），
    /// <see cref="_operationGate"/> 串行化整个业务流程（可能持续几分钟）。
    /// 绝不能在持有 <see cref="_operationGate"/> 的路径里再去等同一把信号量——它不可重入，会直接死锁。
    ///
    /// 所有公开接口都通过 <see cref="RunAsync{T}"/> 进入：它同时完成「登记到资源服务」与「取信号量」两件事，
    /// 保证关闭流程能等到所有进行中的热更收敛。
    /// </remarks>
    public sealed class ResourceUpdateService : IResourceUpdateService, IAsyncDisposable
    {
        /// <summary>保护内存状态字段（<see cref="_state"/>、<see cref="_latest"/>、<see cref="_available"/> 等）的互斥锁。</summary>
        private readonly object _gate = new();
        /// <summary>串行化整个业务流程的信号量。用信号量而非 lock，因为临界区里要 await 网络与 IO。</summary>
        private readonly SemaphoreSlim _operationGate = new(1, 1);
        /// <summary>资源服务。用于在激活/清理期间关闭加载闸门，以及登记在途热更任务。</summary>
        private readonly ResourceService _resources;
        /// <summary>资源 Provider。用于读取后端类型，做清单校验与已知版本登记。</summary>
        private readonly IResourceProvider _provider;
        /// <summary>热更 Provider。后端未实现该接口时为 null，此时所有热更入口都会报 UnsupportedBackend。</summary>
        private readonly IResourceUpdateProvider? _updateProvider;
        /// <summary>配置副本。构造时克隆，之后运行期不再受 ScriptableObject 改动影响。</summary>
        private readonly ResourceUpdateConfig _config;
        /// <summary>状态持久化器。路径在构造时按「后端 + 包名」确定。</summary>
        private readonly ResourceUpdateStateStore _stateStore;
        /// <summary>延迟释放任务，保证并发 Dispose 只执行一次。</summary>
        private readonly Lazy<Task> _disposeTask;
        /// <summary>当前持久化状态的内存镜像。与磁盘不一致的窗口只存在于激活过程中的一小段时间。</summary>
        private ResourceUpdateState _state = new();
        /// <summary>最近一次检查得到的远端清单，作为「不传 manifest」时的默认下载目标。</summary>
        private ResourceVersionManifest? _latest;
        /// <summary>已准备完成、可被激活的清单。下载成功后填充，激活成功后依然保留。</summary>
        private ResourceVersionManifest? _available;
        /// <summary>
        /// 本次会话见过的所有版本，按 <see cref="ReleaseKey"/> 索引。
        /// 清理缓存时把它当作「已知清单」传给后端，后端才能判断哪些文件仍可能被引用。
        /// </summary>
        private readonly Dictionary<string, ResourceVersionManifest> _knownReleases = new(StringComparer.Ordinal);
        /// <summary>最近一次对外发布的快照。读取方拿到的都是这个不可变引用的拷贝。</summary>
        private ResourceUpdateSnapshot _snapshot;
        /// <summary>是否已完成初始化。初始化是幂等的，重复调用直接返回。</summary>
        private bool _initialized;
        /// <summary>释放标志（0/1）。用 <see cref="Volatile"/> 读写，保证跨线程可见性。</summary>
        private int _disposed;

        /// <summary>构造热更服务。</summary>
        /// <param name="resources">资源服务，不能为 null。</param>
        /// <param name="provider">资源 Provider，必须与资源服务使用的是同一个实例。</param>
        /// <param name="config">热更配置，为 null 时使用默认配置（默认是关闭状态）。</param>
        /// <exception cref="ArgumentNullException">任一必需参数为 null 时抛出。</exception>
        /// <exception cref="ArgumentException">provider 与资源服务的 Provider 不是同一实例时抛出。</exception>
        /// <remarks>
        /// 强制要求两者是同一个 Provider：热更改的是 Provider 的读取根目录，
        /// 若资源服务用的是另一个实例，激活后玩家仍会读到旧资源，表现为「热更成功但没生效」，
        /// 这类问题排查成本极高，因此在构造期就拦住。
        /// </remarks>
        public ResourceUpdateService(ResourceService resources, IResourceProvider provider, ResourceUpdateConfig? config = null)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            if (!ReferenceEquals(resources.Provider, provider))
                throw new ArgumentException("Resource update service must use the resource service's provider.", nameof(provider));
            // 克隆配置：配置对象来自 ScriptableObject，运行期仍可能被编辑器修改。
            _config = (config ?? new ResourceUpdateConfig()).Clone();
            // 用 as 而不是强制转换：后端可以只实现加载接口，不具备热更能力。
            _updateProvider = provider as IResourceUpdateProvider;
            _stateStore = new ResourceUpdateStateStore(provider.Backend, GetPackageName(provider));
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
            // 构造期就注入配置，保证后续 Restore/Prepare 能拿到并发数与超时等参数。
            _updateProvider?.Configure(_config);
            // 先给一个 Idle 快照：订阅方可能在 Initialize 之前就读 Snapshot，不能让它拿到 default 结构体。
            _snapshot = CreateSnapshot(ResourceUpdatePhase.Idle, ResourceUpdateProgress.Default, null);
        }

        /// <inheritdoc />
        /// <remarks>加锁取引用，保证读到的是某次完整发布的快照，而不是字段更新到一半的中间态。</remarks>
        public ResourceUpdateSnapshot Snapshot
        {
            get
            {
                lock (_gate)
                    return _snapshot;
            }
        }

        /// <inheritdoc />
        /// <remarks>
        /// 事件在锁外触发：订阅方常在回调里反过来读 <see cref="Snapshot"/> 或调用其它方法，
        /// 持锁触发会立刻死锁。<see cref="SetSnapshot"/> 里还会捕获订阅方异常，
        /// 保证一个写坏的 UI 回调不会打断热更流程本身。
        /// </remarks>
        public event EventHandler<ResourceUpdateSnapshot>? StateChanged;

        /// <inheritdoc />
        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => RunAsync(() => InitializeCoreAsync(cancellationToken));

        /// <inheritdoc />
        public Task<ResourceUpdateCheckResult> CheckForUpdatesAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => CheckCoreAsync(progress, cancellationToken));

        /// <inheritdoc />
        public Task<ResourceUpdateResult> DownloadAsync(
            ResourceVersionManifest? manifest = null,
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => DownloadCoreAsync(manifest, progress, cancellationToken));

        /// <inheritdoc />
        /// <remarks>公开入口不允许降级，降级只由 <see cref="RollbackCoreAsync"/> 走内部路径发起。</remarks>
        public Task<ResourceUpdateResult> ActivateAsync(
            ResourceVersionManifest? manifest = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => ActivateCoreAsync(manifest, allowDowngrade: false, cancellationToken));

        /// <inheritdoc />
        public Task<ResourceUpdateResult> UpdateAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => UpdateCoreAsync(progress, cancellationToken));

        /// <inheritdoc />
        public Task<ResourceUpdateResult> RollbackAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => RunAsync(() => RollbackCoreAsync(progress, cancellationToken));

        /// <inheritdoc />
        public Task ClearCacheAsync(CancellationToken cancellationToken = default)
            => RunAsync(() => ClearCacheCoreAsync(cancellationToken));

        /// <inheritdoc />
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>
        /// 初始化。校验配置 → 读取并校验本地状态 → 在加载闸门下恢复后端读取路径 → 按需触发首次检查。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <exception cref="ResourceUpdateException">配置非法时抛出（错误码 ConfigurationInvalid）。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        /// <remarks>
        /// 恢复阶段必须在 <see cref="ResourceService.BeginActivationAsync"/> 的作用域里执行：
        /// 恢复会改变后端读取资源的根目录，若此时还有句柄存活或在途加载，它们会拿到混合版本的内容。
        /// 也正因为如此，初始化可能因为「还有句柄没释放」而失败——这是刻意的，
        /// 该场景说明调用方在资源仍在使用时就去恢复另一个版本，属于逻辑错误。
        /// </remarks>
        private async Task InitializeCoreAsync(CancellationToken cancellationToken)
        {
            // 已释放就没必要继续，尽早失败避免后面写出半截状态。
            ThrowIfDisposed();
            // 关闭热更时跳过校验：此时 URL 允许留空。
            if (_config.Enabled)
            {
                try
                {
                    _config.Validate();
                }
                catch (Exception exception)
                {
                    throw new ResourceUpdateException(ResourceUpdateErrorCode.ConfigurationInvalid, exception.Message, exception);
                }
            }
            // 已初始化则直接返回。加锁读是为了与 Dispose 的写入形成可见性保证。
            lock (_gate)
            {
                if (_initialized)
                    return;
            }

            // using：无论恢复成功与否都要把加载闸门放回去，否则服务会永久拒绝加载。
            using (var activation = await _resources.BeginActivationAsync(cancellationToken))
            {
                ThrowIfDisposed();
                if (_config.Enabled)
                {
                    _state = LoadValidatedState();
                    // 有 PendingActivation 说明上次在激活中途被中断（杀进程或崩溃）。
                    // 此时不能信任 PendingActivation 指向的版本，必须回退到 Previous；
                    // 没有 Previous 时回退到 Active，即放弃这次未完成的激活。
                    var restoreTarget = _state.PendingActivation != null ? _state.Previous : _state.Active;
                    if (_state.PendingActivation != null || restoreTarget != null)
                    {
                        try
                        {
                            // 先把后端读取路径恢复到「确定可用」的版本，再改状态文件。
                            // 顺序反了的话，一旦 Restore 抛异常，磁盘上就已经指向一个没恢复成功的版本了。
                            if (_updateProvider != null && restoreTarget != null)
                                await _updateProvider.RestoreAsync(restoreTarget.Clone(), cancellationToken);
                            // 恢复成功才清掉 PendingActivation。recoveredState 只保留 Active：
                            // 回退到 Active 之后，旧的 Previous 与 PendingActivation 都已不再可信。
                            if (_state.PendingActivation != null)
                            {
                                var recoveredState = new ResourceUpdateState { Active = restoreTarget };
                                SaveState(recoveredState);
                                _state = recoveredState;
                            }
                        }
                        catch (Exception exception)
                        {
                            // 恢复失败时的兜底：让后端回到「随包资源」，这是唯一保证可用的状态。
                            try
                            {
                                if (_updateProvider != null)
                                    await _updateProvider.RollbackAsync(null, CancellationToken.None);
                            }
                            catch (Exception rollbackException)
                            {
                                throw new AggregateException(
                                    "Resource restoration failed and the backend could not return to bundled content.",
                                    exception,
                                    rollbackException);
                            }
                            // 取消不代表版本损坏，因此不清状态文件：下次启动还能用上次的指针继续尝试恢复。
                            // A canceled restore says nothing about the release, so its pointer stays for the next start.
                            if (exception is OperationCanceledException)
                            {
                                _state = new ResourceUpdateState();
                                throw;
                            }
                            // 非取消的失败说明磁盘上的指针已经不可信，必须落盘一个空状态，
                            // 否则下次启动会重复走一遍注定失败的恢复流程，每次都白白浪费启动时间。
                            try
                            {
                                SaveState(new ResourceUpdateState());
                            }
                            catch (Exception persistenceException)
                            {
                                throw new AggregateException(
                                    "Resource restoration failed and its fallback state could not be persisted.",
                                    exception,
                                    persistenceException);
                            }
                            _state = new ResourceUpdateState();
                            // 只记警告不抛：随包资源是确定可用的，让玩家能进游戏比让启动失败更重要。
                            Debug.LogWarning($"Could not restore cached resource revision {restoreTarget?.Revision}; using bundled content: {exception.Message}");
                        }
                    }
                }
            }

            // 初始化视为完成：即便最终用的是随包资源，也不应让下次启动重复恢复。
            // 放在闸门作用域之外是刻意的——若 CheckOnInitialize 触发的检查失败，
            // 那属于检查失败而非初始化失败，不应导致状态回退。
            lock (_gate)
                _initialized = true;
            SetSnapshot(ResourceUpdatePhase.Idle, ResourceUpdateProgress.Default, null);
            // 首次检查的异常会抛给调用方，但此时服务已经处于「随包或旧版本可用」的状态，可以安全忽略。
            if (_config.Enabled && _config.CheckOnInitialize)
                await CheckCoreAsync(null, cancellationToken);
        }

        /// <summary>
        /// 检查更新的核心实现：拉远端清单 → 解析校验 → 与当前生效版本比较。
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>检查结果。</returns>
        /// <exception cref="ResourceUpdateException">网络失败、清单非法或热更关闭时抛出。</exception>
        /// <remarks>
        /// 检查阶段不修改任何生效状态，只更新 <see cref="_latest"/>（候选版本），
        /// 因此可以安全地重复调用，也适合在后台周期性执行。
        /// </remarks>
        private async Task<ResourceUpdateCheckResult> CheckCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            // 先取一次 Provider：它兼任「热更是否可用」的检查，关闭或后端不支持时在下载之前就失败。
            var updateProvider = GetUpdateProvider();
            // 这里只需要副作用（抛异常），不需要返回值，用弃元显式表达意图。
            _ = updateProvider;
            cancellationToken.ThrowIfCancellationRequested();
            // 开始检查就报一次 0% 进度：UI 需要立刻从「空闲」切到「检查中」，否则会有明显延迟感。
            var checkProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Check, 0f, null);
            Report(progress, checkProgress);
            try
            {
                var json = await ResourceUpdateHttp.GetTextAsync(
                    _config.VersionManifestUrl,
                    _config.RequestTimeoutSeconds,
                    _config.RetryCount,
                    _config.MaximumManifestBytes,
                    cancellationToken);
                // 解析时把「最低应用版本」传空串，并在编辑器下关闭兼容性检查：
                // 编辑器里 Application.version 常与构建配置不一致，强制校验会让本地调试无法进行。
                var manifest = ResourceVersionManifestReader.Read(
                    json,
                    _provider.Backend,
                    GetPackageName(_provider),
                    ResourceUpdatePlatform.Current,
                    string.Empty,
                    _config.MaximumManifestBytes,
                    !Application.isEditor);
                ResourceVersionManifest? active;
                lock (_gate)
                {
                    active = _state.Active;
                    // 先登记远端版本，再比较。登记会校验「同身份不同内容」的冲突，早失败早暴露。
                    RememberRelease(manifest);
                }
                // 比较必须针对 Active（真正在用的版本）而不是 _latest（上次检查到的版本），
                // 否则会得出「远端比上次检查的结果新」这种与玩家无关的结论。
                var hasUpdate = manifest.IsNewerThan(active);
                lock (_gate)
                {
                    _latest = manifest.Clone();
                    RememberRelease(manifest);
                }
                // 用 1f + Complete 表示检查结束：检查没有中间过程，进度从 0 直接跳到 1。
                var completedCheck = new ResourceUpdateProgress(ResourceUpdatePhase.Check, 1f, manifest.Clone());
                SetSnapshot(ResourceUpdatePhase.Complete, completedCheck, null);
                progress?.Report(completedCheck);
                return new ResourceUpdateCheckResult(hasUpdate, manifest.Clone(), manifest.DownloadSizeBytes);
            }
            // 取消是调用方的主动行为，不该把快照改成 Failed，也不包装成热更错误。
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ResourceUpdateException exception)
            {
                // 已经是热更异常：沿用它的错误码（例如网络错误），避免被下面更宽泛的分支覆盖。
                Fail(exception.ErrorCode, "Resource version check failed.", exception);
                throw;
            }
            catch (InvalidDataException exception)
            {
                // 清单结构问题单独归类，UI 可以据此提示「资源版本配置错误」而不是「网络错误」。
                Fail(ResourceUpdateErrorCode.InvalidManifest, "Resource version manifest is invalid.", exception);
                throw;
            }
            catch (Exception exception)
            {
                // 其余异常（超时、DNS、JSON 反序列化等）统一归到网络类。
                Fail(ResourceUpdateErrorCode.Network, "Resource version check failed.", exception);
                throw;
            }
        }

        /// <summary>
        /// 下载的核心实现：把目标版本的文件准备到本地，但<b>不切换</b>生效版本。
        /// </summary>
        /// <param name="manifest">目标版本；null 时按 <see cref="ResolveTarget"/> 的规则推断。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <param name="allowDowngrade">是否允许下载比当前版本旧的版本。仅回滚流程为 true。</param>
        /// <returns>下载结果，<see cref="ResourceUpdateResult.Activated"/> 恒为 false。</returns>
        /// <remarks>
        /// Prepare 的语义要求后端做到幂等：重复下载同一版本只补齐缺失文件。
        /// 因此调用方在失败后可以原样重试，不需要先清理。
        /// </remarks>
        private async Task<ResourceUpdateResult> DownloadCoreAsync(
            ResourceVersionManifest? manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken,
            bool allowDowngrade = false)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var target = ResolveTarget(manifest);
            ValidateTarget(target, allowDowngrade);
            lock (_gate)
                RememberRelease(target);
            var downloadProgress = new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 0f, target, totalBytes: target.DownloadSizeBytes, totalFiles: target.FileCount);
            Report(progress, downloadProgress);
            try
            {
                // 传给后端的是克隆体：后端可能缓存并长期持有该对象，
                // 若传 _latest 的引用，后续检查更新会就地改掉它正在用的清单。
                await updateProvider.PrepareAsync(target.Clone(), CreateProgressProxy(progress), cancellationToken);
                // 下载可能耗时很久，取消后不应再把内容标记为「已就绪」。
                cancellationToken.ThrowIfCancellationRequested();
                var completedDownload = new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 1f, target, target.DownloadSizeBytes, target.DownloadSizeBytes, target.FileCount, target.FileCount);
                // 下载完成后才填 _available：只有完整落盘的内容才允许被激活。
                lock (_gate)
                {
                    _latest = target.Clone();
                    _available = target.Clone();
                }
                // 先把下载进度报满，再切 Complete：进度条走满之后才收起，视觉上才自然。
                Report(progress, completedDownload);
                SetSnapshot(ResourceUpdatePhase.Complete, completedDownload, null);
                return new ResourceUpdateResult(target.Clone(), true, false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                // 下载失败统一归为 Download，UI 据此提示「可重试」，具体 HTTP 细节留在异常里。
                Fail(ResourceUpdateErrorCode.Download, $"Failed to prepare resource version '{target.Version}' (revision {target.Revision}).", exception);
                throw;
            }
        }

        /// <summary>
        /// 激活的核心实现。这是整个包最需要小心的函数：每一步失败都必须能把世界恢复到调用前的样子。
        /// </summary>
        /// <param name="manifest">目标版本；null 时按规则推断。</param>
        /// <param name="allowDowngrade">是否允许降级到更旧的版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活结果。</returns>
        /// <exception cref="ResourceUpdateException">句柄未释放、状态落盘失败或后端激活失败时抛出。</exception>
        /// <remarks>
        /// 三次触碰持久化的顺序不可调整：
        /// 1) 写 PendingActivation —— 崩溃后可识别「未完成的激活」；
        /// 2) 调后端激活 —— 真正切换读取路径；
        /// 3) 写最终状态 —— 清掉 PendingActivation，完成提交。
        /// 若第 2 步失败，则回滚后端并写回旧状态；若第 3 步失败，状态里仍是 PendingActivation，
        /// 下次启动会回退到 Previous。代价是这次激活白做，但绝不会把客户端卡在错误版本上。
        /// </remarks>
        private async Task<ResourceUpdateResult> ActivateCoreAsync(
            ResourceVersionManifest? manifest,
            bool allowDowngrade,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var target = ResolveTarget(manifest);
            ValidateTarget(target, allowDowngrade);
            lock (_gate)
            {
                // 内容完全一致时直接短路：激活同一份内容只会让后端做一次无意义的目录切换，
                // 还会清掉 Previous，白白失去回滚能力。
                if (_state.Active != null && target.SameContent(_state.Active))
                {
                    _latest = target.Clone();
                    _available = target.Clone();
                    return new ResourceUpdateResult(target.Clone(), false, false);
                }
            }
            // 激活前再 Prepare 一次且不传进度：允许调用方跳过 DownloadAsync 直接激活，
            // 此时由后端自行补齐文件（已下载的部分会被跳过）。
            await updateProvider.PrepareAsync(target.Clone(), null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var activateProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Activate, 0f, target);
            SetSnapshot(ResourceUpdatePhase.Activate, activateProgress, null);

            ResourceUpdateState oldState;
            // 抓取旧状态快照，后续无论成功还是失败都要用它做对比或回滚。
            lock (_gate)
                oldState = _state;
            // 进入加载闸门：等待在途加载收敛，并确认没有活跃句柄。
            // 这一步失败（ActiveResources）会直接抛出，此时磁盘与后端都还没被改动，无需回滚。
            using var activation = await _resources.BeginActivationAsync(cancellationToken);
            var nextState = new ResourceUpdateState { Active = target, Previous = oldState.Active };
            var pendingState = new ResourceUpdateState
            {
                Active = target,
                Previous = oldState.Active,
                PendingActivation = target
            };
            try
            {
                // 第一次写盘：标记「正在激活」。这是崩溃恢复的唯一依据。
                SaveState(pendingState);
            }
            catch (ResourceUpdateException exception)
            {
                // 写盘失败说明磁盘不可用，此时任何后续操作都没有意义，直接放弃（后端还没动过）。
                Fail(exception.ErrorCode, "Failed to persist the resource version pointer.", exception);
                throw;
            }

            try
            {
                // 真正的切换。它很快，但可能因为后端内部错误失败。
                await updateProvider.ActivateAsync(target.Clone(), cancellationToken);
                SaveState(nextState);
            }
            catch (Exception exception)
            {
                try
                {
                    // 让后端回到旧版本（传 null 表示回到随包资源）。这里刻意用 None 令牌：
                    // 回滚是安全收尾，不能因为外层取消而半途停下。
                    await updateProvider.RollbackAsync(oldState.Active?.Clone(), CancellationToken.None);
                }
                catch (Exception rollbackException)
                {
                    var aggregate = new AggregateException(
                        "Resource activation failed and the backend could not restore the previous release.",
                        exception,
                        rollbackException);
                    Fail(ResourceUpdateErrorCode.Activation, "Resource activation and backend rollback both failed.", aggregate);
                    throw aggregate;
                }

                try
                {
                    // 后端回滚成功了，再把状态文件写回旧状态；写失败时需要人工介入，因为两份状态都不完整。
                    SaveState(oldState);
                }
                catch (Exception restoreException)
                {
                    var aggregate = new AggregateException(
                        "Resource activation failed and its persisted state could not be restored.",
                        exception,
                        restoreException);
                    Fail(ResourceUpdateErrorCode.Activation, "Resource activation state rollback failed.", aggregate);
                    throw aggregate;
                }
                var errorCode = exception is ResourceUpdateException updateException
                    ? updateException.ErrorCode
                    : ResourceUpdateErrorCode.Activation;
                Fail(errorCode, $"Failed to activate resource version '{target.Version}'.", exception);
                throw;
            }

            // 全部成功后才更新内存状态与已知版本表。
            lock (_gate)
            {
                _state = nextState;
                _latest = target.Clone();
                _available = target.Clone();
                RememberRelease(target);
                // 把旧版本也登记进已知版本：它现在是 Previous，清理缓存时必须保护，
                // 否则回滚功能会失效。
                if (oldState.Active != null)
                    RememberRelease(oldState.Active);
            }
            var completed = new ResourceUpdateProgress(ResourceUpdatePhase.Activate, 1f, target.Clone());
            SetSnapshot(ResourceUpdatePhase.Complete, completed, null);
            return new ResourceUpdateResult(target.Clone(), true, true);
        }

        /// <summary>
        /// 一键更新的核心实现：检查 → 下载 → 激活。
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>最终结果。</returns>
        /// <exception cref="ResourceUpdateException">任一阶段失败时抛出。</exception>
        /// <remarks>
        /// 没有更新时不抛异常而是返回 <c>Activated = false</c>：
        /// 「已经是最新」是正常结果，启动流程不应因此进入错误分支。
        /// </remarks>
        private async Task<ResourceUpdateResult> UpdateCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            var check = await CheckCoreAsync(progress, cancellationToken);
            if (!check.HasUpdate || check.Manifest == null)
                // check.Manifest 为 null 说明检查阶段没拿到清单（例如远端返回空）。
                // 这种情况下连「当前版本」都无从描述，属于异常状态，用 InvalidManifest 明示。
                return new ResourceUpdateResult((check.Manifest ?? throw new ResourceUpdateException(
                    ResourceUpdateErrorCode.InvalidManifest, "No resource version manifest is available.")).Clone(), false, false);
            var download = await DownloadCoreAsync(check.Manifest, progress, cancellationToken);
            return await ActivateCoreAsync(download.Manifest, allowDowngrade: false, cancellationToken);
        }

        /// <summary>
        /// 回滚的核心实现：重新下载 Previous 并激活它。
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>回滚结果。</returns>
        /// <exception cref="ResourceUpdateException">没有 Previous 时抛出（RollbackUnavailable）。</exception>
        /// <remarks>
        /// 回滚要先下载再激活，而不是直接切指针：旧版本的文件可能已在清理阶段被删掉，
        /// 直接激活会得到「指针指向不存在的目录」的状态。
        /// allowDowngrade: true 是回滚与正常激活的唯一区别。
        /// </remarks>
        private async Task<ResourceUpdateResult> RollbackCoreAsync(
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            ResourceVersionManifest? previous;
            lock (_gate)
                previous = _state.Previous;
            if (previous == null)
                throw new ResourceUpdateException(ResourceUpdateErrorCode.RollbackUnavailable, "No previous resource version is available.");
            // 下载 Previous 时必须允许降级，否则 ValidateTarget 会因为「目标比当前旧」而拒绝。
            await DownloadCoreAsync(previous, progress, cancellationToken, allowDowngrade: true);
            return await ActivateCoreAsync(previous, allowDowngrade: true, cancellationToken);
        }

        /// <summary>
        /// 清理缓存的核心实现：把「已知版本」与「必须保留的版本」交给后端，由它删除其余文件。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>清理完成的任务。</returns>
        /// <remarks>
        /// 必须进加载闸门：清理会删除文件，若此时有句柄正在读取某个即将被删的 bundle，
        /// 在 Android 上会得到「文件不存在」的致命错误（iOS 上已打开的句柄则可能静默读到旧内容）。
        /// 保护清单包含 Active、Previous 与「已下载待激活」三份，缺少任何一份都会让对应能力失效。
        /// </remarks>
        private async Task ClearCacheCoreAsync(CancellationToken cancellationToken)
        {
            await InitializeCoreAsync(cancellationToken);
            var updateProvider = GetUpdateProvider();
            var protectedManifests = new List<ResourceVersionManifest>();
            ResourceVersionManifest[] knownManifests;
            lock (_gate)
            {
                // 克隆所有清单：后端可能异步使用这份列表，传引用会有被并发修改的风险。
                knownManifests = _knownReleases.Values.Select(manifest => manifest.Clone()).ToArray();
                if (_state.Active != null)
                    protectedManifests.Add(_state.Active.Clone());
                if (_state.Previous != null)
                    protectedManifests.Add(_state.Previous.Clone());
                if (_available != null)
                    protectedManifests.Add(_available.Clone());
            }
            // 闸门作用域只覆盖清理本身，快照收集放在外面，避免长时间持有闸门。
            using var activation = await _resources.BeginActivationAsync(cancellationToken);
            var cleanupProgress = new ResourceUpdateProgress(ResourceUpdatePhase.Cleanup, 0f, _state.Active);
            SetSnapshot(ResourceUpdatePhase.Cleanup, cleanupProgress, null);
            try
            {
                await updateProvider.ClearCacheAsync(knownManifests, protectedManifests, cancellationToken);
                SetSnapshot(ResourceUpdatePhase.Complete, new ResourceUpdateProgress(ResourceUpdatePhase.Cleanup, 1f, _state.Active), null);
            }
            // 取消不记为失败：清理是可选的维护动作，中断不影响资源可用性。
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Fail(ResourceUpdateErrorCode.CacheCleanup, "Failed to clear unused resource cache.", exception);
                throw;
            }
        }

        /// <summary>
        /// 推断本次操作的目标版本。
        /// </summary>
        /// <param name="manifest">调用方显式传入的清单，可为 null。</param>
        /// <returns>目标清单的副本。</returns>
        /// <exception cref="ResourceUpdateException">没有任何可用清单时抛出。</exception>
        /// <remarks>
        /// 优先级：显式参数 → 最近检查结果 → 已下载待激活 → 当前生效。
        /// 一律返回副本，防止调用方就地修改服务内部状态。
        /// </remarks>
        private ResourceVersionManifest ResolveTarget(ResourceVersionManifest? manifest)
        {
            lock (_gate)
            {
                if (manifest != null)
                    return manifest.Clone();
                if (_latest != null)
                    return _latest.Clone();
                if (_available != null)
                    return _available.Clone();
                if (_state.Active != null)
                    return _state.Active.Clone();
            }
            throw new ResourceUpdateException(ResourceUpdateErrorCode.InvalidManifest, "Check for updates or provide a resource manifest first.");
        }

        /// <summary>
        /// 校验目标清单是否可用于本次操作。
        /// </summary>
        /// <param name="target">目标清单。</param>
        /// <param name="allowDowngrade">是否允许降级。</param>
        /// <exception cref="ResourceUpdateException">清单非法、超出下载上限或试图降级时抛出。</exception>
        /// <remarks>
        /// 下载总量上限在这里检查而不是在下载过程中：超限说明配置或清单有问题，
        /// 提前失败可以避免玩家白下载几个 GB。
        /// 「同身份不同内容」的冲突交给 <see cref="RememberRelease"/> 检查，因为它需要访问已知版本表。
        /// </remarks>
        private void ValidateTarget(ResourceVersionManifest target, bool allowDowngrade)
        {
            try
            {
                ResourceVersionManifestReader.Validate(
                    target,
                    _provider.Backend,
                    GetPackageName(_provider),
                    ResourceUpdatePlatform.Current,
                    string.Empty,
                    _config.MaximumManifestBytes,
                    !Application.isEditor);
                // 用 ResourceUpdateException 而不是 InvalidDataException，让 UI 能区分「清单坏了」与「太大」。
                if (target.DownloadSizeBytes > _config.MaximumDownloadBytes)
                    throw new ResourceUpdateException(
                        ResourceUpdateErrorCode.Download,
                        $"Resource release '{target.NativeVersion}' exceeds the configured download size limit.");
                lock (_gate)
                {
                    RememberRelease(target);
                    // 内容相同但版本不更新，说明是同一份内容换了身份，允许通过（幂等重放）；
                    // 内容不同且版本更旧，才是真正的降级，默认拒绝。
                    if (!allowDowngrade && _state.Active != null &&
                        !target.SameContent(_state.Active) && !target.IsNewerThan(_state.Active))
                        throw new ResourceUpdateException(
                            ResourceUpdateErrorCode.IncompatibleVersion,
                            "Cannot activate a resource release older than the active release.");
                }
            }
            // 已经是热更异常：原样向上抛，保留错误码。
            catch (ResourceUpdateException)
            {
                throw;
            }
            // 其余异常（InvalidDataException 等）统一包装成清单非法。
            catch (Exception exception)
            {
                throw new ResourceUpdateException(ResourceUpdateErrorCode.InvalidManifest, "Resource manifest validation failed.", exception);
            }
        }

        /// <summary>
        /// 读取并校验本地状态文件。任何异常都被吞掉并退化为空状态。
        /// </summary>
        /// <returns>校验通过的状态；文件损坏时返回空状态。</returns>
        /// <remarks>
        /// 这里选择「静默降级」而不是让启动失败：状态文件损坏最坏的结果是丢失热更进度、
        /// 回到随包资源，游戏仍可玩；而抛异常会让玩家连游戏都进不去，代价不对等。
        /// 但降级必须记日志，否则线上永远发现不了这个问题。
        /// </remarks>
        private ResourceUpdateState LoadValidatedState()
        {
            try
            {
                var state = _stateStore.Load();
                if (state.Active != null)
                    ResourceVersionManifestReader.Validate(
                        state.Active, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                if (state.Previous != null)
                    ResourceVersionManifestReader.Validate(
                        state.Previous, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                if (state.PendingActivation != null)
                {
                    ResourceVersionManifestReader.Validate(
                        state.PendingActivation, _provider.Backend, GetPackageName(_provider), ResourceUpdatePlatform.Current, string.Empty,
                        _config.MaximumManifestBytes, !Application.isEditor);
                    // PendingActivation 必须与 Active 指向同一份内容：它是「Active 已切换但未提交」的中间态。
                    // 若两者不一致，说明状态文件被手工改过或写了半个版本，继续使用会让恢复逻辑走向不可预期的分支。
                    if (state.Active == null || !state.PendingActivation.SameIdentity(state.Active) ||
                        !state.PendingActivation.SameContent(state.Active))
                        throw new InvalidDataException("Persisted pending activation does not match the active release intent.");
                }
                // Active 与 Previous 共用同一身份却是不同内容，意味着同一版本号被两次构建覆盖，
                // 这会让「回滚」变成「切到另一份内容」，破坏版本不可变的假设。
                if (state.Active != null && state.Previous != null && state.Active.SameIdentity(state.Previous) &&
                    !state.Active.SameContent(state.Previous))
                    throw new InvalidDataException("Persisted active and previous releases reuse an identity with different content.");
                // 三个槽位都登记进已知版本：清理缓存时它们都必须被保护。
                RememberRelease(state.Active);
                RememberRelease(state.Previous);
                RememberRelease(state.PendingActivation);
                return state;
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"Ignoring invalid resource update state at '{_stateStore.StatePath}': {exception.Message}");
                return new ResourceUpdateState();
            }
        }

        /// <summary>
        /// 取得可用的热更 Provider，同时完成「是否启用」与「后端是否支持」两项检查。
        /// </summary>
        /// <returns>热更 Provider。</returns>
        /// <exception cref="ResourceUpdateException">热更关闭（Disabled）或后端不支持（UnsupportedBackend）时抛出。</exception>
        /// <remarks>
        /// 把两项检查合并在一个方法里，是为了保证每个入口的检查顺序与错误码完全一致，
        /// 避免某个方法漏检而在下游以空引用崩溃。
        /// </remarks>
        private IResourceUpdateProvider GetUpdateProvider()
        {
            ThrowIfDisposed();
            if (!_config.Enabled)
                throw new ResourceUpdateException(ResourceUpdateErrorCode.Disabled, "Resource updates are disabled in ResourceProviderConfig.");
            return _updateProvider ?? throw new ResourceUpdateException(
                ResourceUpdateErrorCode.UnsupportedBackend,
                $"Resource backend '{_provider.Backend}' does not support managed content updates.");
        }

        /// <summary>无返回值版本的 <see cref="RunAsync{T}"/> 适配器。</summary>
        /// <param name="operation">业务逻辑。</param>
        /// <returns>完成的任务。</returns>
        private Task RunAsync(Func<Task> operation)
            => RunAsync<bool>(async () =>
            {
                await operation();
                return true;
            });

        /// <summary>
        /// 所有公开入口的统一包装：先查释放标志，再登记到资源服务，最后在信号量保护下执行业务逻辑。
        /// </summary>
        /// <param name="operation">业务逻辑。</param>
        /// <typeparam name="T">结果类型。</typeparam>
        /// <returns>结果任务。</returns>
        /// <remarks>
        /// 三重保护缺一不可：
        /// 1) 释放标志 —— 已释放时返回失败任务而不是抛同步异常，调用方只需处理一种错误形态；
        /// 2) RunUpdateAsync —— 让资源服务的关闭流程能等到本任务收敛，否则 Provider 会在热更中途被释放；
        /// 3) 信号量 —— 串行化业务流程，避免「检查与激活并发」导致状态互相覆盖。
        /// 进入信号量后还要再查一次释放标志：排队期间服务可能已经被释放。
        /// </remarks>
        private Task<T> RunAsync<T>(Func<Task<T>> operation)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return Task.FromException<T>(new ObjectDisposedException(nameof(ResourceUpdateService)));
            return _resources.RunUpdateAsync(async () =>
            {
                ThrowIfDisposed();
                // 不传 CancellationToken：排队等待本身不应被业务取消打断，
                // 否则「取消一次操作」会变成「取消一次排队」，状态更难推理。真正的取消交给业务逻辑内部的令牌。
                await _operationGate.WaitAsync();
                try
                {
                    ThrowIfDisposed();
                    return await operation();
                }
                finally
                {
                    _operationGate.Release();
                }
            });
        }

        /// <summary>
        /// 上报一次进度：同时更新快照与调用外部回调。
        /// </summary>
        /// <param name="progress">外部回调，可为 null。</param>
        /// <param name="value">进度值。</param>
        /// <remarks>
        /// 先克隆再分发：<see cref="ResourceUpdateProgress"/> 里的清单是引用类型，
        /// 若同一个引用同时给快照与回调，订阅方一改就会污染服务内部状态。
        /// </remarks>
        private void Report(IProgress<ResourceUpdateProgress>? progress, ResourceUpdateProgress value)
        {
            var snapshotProgress = CloneProgress(value);
            SetSnapshot(value.Phase, snapshotProgress, null);
            progress?.Report(snapshotProgress);
        }

        /// <summary>
        /// 保存状态，并把所有异常统一包装成 <see cref="ResourceUpdateErrorCode.StatePersistence"/>。
        /// </summary>
        /// <param name="state">待保存状态。</param>
        /// <exception cref="ResourceUpdateException">保存失败时抛出。</exception>
        /// <remarks>
        /// 之所以包装而不是直接抛：磁盘写入失败的错误形态很多（权限、空间、路径过长），
        /// 上层只需要知道「指针没能落地」，具体原因留在 InnerException 里给日志。
        /// </remarks>
        private void SaveState(ResourceUpdateState state)
        {
            try
            {
                _stateStore.Save(state);
            }
            catch (Exception exception)
            {
                throw new ResourceUpdateException(
                    ResourceUpdateErrorCode.StatePersistence,
                    "Failed to persist the resource version pointer.",
                    exception);
            }
        }

        /// <summary>深拷贝进度值，切断对内部清单的引用。</summary>
        /// <param name="progress">源进度。</param>
        /// <returns>副本。</returns>
        private static ResourceUpdateProgress CloneProgress(ResourceUpdateProgress progress)
            => new(
                progress.Phase,
                progress.Progress,
                progress.Manifest?.Clone(),
                progress.DownloadedBytes,
                progress.TotalBytes,
                progress.CompletedFiles,
                progress.TotalFiles);

        /// <summary>
        /// 为外部回调套一层克隆代理。
        /// </summary>
        /// <param name="progress">外部回调，可为 null。</param>
        /// <returns>克隆代理；输入为 null 时返回 null。</returns>
        /// <remarks>
        /// 后端在下载过程中会高频回调进度，它传入的清单引用可能是自己复用的实例。
        /// 直接透传会让 UI 拿到随时会变的对象，因此在边界处统一克隆。
        /// </remarks>
        private static IProgress<ResourceUpdateProgress>? CreateProgressProxy(IProgress<ResourceUpdateProgress>? progress)
            => progress == null ? null : new CloningProgress(progress);

        /// <summary>进度回调的克隆包装器。所有上报都先拷贝再转发。</summary>
        private sealed class CloningProgress : IProgress<ResourceUpdateProgress>
        {
            /// <summary>被包装的外部回调。</summary>
            private readonly IProgress<ResourceUpdateProgress> _inner;

            /// <summary>构造包装器。</summary>
            /// <param name="inner">外部回调。</param>
            public CloningProgress(IProgress<ResourceUpdateProgress> inner) => _inner = inner;

            /// <summary>克隆后转发。</summary>
            /// <param name="value">进度值。</param>
            public void Report(ResourceUpdateProgress value) => _inner.Report(CloneProgress(value));
        }

        /// <summary>
        /// 把流程标记为失败并发布快照。
        /// </summary>
        /// <param name="code">错误码。</param>
        /// <param name="message">兜底消息，仅在异常本身不是 <see cref="ResourceUpdateException"/> 时使用。</param>
        /// <param name="exception">原始异常。</param>
        /// <remarks>
        /// 若异常本身已带错误码就直接复用：外层 catch 往往只能给出泛化的分类，
        /// 而内层抛出的错误码（例如 ActiveResources）才是真正有用的信息。
        /// </remarks>
        private void Fail(ResourceUpdateErrorCode code, string message, Exception exception)
        {
            var error = exception as ResourceUpdateException ?? new ResourceUpdateException(code, message, exception);
            SetSnapshot(ResourceUpdatePhase.Failed, Snapshot.Progress, error);
        }

        /// <summary>
        /// 发布状态快照并触发 <see cref="StateChanged"/>。
        /// </summary>
        /// <param name="phase">阶段。</param>
        /// <param name="progress">进度。</param>
        /// <param name="error">错误，可为 null。</param>
        /// <remarks>
        /// 事件在锁外触发（见 <see cref="StateChanged"/> 的说明），并用 try/catch 隔离订阅方异常：
        /// 一个写坏的 UI 回调不应该让整条热更流水线崩掉。
        /// </remarks>
        private void SetSnapshot(ResourceUpdatePhase phase, ResourceUpdateProgress progress, ResourceUpdateException? error)
        {
            ResourceUpdateSnapshot snapshot;
            lock (_gate)
            {
                snapshot = CreateSnapshot(phase, progress, error);
                _snapshot = snapshot;
            }
            // 无订阅者时直接返回，避免无意义的委托调用与异常处理开销。
            if (StateChanged == null)
                return;
            try
            {
                StateChanged.Invoke(this, snapshot);
            }
            // 只记日志：订阅方异常属于 UI 层问题，不能影响资源状态机。
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        /// <summary>
        /// 由当前状态构造快照。
        /// </summary>
        /// <param name="phase">阶段。</param>
        /// <param name="progress">进度。</param>
        /// <param name="error">错误。</param>
        /// <returns>新的快照。</returns>
        /// <remarks>
        /// 三份清单都克隆：快照是交给外部的不可变数据，不能持有可变状态对象的引用。
        /// 方法内部又加了一次锁：它会被 <see cref="SetSnapshot"/> 在锁内调用，
        /// 而 C# 的 lock 可重入，重复加锁是安全的，换来的是「从任何入口调用都安全」。
        /// </remarks>
        private ResourceUpdateSnapshot CreateSnapshot(
            ResourceUpdatePhase phase,
            ResourceUpdateProgress progress,
            ResourceUpdateException? error)
        {
            lock (_gate)
                return new ResourceUpdateSnapshot(
                phase,
                _state.Active?.Clone(),
                _available?.Clone(),
                _state.Previous?.Clone(),
                CloneProgress(progress),
                error);
        }

        /// <summary>已释放则抛 <see cref="ObjectDisposedException"/>。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(ResourceUpdateService));
        }

        /// <summary>
        /// 释放核心：置标志，然后等待当前正在执行的操作结束。
        /// </summary>
        /// <returns>释放完成的任务。</returns>
        /// <remarks>
        /// 这里<b>不释放</b> Provider：Provider 的所有权属于 <see cref="ResourceService"/>，
        /// 由它在自己的释放流程里统一释放。热更服务若也释放一次，会导致 Provider 被二次释放。
        /// 「等待」的实现是「取到信号量再立刻归还」——同一时刻只有一个操作能持有它，
        /// 能取到就说明没有进行中的操作了。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            Volatile.Write(ref _disposed, 1);
            await _operationGate.WaitAsync();
            _operationGate.Release();
            _operationGate.Dispose();
        }

        /// <summary>
        /// 把清单登记进已知版本表，并检查「同身份不同内容」的冲突。
        /// </summary>
        /// <param name="manifest">待登记清单，可为 null（会被忽略）。</param>
        /// <exception cref="InvalidDataException">同一身份出现了不同内容时抛出。</exception>
        /// <remarks>
        /// 版本身份被当作不可变承诺：同一 (Version, Build, Revision) 必须永远对应同一份内容。
        /// 一旦违反，回滚、缓存清理、增量下载的判断全部失去意义（同一个 key 指向两份文件）。
        /// 这条校验能在服务端构建工具出错时立刻拦住，避免把错误清单推到线上。
        /// </remarks>
        private void RememberRelease(ResourceVersionManifest? manifest)
        {
            if (manifest == null)
                return;
            var key = ReleaseKey(manifest);
            if (_knownReleases.TryGetValue(key, out var known) && !known.SameContent(manifest))
                throw new InvalidDataException("A resource release reuses an existing version identity with different content.");
            _knownReleases[key] = manifest.Clone();
        }

        /// <summary>生成版本身份键。用竖线分隔，避免字段拼接后产生歧义。</summary>
        /// <param name="manifest">清单。</param>
        /// <returns>身份键。</returns>
        /// <remarks>
        /// 不做语义化解析：这里只需要「字符串相等」的稳定性，不涉及版本大小比较。
        /// </remarks>
        private static string ReleaseKey(ResourceVersionManifest manifest)
            => $"{manifest.Version}|{manifest.BuildNumber}|{manifest.Revision}";

        /// <summary>
        /// 取得 Provider 的包名。
        /// </summary>
        /// <param name="provider">资源 Provider。</param>
        /// <returns>包名。</returns>
        /// <remarks>
        /// 包名定义在热更接口上，而 <see cref="IResourceProvider"/> 本身不含它。
        /// 后端不支持热更时退回默认包名：状态目录仍需要一个名字，用默认值比抛异常更温和。
        /// </remarks>
        private static string GetPackageName(IResourceProvider provider)
            => provider is IResourceUpdateProvider updateProvider
                ? updateProvider.PackageName
                : ResourceProviderConfig.DefaultPackageName;
    }
}
