#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.Exceptions;
using UnityEngine.ResourceManagement.ResourceLocations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityAddressables = UnityEngine.AddressableAssets.Addressables;

namespace Frame.Resources.Addressables
{
    /// <summary>
    /// <see cref="AddressablesResourceProvider"/> 的热更部分（partial）。
    /// </summary>
    /// <remarks>
    /// Addressables 的热更本质是「换一套 ResourceLocator + 改写 InternalId」：
    /// 随包资源由一个内置 locator 描述，热更版本则由从磁盘 catalog 加载出的 locator 描述。
    /// 因此这里的核心工作不是「复制文件」，而是「管理 locator 的生命周期」——
    /// 什么时候把新 locator 挂上、什么时候把旧 locator 摘掉、什么时候释放它们的句柄。
    ///
    /// 三个状态槽位对应三次可失败的操作：
    /// <see cref="_preparedLocator"/> 是已下载但未启用的候选；<see cref="_activeState"/> 是正在用的；
    /// <see cref="_rollbackState"/> 是上一个可退回的。三者都持有 locator 句柄，
    /// 因此每次状态迁移都必须精确回答「谁该 Release」，这里靠 <c>CatalogState</c> 成组管理。
    ///
    /// 另一个关键点是所有 Addressables 相关调用都必须串行：
    /// <c>InternalIdTransformFunc</c> 与 <c>ResourceLocators</c> 都是全局状态，
    /// 并发切换会让正在进行的加载读到「半个新世界」。<see cref="_updateOperationGate"/> 负责这一点。
    /// </remarks>
    public sealed partial class AddressablesResourceProvider
    {
        /// <summary>保护热更相关字段（prepared / active / rollback 状态、任务集合）的互斥锁。</summary>
        private readonly object _updateGate = new();
        /// <summary>所有在途热更任务。释放时需要等待它们全部结束，避免在半途中释放 locator。</summary>
        private readonly HashSet<Task> _updateOperations = new();
        /// <summary>被放弃但仍在进行的下载任务。取消只是让调用方不再等待，底层下载仍在跑，必须等它结束才能释放句柄。</summary>
        private readonly HashSet<Task> _pendingDownloads = new();
        /// <summary>
        /// 延迟释放的操作。加载失败但底层操作仍在执行时，直接 Release 会让 Addressables 访问已释放句柄，
        /// 因此把「等它结束再 Release」登记到这里。
        /// </summary>
        private readonly HashSet<Task> _lateOperations = new();
        /// <summary>
        /// 串行化热更操作的信号量。与 <see cref="_updateGate"/> 的区别是它会跨越 await，
        /// 保证「摘 locator → 挂 locator → 改路由」这组动作不会被打断。
        /// </summary>
        private readonly SemaphoreSlim _updateOperationGate = new(1, 1);
        /// <summary>延迟释放任务，保证并发 Dispose 只真正执行一次。</summary>
        private readonly Lazy<Task> _updateDisposeTask;
        /// <summary>热更配置副本。<see cref="Configure"/> 注入，初始化后不可更改。</summary>
        private ResourceUpdateConfig _updateConfig = new();
        /// <summary>候选 catalog 的句柄。激活时它的所有权会转交给 <see cref="_activeState"/>。</summary>
        private AsyncOperationHandle<IResourceLocator>? _preparedCatalogHandle;
        /// <summary>候选 catalog 的 locator。已从 Addressables 中摘除，等待激活时重新挂上。</summary>
        private IResourceLocator? _preparedLocator;
        /// <summary>候选 catalog 对应的清单，用于校验「激活的确实是准备好的那一份」。</summary>
        private ResourceVersionManifest? _preparedManifest;
        /// <summary>候选 catalog 的 bundle 路由（缓存键 → 内容目录），激活后成为生效路由。</summary>
        private Dictionary<string, string> _preparedRoutes = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>初始化时的 locator 快照，即「随包资源」状态。它是回滚的最终兜底。</summary>
        private CatalogState? _initialState;
        /// <summary>当前生效状态。null 表示尚未激活任何热更版本，仍在用随包资源。</summary>
        private CatalogState? _activeState;
        /// <summary>上一个可回滚状态。每次成功激活后更新。</summary>
        private CatalogState? _rollbackState;
        /// <summary>生效路由表。<c>InternalIdTransformFunc</c> 会被高频调用，用字典做 O(1) 查询。</summary>
        private Dictionary<string, string> _activeRoutes = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>安装前原有的 <c>InternalIdTransformFunc</c>。释放时原样还原，避免影响其他系统。</summary>
        private Func<IResourceLocation, string>? _previousIdTransform;
        /// <summary>我们安装的委托。释放时用它判断「当前挂的是不是我们」，避免误删别人后来安装的回调。</summary>
        private Func<IResourceLocation, string>? _installedIdTransform;
        /// <summary>回调是否已安装。重复安装会导致委托链自我嵌套，必须防重。</summary>
        private bool _callbacksInstalled;
        /// <summary>是否已完成初始化。配置只允许在此之前修改。</summary>
        private bool _initialized;
        /// <summary>释放标志（0/1）。</summary>
        private int _disposed;

        /// <summary>构造热更侧。</summary>
        /// <param name="packageName">资源包名，不能为 null。</param>
        /// <exception cref="ArgumentException">包名不符合文件路径命名规范时抛出。</exception>
        /// <remarks>
        /// 包名必须在构造时就校验：它会成为本地目录名，非法字符或 <c>..</c> 会造成路径穿越。
        /// </remarks>
        public AddressablesResourceProvider(string packageName)
        {
            // 校验放在赋值之前，避免非法包名先进入字段再被别处使用。
            ResourceUpdateStateStore.ValidatePackageName(packageName);
            _packageName = packageName;
            _updateDisposeTask = new Lazy<Task>(DisposeUpdateProviderCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>
        /// 注入配置。只能在初始化之前调用。
        /// </summary>
        /// <param name="config">配置，不能为 null。</param>
        /// <exception cref="ArgumentNullException">config 为 null 时抛出。</exception>
        /// <exception cref="InvalidOperationException">已初始化后再调用时抛出。</exception>
        /// <remarks>
        /// 禁止初始化后修改：并发数、URL、上限等参数在运行期被改会让「已下载一半」的流程按不同参数收尾，
        /// 状态无法推理。需要换配置请重启内核。
        /// </remarks>
        public void Configure(ResourceUpdateConfig config)
        {
            lock (_updateGate)
            {
                // 一次性拒绝，而不是「静默忽略」：静默忽略会让调用方以为改成功了。
                if (_initialized)
                    throw new InvalidOperationException("Addressables update configuration cannot change after initialization.");
                // 克隆：配置来自 ScriptableObject，运行期可能被编辑器改动。
                _updateConfig = (config ?? throw new ArgumentNullException(nameof(config))).Clone();
            }
        }

        /// <summary>
        /// 恢复指定版本：不下载，直接用磁盘上已有的 catalog 重建 locator 并激活。
        /// </summary>
        /// <param name="manifest">要恢复的版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>恢复完成的任务。</returns>
        /// <remarks>
        /// 用于启动时把上次生效的版本重新装回来。它刻意拆成「准备」与「激活」两步，
        /// 这样准备阶段失败时磁盘与运行时状态都还没被改动。
        /// </remarks>
        public Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            // 登记为热更任务：释放流程会等它结束，避免 Provider 在恢复中途被销毁。
            return TrackUpdateOperationAsync(() => RestoreCoreAsync(manifest, cancellationToken));
        }

        /// <summary>
        /// 准备指定版本：确保 catalog 落盘、查询下载量、下载缺失 bundle。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>准备完成的任务。</returns>
        /// <remarks>执行完成后 <see cref="_preparedLocator"/> 可用，但资源尚未切换。</remarks>
        public Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            // 统一入口：ThrowIfUpdateDisposed 在 Track 内部也会再查一次，这里先查是为了尽早失败。
            return TrackUpdateOperationAsync(() => PrepareCoreAsync(manifest, progress, cancellationToken));
        }

        /// <summary>
        /// 激活指定版本。要求对应版本已被 <see cref="PrepareAsync"/> 准备过。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活完成的任务。</returns>
        /// <exception cref="InvalidOperationException">目标版本尚未准备时抛出。</exception>
        /// <remarks>激活只切换 locator 与路由表，不涉及文件操作，因此很快且几乎不会失败。</remarks>
        public Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => ActivateCoreAsync(manifest, cancellationToken));
        }

        /// <summary>
        /// 回滚。优先使用内存中的上一个状态（瞬时完成）；没有时退化为「按清单重新准备并激活」。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示回到随包资源。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>回滚完成的任务。</returns>
        /// <exception cref="InvalidOperationException">没有可回滚状态且目标清单不可用时抛出。</exception>
        public Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => RollbackCoreAsync(manifest, cancellationToken));
        }

        /// <summary>
        /// 清理缓存：删除不归属于受保护版本的 bundle 与 catalog 文件。
        /// </summary>
        /// <param name="knownManifests">已知版本，用于定位它们的 catalog。</param>
        /// <param name="protectedManifests">必须保留的版本（生效、回滚、待激活）。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>清理完成的任务。</returns>
        /// <exception cref="InvalidOperationException">受保护版本的 catalog 缺失时抛出（清理被整体放弃）。</exception>
        /// <remarks>
        /// 受保护 catalog 缺失时直接放弃整个清理，而不是跳过：缺失说明状态文件与实际缓存已经不一致，
        /// 此时继续删文件极可能删掉不该删的内容。
        /// </remarks>
        public Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            ThrowIfUpdateDisposed();
            return TrackUpdateOperationAsync(() => ClearCacheCoreAsync(knownManifests, protectedManifests, cancellationToken));
        }

        /// <summary>恢复的核心实现：在信号量保护下「准备恢复」再「激活」。</summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        private async Task RestoreCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            // 用信号量而不是 lock：内部要 await 加载 catalog。取消发生在等待期间是允许的，因此这里传令牌。
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                // 先等在途的下载/延迟释放收敛，否则它们引用的是旧 locator，激活后会被就地替换掉。
                await WaitForPendingOperationsAsync();
                await PrepareRestoreAfterGateAsync(manifest, cancellationToken);
                await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        /// <summary>准备的核心实现：取信号量后执行准备流程。</summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="progress">进度回调。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        private async Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                await WaitForPendingOperationsAsync();
                await PrepareAfterGateAsync(manifest, progress, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        /// <summary>
        /// 已持锁的准备流程。是「准备」的真正实现。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="progress">进度回调。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 顺序：校验 → 丢弃旧候选 → 确保 catalog 落盘 → 加载为「游离 locator」→
        /// 校验下载量 → 下载 → 记录候选。
        /// 「游离」是关键：catalog 加载完成后立刻用 <c>RemoveResourceLocator</c> 摘掉，
        /// 这样它不会参与地址解析，直到激活时才重新挂上。否则加载侧会在「准备完成但未激活」期间读到新版本资源。
        /// </remarks>
        private async Task PrepareAfterGateAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            // 编辑器下用 AssetDatabase 模式时无法做受管热更，提前给出可操作的错误。
            EnsureManagedUpdatesSupported();
            // 两道上限：清单声明的总大小与配置上限，任一超出都说明不该继续下载。
            ValidateDownloadLimits(manifest);
            // 丢弃上一次未完成或已过期的候选，避免两个候选同时持有句柄。
            DiscardPrepared();
            var catalogPath = await EnsureCatalogFileAsync(manifest, allowDownload: true, cancellationToken);
            var handle = await LoadDetachedCatalogAsync(catalogPath, cancellationToken);
            IResourceLocator locator;
            Dictionary<string, string> routes;
            try
            {
                // 加载成功后才做后续校验，失败由 catch 统一清理。
                EnsureSucceeded(handle, "load Addressables catalog");
                locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                // 立刻摘除 locator：catalog 已解析出 locator，但它此刻还不能参与地址解析。
                UnityAddressables.RemoveResourceLocator(locator);
                routes = BuildRoutes(locator, manifest);
            }
            catch
            {
                // 任何失败都要释放刚加载的句柄，否则每次失败的准备都会泄漏一个 catalog 句柄。
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                throw;
            }

            // 先把候选登记下来：即便后续下载失败，也会由 DiscardPrepared 统一回收，逻辑只有一处。
            lock (_updateGate)
            {
                _preparedCatalogHandle = handle;
                _preparedLocator = locator;
                _preparedRoutes = routes;
            }

            try
            {
                // 用「重写后的 location」查询下载量：内容目录影响 URL，不重写就查不到真实的远端文件。
                var locations = CreateDownloadLocations(GetDownloadLocations(locator), manifest.ContentPath);
                var sizeOperation = UnityAddressables.GetDownloadSizeAsync(locations);
                long totalBytes;
                try
                {
                    // 等待查询完成，期间可取消。
                    await AsyncUtility.WithCancellation(sizeOperation.Task, cancellationToken);
                    EnsureSucceeded(sizeOperation, "query Addressables download size");
                    totalBytes = sizeOperation.Result;
                    // 负数是 Addressables 的异常返回值；超过清单声明或配置上限都视为清单不可信，直接拒绝。
                    // 这一步能在真正下载之前拦住「清单写小了」的情况，避免玩家白下载。
                    if (totalBytes < 0 || totalBytes > manifest.DownloadSizeBytes || totalBytes > _updateConfig.MaximumDownloadBytes)
                        throw new InvalidDataException("Addressables dependency size exceeds the resource release download limit.");
                }
                finally
                {
                    // 查询句柄必须归还，它同样占用引用计数。
                    if (sizeOperation.IsValid())
                        UnityAddressables.Release(sizeOperation);
                }

                // 先报 0% 让 UI 立刻切到下载态；totalBytes 来自 Addressables 的实时计算，比清单更准。
                progress?.Report(new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 0f, manifest, totalBytes: totalBytes, totalFiles: locations.Count));
                // 无依赖可下载：可能是纯代码更新（只有 catalog 变了），直接标记准备完成。
                if (locations.Count == 0 || totalBytes == 0)
                {
                    lock (_updateGate)
                        _preparedManifest = manifest;
                    progress?.Report(new ResourceUpdateProgress(
                        ResourceUpdatePhase.Download, 1f, manifest, totalBytes, totalBytes, locations.Count, locations.Count));
                    return;
                }

                // autoReleaseHandle: false —— 需要手动控制释放时机：取消后句柄仍在跑，只能延后释放。
                var download = UnityAddressables.DownloadDependenciesAsync(locations, autoReleaseHandle: false);
                DownloadStatus finalStatus = default;
                try
                {
                    // 轮询而不是 await Task：需要在下载过程中持续读进度并检查大小上限，
                    // DownloadDependenciesAsync 的句柄不提供进度事件。
                    while (!download.IsDone)
                    {
                        // 每帧检查取消：下载可能持续数分钟，取消必须能及时生效。
                        cancellationToken.ThrowIfCancellationRequested();
                        var status = download.GetDownloadStatus();
                        // 下载中途就比对大小：等下载完再判断，玩家可能已经白下几个 GB。
                        if (status.DownloadedBytes > manifest.DownloadSizeBytes || status.DownloadedBytes > _updateConfig.MaximumDownloadBytes)
                            throw new InvalidDataException("Addressables download exceeded the resource release size limit.");
                        progress?.Report(new ResourceUpdateProgress(
                            ResourceUpdatePhase.Download,
                            status.Percent,
                            manifest,
                            status.DownloadedBytes,
                            status.TotalBytes,
                            completedFiles: 0,
                            totalFiles: locations.Count));
                        // Task.Yield 回到主线程下一帧：进度回调与 Unity API 都需要主线程。
                        await Task.Yield();
                    }
                    // 结束时统一校验状态，失败会抛 OperationException 并带上底层错误。
                    EnsureSucceeded(download, "download Addressables dependencies");
                    finalStatus = download.GetDownloadStatus();
                    // 对最终统计再校验一次：中途的单帧采样可能漏掉最后一次暴涨。
                    if (finalStatus.DownloadedBytes < 0 || finalStatus.DownloadedBytes > manifest.DownloadSizeBytes ||
                        finalStatus.DownloadedBytes > _updateConfig.MaximumDownloadBytes ||
                        finalStatus.TotalBytes < 0 || finalStatus.TotalBytes > manifest.DownloadSizeBytes ||
                        finalStatus.TotalBytes > _updateConfig.MaximumDownloadBytes)
                        throw new InvalidDataException("Addressables download exceeded the resource release size limit.");
                }
                // 失败路径：如果下载还在跑，不能立刻 Release（会访问已释放句柄），
                // 交给 TrackPendingDownload 在它结束后释放。
                catch
                {
                    // 未完成：底层仍在跑，立即 Release 会让 Addressables 在回调里访问已释放句柄，
                    // 因此转交给 _pendingDownloads，等它结束后再释放。
                    if (!download.IsDone)
                        TrackPendingDownload(download);
                    throw;
                }
                finally
                {
                    // 只释放已完成的句柄；未完成的已交给 _pendingDownloads 托管。
                    if (download.IsDone && download.IsValid())
                        UnityAddressables.Release(download);
                }

                // 全部成功后才记录候选清单，激活时会用它校验「激活的是准备好的版本」。
                lock (_updateGate)
                    _preparedManifest = manifest;
                progress?.Report(new ResourceUpdateProgress(
                    ResourceUpdatePhase.Download, 1f, manifest, finalStatus.TotalBytes, finalStatus.TotalBytes, locations.Count, locations.Count));
            }
            // 任何异常都把候选整体丢弃：留下半准备的候选会让后续激活走进不可预期的状态。
            catch
            {
                DiscardPrepared();
                throw;
            }
        }

        /// <summary>
        /// 恢复专用准备：不下载，只加载本地 catalog 并断言依赖已完整。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="FileNotFoundException">本地 catalog 缺失时抛出。</exception>
        /// <exception cref="InvalidOperationException">本地内容不完整（有缺失字节）时抛出。</exception>
        /// <remarks>
        /// 恢复与准备的差别只有一点：缺文件时报错而不是去下载。
        /// 这样启动阶段不会因为网络问题卡住，同时又能明确区分「缓存坏了」与「没下过」。
        /// </remarks>
        private async Task PrepareRestoreAfterGateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            EnsureManagedUpdatesSupported();
            ValidateDownloadLimits(manifest);
            DiscardPrepared();
            // 直接按约定路径找本地 catalog，不发起任何网络请求。
            var catalogPath = GetCatalogPath(manifest);
            if (!File.Exists(catalogPath))
                throw new FileNotFoundException("Cached Addressables catalog is missing.", catalogPath);
            // 校验大小与哈希，确保磁盘上的 catalog 就是清单描述的那一份。
            ReadCatalogBytes(catalogPath, manifest);
            var handle = await LoadDetachedCatalogAsync(catalogPath, cancellationToken);
            IResourceLocator locator;
            Dictionary<string, string> routes;
            try
            {
                EnsureSucceeded(handle, "restore Addressables catalog");
                locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                // 同样先摘除，等激活时再挂上。
                UnityAddressables.RemoveResourceLocator(locator);
                routes = BuildRoutes(locator, manifest);
            }
            catch
            {
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                throw;
            }

            lock (_updateGate)
            {
                _preparedCatalogHandle = handle;
                _preparedLocator = locator;
                _preparedRoutes = routes;
            }
            try
            {
                // 查询「还差多少字节」。恢复语义要求差值为 0，否则说明缓存被外部清掉了。
                var sizeOperation = UnityAddressables.GetDownloadSizeAsync(
                    CreateDownloadLocations(GetDownloadLocations(locator), manifest.ContentPath));
                long missingBytes;
                try
                {
                    await AsyncUtility.WithCancellation(sizeOperation.Task, cancellationToken);
                    EnsureSucceeded(sizeOperation, "query cached Addressables dependencies");
                    missingBytes = sizeOperation.Result;
                }
                finally
                {
                    if (sizeOperation.IsValid())
                        UnityAddressables.Release(sizeOperation);
                }
                // 非 0 就不是完整缓存：此时若继续激活，运行期会在加载时才发现 bundle 缺失，
                // 错误会出现在离根因很远的地方。
                if (missingBytes != 0)
                    throw new InvalidOperationException($"Cached Addressables content is incomplete ({missingBytes} bytes missing).");
                // 校验通过才登记候选。
                lock (_updateGate)
                    _preparedManifest = manifest;
            }
            catch
            {
                DiscardPrepared();
                throw;
            }
        }

        /// <summary>激活的核心实现：取信号量、等在途操作、再执行切换。</summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        private async Task ActivateCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                // 等在途下载结束：它们引用的是旧 locator，切换过程中必须保证没有并发访问。
                await WaitForPendingOperationsAsync();
                await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        /// <summary>
        /// 已持锁的激活流程：把候选 locator 挂上去，旧状态转为可回滚，多余状态释放。
        /// </summary>
        /// <param name="manifest">要激活的版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务（同步完成）。</returns>
        /// <exception cref="InvalidOperationException">目标版本尚未准备，或准备的清单与请求不一致时抛出。</exception>
        /// <remarks>
        /// 切换是三件事的原子组合：摘旧 locator、挂新 locator、换路由表。
        /// 任何一步抛异常都必须把 locator 恢复原样，否则运行时会处于「两个 locator 都不完整」的状态，
        /// 之后所有地址解析都可能失败。
        /// </remarks>
        private Task ActivatePreparedAfterGateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            // 进入锁之前先响应取消：此时还没改动任何全局状态，直接放弃最安全。
            cancellationToken.ThrowIfCancellationRequested();
            IResourceLocator locator;
            AsyncOperationHandle<IResourceLocator> handle;
            Dictionary<string, string> routes;
            // 在锁内一次性取出候选三元组，保证 locator/handle/routes 来自同一次准备。
            lock (_updateGate)
            {
                // 校验清单内容而不只是身份：同一身份被重新构建过时，准备的其实是另一份内容。
                if (_preparedLocator == null || _preparedManifest == null || _preparedCatalogHandle == null ||
                    !_preparedManifest.SameContent(manifest))
                    throw new InvalidOperationException("The requested Addressables catalog has not been prepared.");
                locator = _preparedLocator;
                handle = _preparedCatalogHandle.Value;
                routes = _preparedRoutes;
            }

            // 记录旧状态：既是失败回滚的依据，也是成功后的回滚目标。
            var oldState = CaptureCurrentState();
            // 新状态接管候选句柄的所有权（因此下面 ClearPrepared 时不释放它）。
            var nextState = new CatalogState
            {
                Manifest = manifest,
                Handle = handle,
                Routes = routes,
                Locators = new List<ResourceLocatorInfo> { new(locator, null, null) }
            };
            // 切换全局状态，失败必须撤销。
            try
            {
                // 这是全流程唯一真正改动 Addressables 全局注册表的地方。
                ApplyCatalogState(nextState);
            }
            // 切换失败：把旧 state 原样挂回去，保证运行时回到调用前的样子。
            catch
            {
                // 回滚后继续向外抛，让上层知道激活失败。
                ApplyCatalogState(oldState);
                throw;
            }

            // 旧的 rollback 状态已经用不上了：新的回滚目标是本次的旧状态。
            var obsoleteRollback = _rollbackState;
            // 注意这里没有加锁：调用方（ActivateCoreAsync）已持有 _updateOperationGate，
            // 而所有读写这些字段的路径都要先取该信号量，因此无需再加锁。
            _rollbackState = oldState;
            // releaseHandle: false —— 句柄所有权已转移给 nextState，此时释放会让生效状态持有失效句柄。
            ClearPrepared(releaseHandle: false);
            // 释放被挤掉的旧回滚状态。ReferenceEquals 判断防止与 oldState 是同一份时被误释放。
            if (obsoleteRollback != null && !ReferenceEquals(obsoleteRollback, oldState))
                ReleaseCatalogState(obsoleteRollback);
            return Task.CompletedTask;
        }

        /// <summary>
        /// 回滚的核心实现。优先走内存态的瞬时切换，必要时退化为「重新准备再激活」。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示回到随包资源。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidOperationException">既没有匹配的回滚状态、目标清单也不可用时抛出。</exception>
        /// <remarks>
        /// 这里的判断链条看起来复杂，但每一层都对应一种真实场景：
        /// 已经在目标版本上（幂等）、回滚状态正好匹配（瞬时）、回滚状态不匹配但给了清单（重新准备）、
        /// 已经是随包资源（幂等）、其余情况才是真正的失败。
        /// </remarks>
        private async Task RollbackCoreAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                // 尽早响应取消：还没动任何状态。
                cancellationToken.ThrowIfCancellationRequested();
                CatalogState? target;
                lock (_updateGate)
                {
                    // 先看是否已经在目标版本上：重复回滚应当是无害的空操作。
                    var current = _activeState;
                    // 内容一致即视为同一版本，直接丢弃候选并返回。
                    if (current?.Manifest != null && manifest != null && current.Manifest.SameContent(manifest))
                    {
                        DiscardPrepared();
                        return;
                    }
                    // 取出内存中的回滚状态，下面逐项判断它是否可用于本次请求。
                    target = _rollbackState;
                    if (target == null || target.Manifest != null && manifest != null && !target.Manifest.SameContent(manifest) ||
                        target.Manifest == null && manifest != null || target.Manifest != null && manifest == null)
                        target = null;
                }

                // 内存态不可用时走慢路径。
                if (target == null)
                {
                    // 目标为「随包资源」：只有当前确实在热更版本上时才有意义。
                    if (manifest == null)
                    {
                        bool initial;
                        lock (_updateGate)
                            initial = _activeState == null || _activeState.Manifest == null;
                        if (initial)
                        {
                            DiscardPrepared();
                            return;
                        }
                        throw new InvalidOperationException("The previous Addressables catalog is unavailable for rollback.");
                    }
                    // 给定清单但内存态不匹配（例如跨进程重启后回滚）：按清单重新准备并激活。
                    // 比直接失败更友好，代价是需要重新下载缺失的文件。
                    await PrepareAfterGateAsync(manifest, null, cancellationToken);
                    await ActivatePreparedAfterGateAsync(manifest, cancellationToken);
                    return;
                }

                // 记录当前状态，切换失败时用于恢复。
                var currentState = CaptureCurrentState();
                try
                {
                    // 挂上回滚目标的 locator（它的句柄一直由 _rollbackState 持有，没有释放过）。
                    ApplyCatalogState(target);
                }
                catch
                {
                    ApplyCatalogState(currentState);
                    throw;
                }
                // 回滚是双向的：回滚之后，原来的生效版本就成了新的回滚目标。
                var obsoleteRollback = _rollbackState;
                _rollbackState = currentState;
                // 回滚时把候选清掉：候选对应的是被放弃的版本，留着只会在后续激活时造成困惑。
                DiscardPrepared();
                if (obsoleteRollback != null && !ReferenceEquals(obsoleteRollback, target))
                    ReleaseCatalogState(obsoleteRollback);
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        /// <summary>
        /// 清理缓存的核心实现：以「受保护版本的 bundle 集合」为白名单，删除其余缓存。
        /// </summary>
        /// <param name="knownManifests">已知版本集合。</param>
        /// <param name="protectedManifests">必须保留的版本集合。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidOperationException">受保护版本的 catalog 缺失时抛出。</exception>
        /// <remarks>
        /// 先汇总所有受保护版本的 bundle 键，再遍历非保护版本逐个删除不在白名单中的 bundle。
        /// 之所以按「键」而不是按「文件」比对：Addressables 的缓存以 bundle 名 + 哈希为键，
        /// 同一个 bundle 可能被多个版本共用，按文件删会把还在用的版本一起删掉。
        /// </remarks>
        private async Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            // 取信号量：清理过程中不能有下载或激活并发执行。
            await _updateOperationGate.WaitAsync(cancellationToken);
            try
            {
                // 等所有在途下载结束，否则正在写入的 bundle 会被判定为可删除。
                await WaitForPendingOperationsAsync();
                // 用忽略大小写的集合：bundle 名来自 catalog，不同平台大小写习惯不一致。
                var protectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var manifest in protectedManifests)
                {
                    // 受保护版本的 catalog 必须能加载出来，否则无法确定哪些 bundle 需要保留。
                    var cached = await TryLoadCachedCatalogAsync(manifest, cancellationToken);
                    if (cached == null)
                        // 直接中止整个清理而不是跳过：说明缓存与状态已经不一致，继续删风险更大。
                        throw new InvalidOperationException("A protected Addressables catalog is missing; cache cleanup was aborted.");
                    try
                    {
                        // 收集该版本引用的全部 bundle 键。
                        foreach (var location in GetDownloadLocations(cached.Value.Locator))
                        {
                            var key = GetCacheKey(location);
                            if (key != null)
                                protectedKeys.Add(key);
                        }
                    }
                    finally
                    {
                        ReleaseDetachedCatalog(cached.Value.Handle, cached.Value.Locator);
                    }
                }

                // 逐个处理非保护版本。
                foreach (var manifest in knownManifests)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 内容相同的版本即使不在保护列表里也不必重复处理（可能由调用方重复传入）。
                    if (protectedManifests.Any(candidate => candidate.SameContent(manifest)))
                        continue;
                    // catalog 不存在说明该版本从未真正下载过，没有可清理的内容。
                    var cached = await TryLoadCachedCatalogAsync(manifest, cancellationToken);
                    if (cached == null)
                        continue;
                    try
                    {
                        // 只保留「有键且不在白名单」的 location，其余要么无键（非 bundle）要么仍被引用。
                        var locations = GetDownloadLocations(cached.Value.Locator)
                            .Where(location => GetCacheKey(location) is { } key && !protectedKeys.Contains(key))
                            .ToList();
                        ClearCachedVersions(locations, cancellationToken);
                    }
                    finally
                    {
                        ReleaseDetachedCatalog(cached.Value.Handle, cached.Value.Locator);
                    }

                    // 删掉该版本的 catalog 文件本身。
                    var catalogPath = GetCatalogPath(manifest);
                    if (File.Exists(catalogPath))
                        File.Delete(catalogPath);
                    // 目录空了才删目录：避免删掉仍有其他版本文件的公共目录。
                    var directory = Path.GetDirectoryName(catalogPath);
                    if (directory != null && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
            }
            finally
            {
                _updateOperationGate.Release();
            }
        }

        /// <summary>
        /// 尝试加载某个版本在本地缓存的 catalog。
        /// </summary>
        /// <param name="manifest">版本清单。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>成功时返回句柄与 locator；catalog 不存在时返回 null。</returns>
        /// <remarks>
        /// 返回的 locator 已经从 Addressables 中摘除（游离态），调用方用完必须调用
        /// <see cref="ReleaseDetachedCatalog"/> 释放，否则会泄漏句柄。
        /// 这里调用 BuildRoutes 只为复用「catalog 引用了清单外文件」的校验，结果被丢弃。
        /// </remarks>
        private async Task<(AsyncOperationHandle<IResourceLocator> Handle, IResourceLocator Locator)?> TryLoadCachedCatalogAsync(
            ResourceVersionManifest manifest,
            CancellationToken cancellationToken)
        {
            // 即使只是清理，也要先做上限校验：损坏的清单可能声明出天文数字的大小。
            ValidateDownloadLimits(manifest);
            var path = GetCatalogPath(manifest);
            // 文件不存在属于正常情况（该版本没下载过），用 null 表达而不是抛异常。
            if (!File.Exists(path))
                return null;
            ReadCatalogBytes(path, manifest);
            // 加载为游离 catalog：不参与地址解析，只用于读取 location 列表。
            var handle = await LoadDetachedCatalogAsync(path, cancellationToken);
            try
            {
                EnsureSucceeded(handle, "load cached Addressables catalog for cleanup");
                // 取到 locator 后立刻摘除，避免它在清理期间被用于地址解析。
                var locator = handle.Result ?? throw new OperationException("Addressables returned a null content catalog.");
                UnityAddressables.RemoveResourceLocator(locator);
                // 复用 BuildRoutes 的完整性校验（catalog 引用清单外文件 → 抛异常），结果不需要。
                _ = BuildRoutes(locator, manifest);
                return (handle, locator);
            }
            catch
            {
                // 失败时连同句柄一起释放，防止泄漏。
                ReleaseDetachedCatalog(handle, null);
                throw;
            }
        }

        /// <summary>
        /// 把磁盘上的 catalog 加载成一个游离的 locator。
        /// </summary>
        /// <param name="catalogPath">catalog 文件绝对路径。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>catalog 句柄，句柄的 Result 即 locator。</returns>
        /// <exception cref="OperationException">加载失败时抛出。</exception>
        /// <remarks>
        /// <c>autoReleaseHandle: false</c> 是必须的：句柄的所有权要交给调用方（候选状态或临时清理），
        /// 生命周期远长于本方法。
        /// 失败清理同样要处理「操作仍在跑」的情况，逻辑与资产加载一致。
        /// </remarks>
        private async Task<AsyncOperationHandle<IResourceLocator>> LoadDetachedCatalogAsync(
            string catalogPath,
            CancellationToken cancellationToken)
        {
            // 用 file:// URL 加载本地 catalog：Addressables 只接受 URL 形式。
            var handle = UnityAddressables.LoadContentCatalogAsync(ResourceUpdateHttp.FileUrl(catalogPath), autoReleaseHandle: false);
            try
            {
                // 等待加载完成，期间可取消。
                await AsyncUtility.WithCancellation(handle.Task, cancellationToken);
                EnsureSucceeded(handle, "load Addressables catalog");
                return handle;
            }
            catch
            {
                // 失败：catalog 可能已经被部分注册进 Addressables，必须一并摘除，
                // 否则下次加载同一路径会拿到脏 locator。
                if (handle.IsValid())
                {
                    // 已完成：直接摘除并释放。
                    if (handle.IsDone)
                    {
                        RemoveDetachedCatalogLocators(catalogPath);
                        UnityAddressables.Release(handle);
                    }
                    else
                    {
                        // 未完成：等它结束后再摘除并释放，避免访问已释放句柄。
                        TrackLateOperation(handle, () =>
                        {
                            RemoveDetachedCatalogLocators(catalogPath);
                            UnityAddressables.Release(handle);
                        });
                    }
                }
                throw;
            }
        }

        /// <summary>
        /// 摘除由指定 catalog 文件产生的所有 locator。
        /// </summary>
        /// <param name="catalogPath">catalog 文件路径。</param>
        /// <remarks>
        /// 按 CatalogLocation 匹配而不是「最后一个 locator」：并发加载多个 catalog 时，
        /// 顺序无法保证，只能按来源识别。
        /// </remarks>
        private static void RemoveDetachedCatalogLocators(string catalogPath)
        {
            // ToArray 拷贝：循环体内会修改集合，直接遍历会抛「集合已被修改」。
            foreach (var locator in UnityAddressables.ResourceLocators.ToArray())
            {
                var info = UnityAddressables.GetLocatorInfo(locator);
                // CatalogLocation 可能为 null（程序化构造的 locator），必须判空。
                if (info != null && string.Equals(info.CatalogLocation.InternalId, catalogPath, StringComparison.OrdinalIgnoreCase))
                    UnityAddressables.RemoveResourceLocator(locator);
            }
        }

        /// <summary>
        /// 从磁盘缓存中删除指定的 bundle 版本。
        /// </summary>
        /// <param name="locations">待删除的 bundle location。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>无返回值。</returns>
        /// <exception cref="InvalidDataException">location 缺少 bundle 名或哈希时抛出。</exception>
        /// <exception cref="InvalidOperationException">bundle 仍被加载而无法删除时抛出。</exception>
        /// <exception cref="PlatformNotSupportedException">平台未开启缓存功能时抛出。</exception>
        /// <remarks>
        /// <c>ENABLE_CACHING</c> 之外直接抛异常：没有缓存支持时 Addressables 根本不写磁盘缓存，
        /// 静默跳过会让上层误以为清理成功，磁盘占用却一直不下降。
        /// </remarks>
        private static void ClearCachedVersions(
            IReadOnlyList<IResourceLocation> locations,
            CancellationToken cancellationToken)
        {
#if ENABLE_CACHING
            foreach (var location in locations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 没有 bundle 名或哈希就无法定位缓存条目，属于 catalog 异常。
                if (location.Data is not AssetBundleRequestOptions options ||
                    string.IsNullOrEmpty(options.BundleName) || string.IsNullOrEmpty(options.Hash))
                    throw new InvalidDataException("Addressables cache entry does not contain a valid bundle name and hash.");
                // ClearCachedVersion 返回 false 表示 bundle 正在被加载或文件被占用。
                // 此时不能假装成功——它是「清理没做干净」的唯一信号。
                if (!Caching.ClearCachedVersion(options.BundleName, Hash128.Parse(options.Hash)))
                    throw new InvalidOperationException(
                        $"Addressables bundle '{options.BundleName}' could not be removed because it is still loaded or unavailable.");
            }
#else
            throw new PlatformNotSupportedException("Addressables cache cleanup is not supported on this platform.");
#endif
        }

        /// <summary>
        /// 读取并校验缓存中的 catalog 文件。
        /// </summary>
        /// <param name="path">catalog 路径。</param>
        /// <param name="manifest">清单，用于取得期望的大小与哈希。</param>
        /// <returns>catalog 字节内容。</returns>
        /// <exception cref="InvalidDataException">清单缺少元数据条目、大小或哈希不匹配时抛出。</exception>
        /// <remarks>
        /// 先比对长度再读全文：长度不符时没必要把可能高达几十 MB 的文件读进内存。
        /// </remarks>
        private byte[] ReadCatalogBytes(string path, ResourceVersionManifest manifest)
        {
            // 从清单里找元数据条目。大小与哈希都以清单为准，磁盘文件只是被校验方。
            var metadata = manifest.Files.FirstOrDefault(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata == null)
                throw new InvalidDataException("Addressables catalog metadata is missing from the resource manifest.");
            var info = new FileInfo(path);
            // 长度不符说明文件被截断或替换。大于 int.MaxValue 时下面的 ReadAllBytes 会溢出。
            if (info.Length != metadata.SizeBytes || metadata.SizeBytes > int.MaxValue)
                throw new InvalidDataException("Cached Addressables catalog does not match the persisted resource version.");
            var bytes = File.ReadAllBytes(path);
            // 再验一次哈希：长度可以伪造，内容不行。
            if (bytes.LongLength != metadata.SizeBytes ||
                !string.Equals(ResourceVersionManifest.ComputeSha256(bytes), manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Cached Addressables catalog does not match the persisted resource version.");
            return bytes;
        }

        /// <summary>
        /// 校验清单声明的下载量与元数据大小是否在配置上限内。
        /// </summary>
        /// <param name="manifest">待校验清单。</param>
        /// <exception cref="InvalidDataException">超出上限时抛出。</exception>
        /// <remarks>
        /// 用 First 而不是 FirstOrDefault：调用方已通过清单校验，元数据条目必然存在，
        /// 这里缺少条目说明代码路径出错，抛异常比静默跳过更合适。
        /// </remarks>
        private void ValidateDownloadLimits(ResourceVersionManifest manifest)
        {
            if (manifest.DownloadSizeBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("Addressables release exceeds the configured download size limit.");
            // metadata 就是 catalog 文件本身，它的大小限制比普通资源严格得多（避免解析时爆内存）。
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("Addressables catalog exceeds the configured metadata size limit.");
        }

        /// <summary>
        /// 确保本地存在可用的 catalog 文件，必要时下载。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="allowDownload">是否允许下载。恢复场景传 false。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>catalog 的本地路径。</returns>
        /// <exception cref="FileNotFoundException">不允许下载且文件缺失时抛出。</exception>
        /// <exception cref="InvalidDataException">大小或哈希不符、超出上限时抛出。</exception>
        /// <remarks>
        /// 「本地已有但已损坏」时的行为取决于 <paramref name="allowDownload"/>：
        /// 允许下载则忽略损坏文件重新下载（catch 块故意为空），不允许则直接失败。
        /// 下载后先写临时文件再替换，避免掉电留下半个 catalog ——
        /// 半个 catalog 比没有 catalog 更糟，它会被当成「已存在」而反复解析失败。
        /// </remarks>
        private async Task<string> EnsureCatalogFileAsync(
            ResourceVersionManifest manifest,
            bool allowDownload,
            CancellationToken cancellationToken)
        {
            // catalog 按版本目录存放，路径由清单的 ContentPath 决定。
            var path = GetCatalogPath(manifest);
            if (File.Exists(path))
            {
                try
                {
                    // 本地已存在：先校验，通过则直接复用，省掉一次下载。
                    ReadCatalogBytes(path, manifest);
                    return path;
                }
                // 不允许下载时，损坏就是终局，包装成明确的错误。
                catch (Exception exception) when (!allowDownload)
                {
                    throw new InvalidDataException("Cached Addressables catalog is invalid.", exception);
                }
                // 允许下载时，只有「文件层面的问题」才可以重下；其它异常（例如内存不足）继续向上抛。
                catch (Exception exception) when (allowDownload &&
                    exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                }
            }
            // 走到这里说明本地没有可用 catalog 且不允许下载。
            if (!allowDownload)
                throw new FileNotFoundException("Cached Addressables catalog is missing.", path);

            // 下载前再次确认大小上限，避免刚校验完配置又被改（虽然已禁止，但这是廉价的双保险）。
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            if (metadata.SizeBytes <= 0 || metadata.SizeBytes > int.MaxValue || metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("Addressables catalog size is invalid or exceeds the configured metadata limit.");
            // 拼出远端地址：基础地址 + 内容目录 + 元数据文件名。
            var url = ResourceUpdateHttp.Combine(
                _updateConfig.RemoteContentBaseUrl, manifest.ContentPath, manifest.MetadataFileName);
            var bytes = await ResourceUpdateHttp.GetAsync(
                url,
                _updateConfig.RequestTimeoutSeconds,
                _updateConfig.RetryCount,
                (int)metadata.SizeBytes,
                cancellationToken);
            // 下载完成后必须逐字节校验：CDN 返回错误页、被截断的响应都会在这里被拦下。
            if (bytes.LongLength != metadata.SizeBytes ||
                !string.Equals(ResourceVersionManifest.ComputeSha256(bytes), manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Downloaded Addressables catalog does not match the resource manifest.");

            // 目录可能不存在（首次下载该版本）。
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 临时文件 + 原子替换：保证崩溃时不会留下半截 catalog。
            var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporaryPath, bytes);
                // 已有文件走 Replace（原子），否则直接 Move。
                if (File.Exists(path))
                    File.Replace(temporaryPath, path, null);
                else
                    File.Move(temporaryPath, path);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            return path;
        }

        /// <summary>
        /// 计算 catalog 的本地缓存路径，并做完整的路径穿越校验。
        /// </summary>
        /// <param name="manifest">版本清单。</param>
        /// <returns>catalog 绝对路径。</returns>
        /// <exception cref="InvalidDataException">内容目录或文件名非法，或最终路径逃出缓存根目录时抛出。</exception>
        /// <remarks>
        /// 三重防护：逐段校验 -> GetFullPath 归一化 -> 前缀比对。
        /// 只做字符检查是不够的，<c>a/../../b</c> 这类输入在拼接后可能逃出根目录，
        /// 必须用归一化后的绝对路径再确认一次前缀。
        /// </remarks>
        private string GetCatalogPath(ResourceVersionManifest manifest)
        {
            // 逐段校验内容目录，同时校验文件名，任何一项可疑就直接拒绝。
            if (string.IsNullOrEmpty(manifest.ContentPath) || manifest.ContentPath.Contains('\\') ||
                manifest.ContentPath.Split('/').Any(segment =>
                    string.IsNullOrWhiteSpace(segment) || segment is "." or ".." ||
                    segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                string.IsNullOrWhiteSpace(manifest.MetadataFileName) ||
                manifest.MetadataFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                manifest.MetadataFileName.Contains('/') || manifest.MetadataFileName.Contains('\\') ||
                manifest.MetadataFileName.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("Addressables catalog path is invalid.");
            // 缓存根目录固定在 persistentDataPath 下，与状态文件同级但分目录。
            var root = Path.GetFullPath(Path.Combine(
                Application.persistentDataPath, "CommonFrame", "ResourceUpdates", "Addressables", _packageName, "Catalogs"));
            // 归一化：把 .. 与 . 解析掉，得到真实的最终路径。
            var path = Path.GetFullPath(Path.Combine(root, manifest.ContentPath, manifest.MetadataFileName));
            // 前缀比对必须带分隔符，否则 /CatalogsEvil 会被误判为 /Catalogs 的子路径。
            if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Addressables catalog path escapes its cache root.");
            return path;
        }

        /// <summary>
        /// 由 catalog 构建「缓存键 → 内容目录」的路由表。
        /// </summary>
        /// <param name="locator">catalog 的 locator。</param>
        /// <param name="manifest">版本清单。</param>
        /// <returns>路由表，键为 bundle 名 + 哈希。</returns>
        /// <exception cref="InvalidDataException">catalog 引用了清单中没有声明的文件时抛出。</exception>
        /// <remarks>
        /// 路由表是 <c>InternalIdTransformFunc</c> 的数据源：地址解析时凭它决定某个 bundle 该去哪个内容目录取。
        /// 同时它也是一道完整性闸门——catalog 引用了清单外的文件，说明清单与 catalog 不配套，
        /// 此时放行会导致运行期 404。
        /// </remarks>
        private Dictionary<string, string> BuildRoutes(IResourceLocator locator, ResourceVersionManifest manifest)
        {
            // 清单里的文件名集合，用于交叉校验。
            var files = new HashSet<string>(manifest.Files.Select(file => file.FileName), StringComparer.OrdinalIgnoreCase);
            var routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var location in GetDownloadLocations(locator))
            {
                // 从 InternalId 里截出文件名（去掉查询串并反转义）。
                var fileName = GetLocationFileName(location.InternalId);
                // 清单与 catalog 必须一一对应，否则说明构建产物被替换或清单配置错误。
                if (!files.Contains(fileName))
                    throw new InvalidDataException($"Addressables catalog references unlisted resource file '{fileName}'.");
                // 无键的 location 不是 bundle（例如内置资源），不需要路由。
                var key = GetCacheKey(location);
                if (key != null)
                    // 路由值只记内容目录，文件名在解析时从 InternalId 现取。
                    routes[key] = manifest.ContentPath;
            }
            return routes;
        }

        /// <summary>
        /// 取出 locator 中所有「有大小信息」的 location，即真正需要下载的 bundle。
        /// </summary>
        /// <param name="locator">catalog 的 locator。</param>
        /// <returns>去重后的下载目标列表。</returns>
        /// <remarks>
        /// 用 <c>ILocationSizeData</c> 过滤：只有实现了该接口的 location 才对应可下载的 bundle，
        /// 其余（场景、内置资源、程序集）不参与依赖下载。
        /// 去重是必要的：同一个 bundle 会被多条地址引用，不去重会让下载量统计翻倍。
        /// </remarks>
        private static List<IResourceLocation> GetDownloadLocations(IResourceLocator locator)
        {
            // 结果列表，保持 locator 的原始顺序，便于日志对照。
            var locations = new List<IResourceLocation>();
            // 去重集合。无缓存键时退化为 PrimaryKey + InternalId 的组合键。
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var location in locator.AllLocations)
            {
                // 没有大小信息的 location 不是可下载的 bundle，跳过。
                if (location.Data is not ILocationSizeData)
                    continue;
                // 优先用 bundle 名 + 哈希做键：这才是 Addressables 的缓存身份。
                var key = GetCacheKey(location) ?? location.PrimaryKey + "\n" + location.InternalId;
                if (keys.Add(key))
                    locations.Add(location);
            }
            return locations;
        }

        /// <summary>批量把 location 重写为「带内容目录」的版本。</summary>
        /// <param name="locations">原始 location。</param>
        /// <param name="contentPath">目标内容目录。</param>
        /// <returns>重写后的 location 列表。</returns>
        private static List<IResourceLocation> CreateDownloadLocations(
            IEnumerable<IResourceLocation> locations,
            string contentPath)
            => locations.Select(location => CreateDownloadLocation(location, contentPath)).ToList();

        /// <summary>
        /// 把单个 location 重写成「bundle 请求选项里带内容目录」的版本。
        /// </summary>
        /// <param name="location">原始 location。</param>
        /// <param name="contentPath">内容目录。</param>
        /// <returns>新的 location；非 bundle location 原样返回。</returns>
        /// <remarks>
        /// 递归重写依赖：Addressables 用一个 location 的依赖树驱动下载，只重写根节点会导致依赖仍指向旧目录。
        /// 用 <see cref="ManagedAssetBundleRequestOptions"/> 而不是直接改原对象，
        /// 是为了不污染 locator 里的共享实例（同一个 options 可能被多处引用）。
        /// </remarks>
        private static IResourceLocation CreateDownloadLocation(IResourceLocation location, string contentPath)
        {
            if (location.Data is not AssetBundleRequestOptions options)
                return location;
            // 依赖可能为 null（叶子节点），统一成空数组避免后续空引用。
            var dependencies = location.Dependencies == null
                ? Array.Empty<IResourceLocation>()
                : location.Dependencies.Select(dependency => CreateDownloadLocation(dependency, contentPath)).ToArray();
            // 复制出一个新 location：ProviderId、类型、依赖都沿用原值，只替换 Data。
            return new ResourceLocationBase(
                location.PrimaryKey,
                location.InternalId,
                location.ProviderId,
                location.ResourceType,
                new ManagedAssetBundleRequestOptions(options, contentPath),
                dependencies);
        }

        /// <summary>
        /// 生成 location 的缓存键。非 bundle location 返回 null。
        /// </summary>
        /// <param name="location">目标 location。</param>
        /// <returns>缓存键，或 null。</returns>
        /// <remarks>
        /// 依赖末尾的换行号而非字符串拼接：bundle 名与哈希都可能含分隔符，用换行保证不会歧义。
        /// </remarks>
        private static string? GetCacheKey(IResourceLocation location)
            => location.Data is AssetBundleRequestOptions options && !string.IsNullOrEmpty(options.BundleName)
                ? options.BundleName + "\n" + options.Hash
                : null;

        /// <summary>
        /// 从 InternalId 中取出文件名。
        /// </summary>
        /// <param name="internalId">资源内部地址，可能带查询串。</param>
        /// <returns>解码后的文件名。</returns>
        /// <remarks>
        /// 先截掉查询串再取最后一段：Addressables 的远端地址常带 hash 查询参数，
        /// 不截掉会把参数当成文件名的一部分。
        /// </remarks>
        private static string GetLocationFileName(string internalId)
        {
            // 统一分隔符后按最后一个 / 截取，兼容 Windows 反斜杠路径。
            var path = internalId.Split('?')[0].Replace('\\', '/');
            // InternalId 是 URL 编码过的，转义后才能与清单里的文件名比对。
            var name = path.Substring(path.LastIndexOf('/') + 1);
            return Uri.UnescapeDataString(name);
        }

        /// <summary>
        /// 捕获当前生效状态，用于回滚。
        /// </summary>
        /// <returns>当前状态；没有任何生效状态时返回空的随包状态。</returns>
        /// <remarks>
        /// 普通字段读取不加锁也能工作，但这里加了锁：保证读到的是「某一次完整的切换结果」，
        /// 而不是切换途中的中间值。
        /// </remarks>
        private CatalogState CaptureCurrentState()
        {
            lock (_updateGate)
            {
                // 已激活热更版本：直接返回，它自身持有句柄。
                if (_activeState != null)
                    return _activeState;
                // 尚未激活过：返回随包状态的快照（它的 locator 是内置的，不需要额外句柄）。
                if (_initialState != null)
                    return _initialState;
                // 极端情况（初始化尚未完成）：返回空状态，回滚时等价于「什么都不做」。
                return new CatalogState
                {
                    Routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Locators = new List<ResourceLocatorInfo>()
                };
            }
        }

        /// <summary>
        /// 把 Addressables 的 locator 注册表切换到指定状态，并更新路由表。
        /// </summary>
        /// <param name="state">目标状态。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 先摘旧再挂新，顺序不能反：Addressables 在挂载 locator 时会按优先级排序，
        /// 若旧 locator 仍在，同一地址可能仍被旧 locator 抢先解析。
        /// 摘除时遍历的是「当前状态」的 locator 列表，而不是全局列表——
        /// 只应该摘掉我们自己管理的那些，别人的 locator 不能动。
        /// </remarks>
        private void ApplyCatalogState(CatalogState state)
        {
            lock (_updateGate)
            {
                // 取当前状态的 locator 集合：_activeState 优先，其次初始化快照。
                var currentLocators = _activeState?.Locators ?? _initialState?.Locators ?? new List<ResourceLocatorInfo>();
                // 逐个摘除。RemoveResourceLocator 对不在集合中的 locator 是安全的空操作。
                foreach (var info in currentLocators)
                    UnityAddressables.RemoveResourceLocator(info.Locator);
                foreach (var info in state.Locators)
                {
                    // 判重后再挂：某些 locator 可能同时属于新旧状态（例如共享的依赖 catalog）。
                    if (!UnityAddressables.ResourceLocators.Contains(info.Locator))
                        UnityAddressables.AddResourceLocator(info.Locator, info.LocalHash, info.CatalogLocation);
                }
                // 原子地更新两个字段：状态与路由必须一起换，否则解析会用到不匹配的目录。
                _activeState = state;
                _activeRoutes = state.Routes;
            }
        }

        /// <summary>
        /// 校验当前编辑器模式是否支持受管热更。
        /// </summary>
        /// <exception cref="NotSupportedException">编辑器处于 Use Asset Database 模式时抛出。</exception>
        /// <remarks>
        /// 只在编辑器下生效，因此整段包在 <c>UNITY_EDITOR</c> 中，不进包体。
        /// 该模式下 locator 直接读工程资产、不报告任何可下载 location，
        /// 热更后的内容永远不会被解析到，表现为「激活成功但资源没变」，
        /// 因此必须显式拒绝，并提示切换到 Use Existing Build。
        /// </remarks>
        private static void EnsureManagedUpdatesSupported()
        {
#if UNITY_EDITOR
            // The asset database locator reports no locations and stays ahead of every catalog, so an
            // activated release would never be the one that resolves addresses.
            // 按类型名判断而不是引用类型：AssetDatabase 模式的 locator 类型位于编辑器程序集，
            // 运行时代码无法直接引用它。
            foreach (var locator in UnityAddressables.ResourceLocators)
            {
                if (locator.GetType().Name == "AddressableAssetSettingsLocator")
                    throw new NotSupportedException(
                        "Managed Addressables content updates require the 'Use Existing Build' play mode script or a player build, not 'Use Asset Database'.");
            }
#endif
        }

        /// <summary>
        /// 收集当前所有「带内容」的 locator 信息，作为随包状态的快照。
        /// </summary>
        /// <param name="excluded">需要排除的 locator（通常是刚加载的候选）。</param>
        /// <returns>locator 信息列表。</returns>
        /// <remarks>
        /// 只保留含 <c>ILocationSizeData</c> 的 locator：设置类、编辑器类的 locator 没有可下载内容，
        /// 把它们存进状态会在回滚时产生噪音。
        /// </remarks>
        private static List<ResourceLocatorInfo> GetContentLocatorInfos(IResourceLocator? excluded)
        {
            var result = new List<ResourceLocatorInfo>();
            // ToArray 快照：遍历期间 Addressables 的集合可能变化。
            foreach (var locator in UnityAddressables.ResourceLocators.ToArray())
            {
                // 排除候选 locator，避免它被误当成随包资源的一部分。
                if (ReferenceEquals(locator, excluded))
                    continue;
                // 逐 location 判断是否含可下载内容，命中即可提前退出。
                var hasContent = false;
                foreach (var location in locator.AllLocations)
                {
                    if (location.Data is ILocationSizeData)
                    {
                        hasContent = true;
                        break;
                    }
                }
                // 纯设置类 locator：没有可下载内容，不需要纳入状态。
                if (!hasContent)
                    continue;
                // GetLocatorInfo 返回 null 说明 locator 已失效，跳过。
                var info = UnityAddressables.GetLocatorInfo(locator);
                if (info != null)
                    result.Add(info);
            }
            return result;
        }

        /// <summary>
        /// 丢弃候选状态并释放其句柄。用于「准备被放弃」的所有路径。
        /// </summary>
        /// <returns>无返回值。</returns>
        private void DiscardPrepared()
        {
            // 先在锁内把字段清空，再在锁外释放句柄：释放可能很慢，不能在锁内做。
            AsyncOperationHandle<IResourceLocator>? handle;
            lock (_updateGate)
            {
                handle = _preparedCatalogHandle;
                _preparedCatalogHandle = null;
                _preparedLocator = null;
                _preparedManifest = null;
                _preparedRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            // IsValid 判断避免对已释放的句柄重复 Release。
            if (handle is { } value && value.IsValid())
                UnityAddressables.Release(value);
        }

        /// <summary>
        /// 清空候选字段，可选择是否释放句柄。
        /// </summary>
        /// <param name="releaseHandle">是否释放句柄。激活成功时传 false，因为所有权已转移。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 与 <see cref="DiscardPrepared"/> 的唯一区别就是这个开关，因此单独抽出来复用清空逻辑。
        /// </remarks>
        private void ClearPrepared(bool releaseHandle)
        {
            AsyncOperationHandle<IResourceLocator>? handle;
            lock (_updateGate)
            {
                handle = _preparedCatalogHandle;
                _preparedCatalogHandle = null;
                _preparedLocator = null;
                _preparedManifest = null;
                _preparedRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            // 只有调用方明确要求时才释放；激活路径传 false，句柄已归 nextState 所有。
            if (releaseHandle && handle is { } value && value.IsValid())
                UnityAddressables.Release(value);
        }

        /// <summary>
        /// 释放一个游离 catalog：先从 Addressables 摘除 locator，再释放句柄。
        /// </summary>
        /// <param name="handle">catalog 句柄。</param>
        /// <param name="locator">对应的 locator，可为 null。</param>
        /// <remarks>
        /// 顺序不能反：先释放句柄再摘 locator，会在注册表里留下一个指向已释放对象的 locator，
        /// 后续地址解析会直接崩溃。
        /// </remarks>
        private static void ReleaseDetachedCatalog(AsyncOperationHandle<IResourceLocator> handle, IResourceLocator? locator)
        {
            // locator 可能为 null（加载就失败了），必须判空。
            if (locator != null)
                UnityAddressables.RemoveResourceLocator(locator);
            if (handle.IsValid())
                UnityAddressables.Release(handle);
        }

        /// <summary>
        /// 释放一个 catalog 状态的句柄。
        /// </summary>
        /// <param name="state">要释放的状态，可为 null。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 不摘 locator：调用方在丢弃状态前已经处理过注册表。
        /// 用模式匹配同时完成 null 判断与取值，避免多写两层 if。
        /// </remarks>
        private static void ReleaseCatalogState(CatalogState? state)
        {
            // state 为 null 或没有句柄时无事可做。
            if (state?.Handle is not { } handle || !handle.IsValid())
                return;
            // IsValid 判断：句柄可能已被其它路径释放（例如激活失败的清理）。
            UnityAddressables.Release(handle);
        }

        /// <summary>
        /// 把一个「被放弃但仍在跑」的下载登记为待回收任务。
        /// </summary>
        /// <param name="download">下载句柄。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 取消只让调用方不再等待，底层下载仍在继续；此时 Release 会让 Addressables 在回调里访问已释放句柄。
        /// 因此必须等它自然结束再释放，代价是磁盘 IO 会继续跑一会儿。
        /// </remarks>
        private void TrackPendingDownload(AsyncOperationHandle download)
        {
            // 用 TaskCompletionSource 作为「回收完成」的信号，登记到 _pendingDownloads 供 WaitForPendingOperationsAsync 等待。
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_updateGate)
                _pendingDownloads.Add(completion.Task);
            // allowDisposed: true —— 关闭流程中也可能走到这里，不能因为已释放就抛异常。
            _ = TrackUpdateOperationAsync(ObserveDownloadAsync(download, completion), allowDisposed: true);
        }

        /// <summary>
        /// 观察一个被放弃的下载，结束后释放句柄并注销登记。
        /// </summary>
        /// <param name="handle">下载句柄。</param>
        /// <param name="completion">回收完成信号。</param>
        /// <returns>完成的任务。</returns>
        private async Task ObserveDownloadAsync(AsyncOperationHandle handle, TaskCompletionSource<bool> completion)
        {
            // 只等待，不关心结果：下载失败与否都要走释放流程。
            try
            {
                await handle.Task;
            }
            catch
            {
            }
            finally
            {
                // finally 中的顺序：先释放句柄，再注销登记，最后报告完成。
                // 反过来的话，等待方可能在句柄释放之前就被唤醒。
                if (handle.IsValid())
                    UnityAddressables.Release(handle);
                // 注销登记，避免集合无限增长。
                lock (_updateGate)
                    _pendingDownloads.Remove(completion.Task);
                // 用 Try：极端并发下可能已由其它路径完成。
                completion.TrySetResult(true);
            }
        }

        /// <summary>
        /// 登记一个「未完成就失败」的操作，等它结束后执行释放。
        /// </summary>
        /// <param name="handle">操作句柄，仅用于等待完成。</param>
        /// <param name="release">释放动作。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 与 <see cref="TrackPendingDownload"/> 的区别是释放动作由调用方提供（可能是 Release，也可能是
        /// ReleaseInstance 或「先摘 locator 再 Release」），因此这里用委托把差异外置。
        /// </remarks>
        private void TrackLateOperation(AsyncOperationHandle handle, Action release)
        {
            // 同样用 TCS 作为完成信号登记到 _lateOperations。
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_updateGate)
                _lateOperations.Add(completion.Task);
            // 即发即忘：异常由 ObserveLateOperationAsync 捕获并写入 completion。
            _ = ObserveLateOperationAsync(handle, release, completion);
        }

        /// <summary>等待操作结束并执行释放，然后注销登记。</summary>
        /// <param name="handle">操作句柄。</param>
        /// <param name="release">释放动作。</param>
        /// <param name="completion">完成信号。</param>
        /// <returns>完成的任务。</returns>
        private async Task ObserveLateOperationAsync(
            AsyncOperationHandle handle,
            Action release,
            TaskCompletionSource<bool> completion)
        {
            // 操作本身失败与否都要释放，因此这里只等待不传播。
            try
            {
                await handle.Task;
            }
            catch
            {
            }
            finally
            {
                // 释放动作本身可能抛异常（例如 Addressables 内部状态不一致），
                // 用 TrySetException 把它交给等待方，而不是让它在即发即忘的任务里被吞掉。
                try
                {
                    release();
                    completion.TrySetResult(true);
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
                finally
                {
                    // 无论成功失败都注销，保证 WaitForPendingOperationsAsync 能收敛。
                    lock (_updateGate)
                        _lateOperations.Remove(completion.Task);
                }
            }
        }

        /// <summary>
        /// 等待所有在途下载与延迟释放完成。
        /// </summary>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 循环而不是一次性等待：等待期间可能又有新的任务被登记（例如另一个取消的下载），
        /// 必须一直等到集合为空，才能保证「此后不会再有后台操作触碰 locator」。
        /// </remarks>
        private async Task WaitForPendingOperationsAsync()
        {
            // 循环直到没有待处理任务。
            while (true)
            {
                Task[] pending;
                lock (_updateGate)
                    pending = _pendingDownloads.Concat(_lateOperations).ToArray();
                // 集合为空即可返回，这是唯一的正常出口。
                if (pending.Length == 0)
                    return;
                // 等待当前这一批；它们完成后可能又出现新的，由外层循环继续处理。
                await Task.WhenAll(pending);
            }
        }

        /// <summary>
        /// 把一个延迟启动的热更操作包装成可追踪任务。
        /// </summary>
        /// <param name="operationFactory">操作工厂。用工厂而非现成任务，是为了在登记之后再启动。</param>
        /// <returns>代表该操作的任务。</returns>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        /// <remarks>
        /// 「先登记再启动」保证释放流程不会漏掉刚创建的任务：
        /// 若先启动再登记，存在极短的时间窗，Dispose 可能刚好在这个窗口内完成等待并释放句柄，
        /// 而新任务随后才去访问它。
        /// </remarks>
        private Task TrackUpdateOperationAsync(Func<Task> operationFactory)
        {
            // 对外任务与内部任务分离：内部任务完成后还要做注销，对外任务只反映业务结果。
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 登记与释放标志检查在同一把锁里，避免竞态。
            lock (_updateGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
                // 先登记占位，再启动真正的操作。
                _updateOperations.Add(completion.Task);
            }

            // 工厂可能同步抛异常（例如参数校验失败），必须捕获并转交给任务。
            Task operation;
            try
            {
                operation = operationFactory();
            }
            catch (Exception exception)
            {
                // 同步失败：注销登记并把异常交给调用方，形态与异步失败一致。
                lock (_updateGate)
                    _updateOperations.Remove(completion.Task);
                completion.TrySetException(exception);
                return completion.Task;
            }
            // 用 ContinueWith 而不是 await：这里是同步方法，且需要在任何调度器上都执行注销。
            // ExecuteSynchronously 保证操作已完成时立刻执行，不留额外延迟。
            _ = operation.ContinueWith(completed =>
            {
                lock (_updateGate)
                    _updateOperations.Remove(completion.Task);
                // 取消要保真：调用方需要能区分「取消」与「失败」。
                if (completed.IsCanceled)
                    completion.TrySetCanceled();
                // AggregateException 直接透传，调用方 await 时会自动解包。
                else if (completed.IsFaulted)
                    completion.TrySetException(completed.Exception!);
                else
                    completion.TrySetResult(true);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return completion.Task;
        }

        /// <summary>
        /// 把一个已有任务登记为热更任务。
        /// </summary>
        /// <param name="operation">已启动的任务。</param>
        /// <param name="allowDisposed">是否允许在已释放状态下登记。关闭流程内部使用。</param>
        /// <returns>原任务。</returns>
        /// <exception cref="ObjectDisposedException">已释放且不允许时抛出。</exception>
        /// <remarks>
        /// 这个重载不做结果转换，直接把任务原样返回，因此异常与取消语义完全保真。
        /// </remarks>
        private Task TrackUpdateOperationAsync(Task operation, bool allowDisposed = false)
        {
            lock (_updateGate)
            {
                // allowDisposed 用于「关闭流程自己发起的回收任务」，否则会自己把自己挡住。
                if (Volatile.Read(ref _disposed) != 0 && !allowDisposed)
                    throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
                _updateOperations.Add(operation);
            }
            // 完成后注销。异常不需要在这里处理：调用方会自己 await 原任务。
            _ = operation.ContinueWith(completed =>
            {
                lock (_updateGate)
                    _updateOperations.Remove(operation);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return operation;
        }

        /// <summary>
        /// 释放热更侧：置标志 → 等所有在途任务 → 丢弃候选 → 摘 locator → 还原回调 → 释放句柄。
        /// </summary>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 顺序非常关键：
        /// 1) 先置标志，阻止新任务进入；
        /// 2) 等所有任务结束，否则它们可能正在使用下面要释放的 locator；
        /// 3) 先把活跃 locator 从注册表摘掉再释放句柄，避免注册表里留下悬空引用；
        /// 4) 还原 InternalIdTransformFunc 时必须确认「当前挂的仍是我们的委托」，
        ///    否则会把别人后来安装的回调覆盖掉。
        /// 不释放 _initialState 的句柄：它对应随包资源，由 Addressables 自己管理。
        /// </remarks>
        private async Task DisposeUpdateProviderCoreAsync()
        {
            // 第一步就置位：此后所有新操作都会在登记时失败。
            Volatile.Write(ref _disposed, 1);
            // 循环等待任务集合清空：与 WaitForPendingOperationsAsync 同理，等待期间可能有新任务被登记。
            while (true)
            {
                // 快照后再等待，避免持锁 await。
                Task[] pending;
                lock (_updateGate)
                    pending = _updateOperations.ToArray();
                if (pending.Length == 0)
                    break;
                // 吞掉异常：任务失败已经通过各自的 Task 报告过，这里只关心「它们都结束了」。
                try
                {
                    await Task.WhenAll(pending);
                }
                catch
                {
                }
            }

            // 取信号量，确保没有进行中的准备/激活/清理。
            await _updateOperationGate.WaitAsync();
            try
            {
                // 再等一次下载与延迟释放，它们可能引用 locator。
                await WaitForPendingOperationsAsync();
                // 丢弃候选并释放其句柄。
                DiscardPrepared();
                CatalogState? active;
                CatalogState? rollback;
                lock (_updateGate)
                {
                    active = _activeState;
                    rollback = _rollbackState;
                    _activeState = null;
                    _rollbackState = null;
                    // 先把活跃 locator 摘除，再在锁外释放句柄（释放可能很慢）。
                    if (active != null)
                    {
                        foreach (var info in active.Locators)
                            UnityAddressables.RemoveResourceLocator(info.Locator);
                    }
                    // 只在「当前挂的确实是我们的委托」时才还原，避免覆盖其他系统后来安装的回调。
                    if (_callbacksInstalled && ReferenceEquals(UnityAddressables.InternalIdTransformFunc, _installedIdTransform))
                        UnityAddressables.InternalIdTransformFunc = _previousIdTransform;
                    _callbacksInstalled = false;
                }
                // 锁外释放句柄：Release 会触发 Addressables 内部回调，持锁释放有死锁风险。
                ReleaseCatalogState(active);
                // 回滚状态同样需要释放；它与 active 可能是同一份，因此 ReleaseCatalogState 内部做了 IsValid 判断。
                ReleaseCatalogState(rollback);
            }
            finally
            {
                // 释放信号量并销毁它：本对象不再会被使用。
                _updateOperationGate.Release();
                _updateOperationGate.Dispose();
            }
        }

        /// <summary>已释放则抛 <see cref="ObjectDisposedException"/>。</summary>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        private void ThrowIfUpdateDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(AddressablesResourceProvider));
        }

        /// <summary>
        /// 查询某个 location 的路由内容目录。
        /// </summary>
        /// <param name="location">目标 location。</param>
        /// <returns>内容目录；该 bundle 不在生效路由表中时返回 null。</returns>
        /// <remarks>
        /// 被 <c>InternalIdTransformFunc</c> 高频调用，因此这里只做一次字典查询，不做任何校验或分配。
        /// </remarks>
        private string? FindRoute(IResourceLocation location)
        {
            // 非 bundle location 没有路由，返回 null 让调用方保持原样。
            var key = GetCacheKey(location);
            if (key == null)
                return null;
            // 加锁读字典：激活时会在另一个线程（或另一个 async 上下文）替换 _activeRoutes。
            lock (_updateGate)
            {
                if (_activeRoutes.TryGetValue(key, out var active))
                    return active;
            }
            return null;
        }

        /// <summary>
        /// 安装 <c>InternalIdTransformFunc</c>，这是热更「改写资源地址」的唯一入口。
        /// </summary>
        /// <returns>无返回值。</returns>
        /// <exception cref="InvalidOperationException">配置非法时抛出。</exception>
        /// <exception cref="ResourceUpdateException">配置校验失败时抛出。</exception>
        /// <remarks>
        /// 变换逻辑：先调用原有委托（保持与他人共存）取得基础地址，再看该 location 是否有内容目录；
        /// 有则把文件名拼到「远端基础地址 + 内容目录」上，没有则原样返回。
        /// 之所以要保留并调用原有委托，是因为项目里可能已有其他系统（例如 CDN 切换、
        /// 加密包重定向）在使用这个全局钩子，直接覆盖会让它们静默失效。
        /// </remarks>
        internal void ConfigureUpdateCallbacks()
        {
            lock (_updateGate)
            {
                // 已安装过或未启用热更则直接返回：重复安装会让委托链自我嵌套，地址被反复改写。
                if (_callbacksInstalled || !_updateConfig.Enabled)
                    return;
                // 安装前校验配置：URL 非法时越早失败越好，否则每次加载都会抛异常。
                _updateConfig.Validate();
                // 保存原委托，卸载时还原。
                _previousIdTransform = UnityAddressables.InternalIdTransformFunc;
                var remoteBaseUrl = _updateConfig.RemoteContentBaseUrl.TrimEnd('/');
                // 安装的委托必须是纯函数且无阻塞：它在每次地址解析时同步调用，内部持锁会影响加载吞吐。
                _installedIdTransform = location =>
                {
                    // 先让原有委托处理，保持与既有系统的兼容。
                    var transformed = _previousIdTransform?.Invoke(location) ?? location.InternalId;
                    // 优先取「准备/激活时显式写入的内容目录」，其次查生效路由表。
                    // 前者覆盖下载阶段（候选尚未生效）的地址解析。
                    var contentPath = location.Data is ManagedAssetBundleRequestOptions managed
                        ? managed.ContentPath
                        : FindRoute(location);
                    // 无内容目录说明是随包资源，原样返回。
                    if (contentPath == null)
                        return transformed;
                    // 从（可能已被原委托改写的）地址中取出文件名。
                    var fileName = GetLocationFileName(transformed);
                    return string.IsNullOrEmpty(fileName)
                        ? transformed
                        : ResourceUpdateHttp.Combine(remoteBaseUrl, contentPath, fileName);
                };
                // 最后才安装：前面任何一步抛异常都不会留下半个回调。
                UnityAddressables.InternalIdTransformFunc = _installedIdTransform;
                _callbacksInstalled = true;
            }
        }

        /// <summary>
        /// 带内容目录的 bundle 请求选项。用于在「下载/准备阶段」把地址指向候选目录。
        /// </summary>
        /// <remarks>
        /// 继承 <see cref="AssetBundleRequestOptions"/> 并复用它的拷贝构造函数，而不是手写全部字段：
        /// Addressables 的选项字段很多且随版本变化，拷贝构造能自动跟上。
        /// </remarks>
        private sealed class ManagedAssetBundleRequestOptions : AssetBundleRequestOptions
        {
            /// <summary>该 bundle 所属的内容目录。为空表示走默认（随包或生效）路径。</summary>
            public string ContentPath { get; }

            /// <summary>由原始选项复制并附加内容目录。</summary>
            /// <param name="options">原始选项。</param>
            /// <param name="contentPath">内容目录。</param>
            public ManagedAssetBundleRequestOptions(AssetBundleRequestOptions options, string contentPath)
                : base(options)
            {
                ContentPath = contentPath;
                // 关掉「加载时清理其他缓存版本」：热更需要同时保留多个版本（回滚依赖它们），
                // 开着这个开关会让 Addressables 在加载新版本时顺手删掉旧版本的缓存。
                // 保留旧版本才能实现「无需重新下载的瞬时回滚」。
                ClearOtherCachedVersionsWhenLoaded = false;
            }
        }

        /// <summary>
        /// 一套 catalog 状态：清单、句柄、路由表与 locator 列表。
        /// </summary>
        /// <remarks>
        /// 把「句柄」与「locator」绑定在一起管理，是为了让释放有唯一入口：
        /// 只要拿到一个 CatalogState，就知道该释放哪个句柄，不会漏也不会重复。
        /// 三个字段都可空：随包状态没有清单，空状态没有句柄。
        /// </remarks>
        private sealed class CatalogState
        {
            /// <summary>该状态对应的版本清单；null 表示随包资源。</summary>
            public ResourceVersionManifest? Manifest { get; set; }
            /// <summary>catalog 句柄。为 null 表示该状态不持有额外句柄（随包状态）。</summary>
            public AsyncOperationHandle<IResourceLocator>? Handle { get; set; }
            /// <summary>路由表。键为 bundle 名 + 哈希，值为内容目录。</summary>
            public Dictionary<string, string> Routes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>该状态需要注册到 Addressables 的 locator 列表。</summary>
            public List<ResourceLocatorInfo> Locators { get; set; } = new();
        }
    }
}
