#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.Networking;
using YooAsset;

namespace Frame.Resources.YooAsset
{
    /// <summary>
    /// <see cref="YooAssetResourceProvider"/> 的热更部分（partial）。
    /// </summary>
    /// <remarks>
    /// YooAsset 的热更模型与 Addressables 有本质差别：它没有「注册/注销 locator」这层间接，
    /// 而是直接切换包当前使用的「清单版本」（<c>LoadPackageManifestAsync</c>）。
    /// 因此这里的操作比 Addressables 侧短得多，但代价是：
    /// 切换版本会卸载该包的全部资源（<c>UnloadAllAssetsAsync</c>），
    /// 所以必须由上层（<see cref="ResourceService.BeginActivationAsync"/>）先确认没有活跃句柄。
    ///
    /// 另一个差异是文件系统分层：内置文件系统只读（随包资源），沙盒文件系统可写（下载内容）。
    /// 因此「准备」只是把文件下载进沙盒，「激活」只是让包去读另一个版本的清单。
    /// 回滚到随包版本时则要把内置清单文件重新种回沙盒，否则包找不到对应版本的清单。
    /// </remarks>
    public sealed partial class YooAssetResourceProvider
    {
        /// <summary>热更配置副本。<see cref="Configure"/> 注入，包初始化后不可更改。</summary>
        private ResourceUpdateConfig _updateConfig = new();
        /// <summary>串行化热更操作。YooAsset 的清单切换是全局状态，不能并发。</summary>
        private readonly SemaphoreSlim _updateOperationGate = new(1, 1);
        /// <summary>内置资源根目录（StreamingAssets 下）。随包清单从这里读取。</summary>
        private string _builtinRoot = string.Empty;
        /// <summary>沙盒根目录（persistentDataPath 下）。下载内容与清单文件都落在这里。</summary>
        private string _sandboxRoot = string.Empty;
        /// <summary>随包资源的版本号。回滚到随包资源时需要它。</summary>
        private string? _initialVersion;
        /// <summary>已准备完成、等待激活的清单。</summary>
        private ResourceVersionManifest? _preparedManifest;
        /// <summary>当前生效的清单。null 表示使用随包资源。</summary>
        private ResourceVersionManifest? _activeManifest;
        /// <summary>
        /// 远端文件名 → 内容目录的路由表。
        /// YooAsset 下载时只给文件名（不含目录），因此必须由我们自己记住每个文件属于哪个版本目录。
        /// </summary>
        private Dictionary<string, string> _remoteFilePaths = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>远端文件名 → SHA256。用于检测「同一文件名被两个版本用作不同内容」的冲突。</summary>
        private Dictionary<string, string> _remoteFileHashes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 注入配置。必须在包初始化之前调用。
        /// </summary>
        /// <param name="config">热更配置，不能为 null。</param>
        /// <exception cref="ArgumentNullException">config 为 null 时抛出。</exception>
        /// <exception cref="InvalidOperationException">包已创建（即已开始初始化）后调用时抛出。</exception>
        /// <remarks>
        /// 用「包是否已创建」而不是本类的初始化标志判断：包创建就意味着文件系统模式已经确定，
        /// 而并发数、URL 等参数会直接影响文件系统的构建。
        /// </remarks>
        public void Configure(ResourceUpdateConfig config)
        {
            lock (_cleanupGate)
            {
                // 包已创建说明初始化已经开始，此时改配置会让已构建的文件系统与新配置不一致。
                if (_package != null)
                    throw new InvalidOperationException("YooAsset update configuration cannot change after initialization.");
                _updateConfig = (config ?? throw new ArgumentNullException(nameof(config))).Clone();
            }
        }

        /// <summary>
        /// 恢复指定版本：使用沙盒中已有的清单与内容重建包状态。
        /// </summary>
        /// <param name="manifest">要恢复的版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>恢复完成的任务。</returns>
        /// <remarks>
        /// 先克隆清单再进入异步流程：调用方可能在方法返回后立即修改传入对象，
        /// 而后续流程会多次读取它（校验哈希、拼路径），必须拿到一份稳定快照。
        /// </remarks>
        public Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => RestoreCoreAsync(snapshot, token), cancellationToken);
        }

        /// <summary>
        /// 准备指定版本：预取清单、下载缺失内容，但不切换生效版本。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>准备完成的任务。</returns>
        /// <remarks>编辑器模拟模式下不支持，会直接抛 <see cref="NotSupportedException"/>。</remarks>
        public Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => PrepareCoreAsync(snapshot, progress, token), cancellationToken);
        }

        /// <summary>
        /// 激活指定版本。要求该版本已被准备过。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活完成的任务。</returns>
        /// <exception cref="InvalidOperationException">目标版本尚未准备时抛出。</exception>
        public Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest.Clone();
            return RunUpdateOperationAsync(token => ActivateCoreAsync(snapshot, token), cancellationToken);
        }

        /// <summary>
        /// 回滚。传 null 表示回到随包资源。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示随包资源。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>回滚完成的任务。</returns>
        /// <exception cref="InvalidOperationException">随包版本号不可用时抛出。</exception>
        public Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            var snapshot = manifest?.Clone();
            return RunUpdateOperationAsync(token => RollbackCoreAsync(snapshot, token), cancellationToken);
        }

        /// <summary>
        /// 清理缓存：删除不再被任何受保护版本使用的清单文件。
        /// </summary>
        /// <param name="knownManifests">已知版本。</param>
        /// <param name="protectedManifests">必须保留的版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>清理完成的任务。</returns>
        /// <remarks>
        /// 只清理清单文件，不清理 bundle：YooAsset 的 bundle 缓存由它自己的引用机制管理，
        /// 从外部删除正在使用的 bundle 会让包在下一次加载时直接崩溃。
        /// </remarks>
        public Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            // 传入的清单全部克隆：异步流程中会反复读取，不能依赖调用方持有期间不改。
            var known = knownManifests.Select(manifest => manifest.Clone()).ToArray();
            var protectedReleases = protectedManifests.Select(manifest => manifest.Clone()).ToArray();
            return RunUpdateOperationAsync(
                token => ClearCacheCoreAsync(known, protectedReleases, token),
                cancellationToken);
        }

        /// <summary>
        /// 恢复的核心实现：如果包已经是目标版本，只做校验；否则预取清单并确认内容完整后激活。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidOperationException">内容不完整（有缺失 bundle）时抛出。</exception>
        /// <remarks>
        /// 「恢复」与「准备」的区别只有一条：发现内容缺失时恢复报错而不是下载。
        /// 这样启动流程不会因为网络问题卡住，同时能明确区分「缓存坏了」与「从没下过」。
        /// </remarks>
        private async Task RestoreCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            // 取包并校验有效性，未初始化时给出明确错误。
            var package = GetInitializedPackage();
            ValidateDownloadLimits(manifest);
            // 登记远端路由：后续 YooAsset 下载时会用文件名来查 URL。
            RegisterRemoteFiles(manifest);
            // 包已经在目标版本上：无需任何操作，只校验清单哈希后直接记为生效。
            if (package.GetPackageVersion() == manifest.NativeVersion)
            {
                VerifyManifestHash(manifest);
                lock (_cleanupGate)
                {
                    _preparedManifest = manifest;
                    _activeManifest = manifest;
                }
                return;
            }
            // 预取清单：把该版本的清单文件从远端（或缓存）取到沙盒，YooAsset 才能创建下载器。
            var prefetch = package.PrefetchManifestAsync(
                new PrefetchManifestOptions(manifest.NativeVersion, _updateConfig.RequestTimeoutSeconds));
            await AwaitPrefetchAsync(prefetch, cancellationToken);
            EnsureSucceeded(prefetch, $"prefetch YooAsset manifest '{manifest.NativeVersion}'");
            // 校验清单文件的哈希，确保沙盒里的清单就是清单描述的那一份。
            VerifyManifestHash(manifest);
            var downloader = prefetch.CreateResourceDownloader(new ResourceDownloaderOptions(
                _updateConfig.MaximumConcurrency, _updateConfig.RetryCount));
            // 下载器只是用来查询缺失量，本方法不会调用 StartDownload。
            ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            // 恢复语义要求「零缺失」，否则说明沙盒内容被外部清理过。
            if (downloader.TotalDownloadCount != 0)
                throw new InvalidOperationException($"Cached YooAsset content is incomplete ({downloader.TotalDownloadCount} bundles missing).");
            // 切换包使用的清单版本，这才是真正让热更生效的动作。
            await ActivateManifestAsync(package, manifest.NativeVersion, cancellationToken);
            // 成功后同时更新「已准备」与「已生效」，两者在恢复场景下是同一个版本。
            lock (_cleanupGate)
            {
                _preparedManifest = manifest;
                _activeManifest = manifest;
            }
        }

        /// <summary>
/// 准备流程的编辑器版本：直接拒绝。
        /// </summary>
/// <param name="manifest">目标版本。</param>
/// <param name="progress">进度回调。</param>
/// <param name="cancellationToken">取消令牌。</param>
/// <exception cref="NotSupportedException">恒抛出。</exception>
        /// <remarks>
/// 编辑器模拟模式没有可写的沙盒与远端下载能力，受管热更整体不可用。
/// 直接抛出而不是静默降级：静默降级会让「编辑器里测着没问题、真机上没生效」的问题流到线上。
        /// </remarks>
#if UNITY_EDITOR
        private Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Managed YooAsset content updates require a development player build, not editor simulation.");
#else
        private async Task PrepareCoreAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken)
        {
            // 准备流程与恢复流程前半段完全一致：取包、校验、登记路由、预取清单、校验哈希。
            var package = GetInitializedPackage();
            ValidateDownloadLimits(manifest);
            RegisterRemoteFiles(manifest);
            var prefetch = package.PrefetchManifestAsync(
                new PrefetchManifestOptions(manifest.NativeVersion, _updateConfig.RequestTimeoutSeconds));
            await AwaitPrefetchAsync(prefetch, cancellationToken);
            EnsureSucceeded(prefetch, $"prefetch YooAsset manifest '{manifest.NativeVersion}'");
            VerifyManifestHash(manifest);
            var downloader = prefetch.CreateResourceDownloader(new ResourceDownloaderOptions(
                _updateConfig.MaximumConcurrency, _updateConfig.RetryCount));
            ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            // 先报 0%：让 UI 从「检查完成」立刻切到「下载中」。
            progress?.Report(new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 0f, manifest.Clone(),
                totalBytes: downloader.TotalDownloadBytes, totalFiles: downloader.TotalDownloadCount));
            // 没有缺失文件（例如只更新了清单）：直接标记准备完成，不需要走下载器。
            if (downloader.TotalDownloadCount == 0)
            {
                lock (_cleanupGate)
                    _preparedManifest = manifest;
                progress?.Report(new ResourceUpdateProgress(ResourceUpdatePhase.Download, 1f, manifest.Clone()));
                return;
            }

            // 启动下载。下载器内部按配置的并发数与重试次数工作。
            downloader.StartDownload();
            // 把下载器包装成任务并登记，关停时会等它结束（否则包销毁时下载仍在写沙盒）。
            var downloadTask = ToTask(downloader);
            TrackOperation(downloadTask);
            try
            {
                // 轮询推进：需要每帧读取进度并校验累计字节数，下载器本身不提供可 await 的进度回调。
                while (!downloader.IsDone)
                {
                    // 每帧检查取消：大版本下载可能持续数分钟。
                    cancellationToken.ThrowIfCancellationRequested();
                    // 中途校验：防止清单声明的总量被突破（或下载器统计异常导致无限增长）。
                    ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
                    progress?.Report(new ResourceUpdateProgress(
                        ResourceUpdatePhase.Download,
                        downloader.Progress,
                        manifest.Clone(),
                        downloader.CurrentDownloadBytes,
                        downloader.TotalDownloadBytes,
                        downloader.CurrentDownloadCount,
                        downloader.TotalDownloadCount));
                    // Task.Yield 回到主线程下一帧，保证进度回调在 Unity 主线程执行。
                    await Task.Yield();
                }
                // 结束后校验最终状态；再校验一次大小，兜住最后一帧的统计跳变。
                EnsureSucceeded(downloader, $"download YooAsset content '{manifest.NativeVersion}'");
                ValidateDownloaderLimits(downloader.TotalDownloadBytes, downloader.CurrentDownloadBytes, manifest);
            }
            catch
            {
                // 取消/失败：先请求下载器停止，再等它真正停下。
                try
                {
                    // 必须等下载器结束：它仍在写沙盒文件，此时抛异常让上层继续执行会与写入竞争。
                    downloader.CancelDownload();
                }
                finally
                {
                    // 等下载任务收敛（吞掉其异常，主因是上面的取消/失败）。
                    await downloadTask;
                }
                throw;
            }
            // 全部成功后才记为「已准备」，避免半下载的版本被激活。
            lock (_cleanupGate)
                _preparedManifest = manifest;
            progress?.Report(new ResourceUpdateProgress(
                ResourceUpdatePhase.Download, 1f, manifest.Clone(),
                downloader.TotalDownloadBytes, downloader.TotalDownloadBytes,
                downloader.TotalDownloadCount, downloader.TotalDownloadCount));
        }
#endif

        /// <summary>
        /// 激活的核心实现：确认已准备，然后切换包使用的清单版本。
        /// </summary>
        /// <param name="manifest">目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidOperationException">目标版本未准备时抛出。</exception>
        private async Task ActivateCoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken)
        {
            var package = GetInitializedPackage();
            // 校验「准备好的确实是这一份」：用内容比较而不是身份，防止同身份被重新构建过。
            lock (_cleanupGate)
            {
                if (_preparedManifest == null || !_preparedManifest.SameContent(manifest))
                    throw new InvalidOperationException("The requested YooAsset manifest has not been prepared.");
            }
            // 真正的切换：内部会先卸载全部资源，再加载新清单。
            await ActivateManifestAsync(package, manifest.NativeVersion, cancellationToken);
            lock (_cleanupGate)
            {
                _activeManifest = manifest;
            }
        }

        /// <summary>
        /// 回滚的核心实现：传 null 回到随包版本，否则重新走恢复流程。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示随包资源。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidOperationException">随包版本号缺失，或目标内容不完整时抛出。</exception>
        /// <remarks>
        /// 回到随包版本比回到旧热更版本更复杂：必须先把内置的清单文件重新种回沙盒，
        /// 因为包的清单始终从沙盒读取，而热更过程可能已经用同名文件覆盖过它。
        /// </remarks>
        private async Task RollbackCoreAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 尽早响应取消：还没改动任何状态。
            var package = GetInitializedPackage();
            if (manifest == null)
            {
                // 取随包版本号。它在初始化时记录，是回到内置资源的唯一依据。
                string? version;
                lock (_cleanupGate)
                    version = _initialVersion;
                // 没有记录说明从未成功初始化，无法回滚。
                if (string.IsNullOrEmpty(version))
                    throw new InvalidOperationException("The bundled YooAsset package version is unavailable for rollback.");
                // 把内置清单文件还原到沙盒，保证包能读到随包版本的清单。
                await RestoreBundledVersionFilesAsync(version);
                // 切回随包版本。这里用 None：回滚是安全收尾，不能因外层取消而半途停下。
                await ActivateManifestAsync(package, version, CancellationToken.None);
                lock (_cleanupGate)
                {
                    // 状态清零：当前既没有生效的热更版本，也没有待激活的版本。
                    _activeManifest = null;
                    _preparedManifest = null;
                }
                return;
            }

            lock (_cleanupGate)
            {
                // 已经在目标版本上：空操作，保证回滚幂等。
                if (_activeManifest != null && _activeManifest.SameContent(manifest) &&
                    package.GetPackageVersion() == manifest.NativeVersion)
                    return;
            }
            // 用恢复流程回到旧热更版本：它会校验内容完整性，缺文件就报错而不是重新下载。
            await RestoreCoreAsync(manifest, CancellationToken.None);
        }

        /// <summary>
        /// 把包切换到指定清单版本。
        /// </summary>
        /// <param name="package">目标包。</param>
        /// <param name="version">清单版本号。</param>
        /// <param name="cancellationToken">取消令牌（当前未使用，切换过程不可中断）。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 必须两步走：先 <c>UnloadAllAssetsAsync</c> 再 <c>LoadPackageManifestAsync</c>。
        /// 少了卸载这一步，旧版本已加载的 bundle 会与新版本共存，资源引用计数无法收敛，
        /// 表现为「切版本后内存持续上涨」。
        /// shouldLockLoading: true 会在卸载期间锁住加载，避免有请求在卸载中途插入。
        /// </remarks>
        private async Task ActivateManifestAsync(ResourcePackage package, string version, CancellationToken cancellationToken)
        {
            // 已经是目标版本：无需卸载，直接返回（重复激活是安全的）。
            if (package.GetPackageVersion() == version)
                return;
            // 卸载全部资源并释放句柄。这一步会让外部持有的句柄失效，
            // 因此上层必须先确保没有活跃句柄（由 ResourceService 的激活闸门保证）。
            var unload = package.UnloadAllAssetsAsync(new UnloadAllAssetsOptions(
                shouldReleaseHandles: true,
                shouldLockLoading: true,
                shouldWaitUnloadUnused: true));
            // 卸载不可取消：中断卸载会留下半卸载状态，比多等一会儿危险得多。
            await AwaitOperationAsync(ToTask(unload), CancellationToken.None);
            EnsureSucceeded(unload, "unload YooAsset assets before activation");
            // 加载新版本清单：这是包切换版本的唯一方式。
            var load = package.LoadPackageManifestAsync(new LoadPackageManifestOptions(version, _updateConfig.RequestTimeoutSeconds));
            await AwaitOperationAsync(ToTask(load), CancellationToken.None);
            EnsureSucceeded(load, $"activate YooAsset manifest '{version}'");
        }

        /// <summary>
/// 缓存清理的编辑器版本：直接拒绝。
        /// </summary>
/// <param name="knownManifests">已知版本。</param>
/// <param name="protectedManifests">受保护版本。</param>
/// <param name="cancellationToken">取消令牌。</param>
/// <exception cref="NotSupportedException">恒抛出。</exception>
/// <remarks>编辑器模拟模式没有沙盒，也就没有可清理的缓存。</remarks>
#if UNITY_EDITOR
        private Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
            => throw new NotSupportedException("Managed YooAsset cache cleanup requires a player build.");
#else
        private async Task ClearCacheCoreAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken)
        {
            // 保留包版本文件：它是包启动时定位清单的入口，删掉会导致下次启动找不到版本。
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                YooAssetConfiguration.GetPackageVersionFileName(_packageName)
            };
            // 随包版本的清单必须始终保留：回滚到内置资源依赖它们。
            string? initialVersion;
            lock (_cleanupGate)
                initialVersion = _initialVersion;
            if (!string.IsNullOrEmpty(initialVersion))
            {
                keep.Add(YooAssetConfiguration.GetManifestBinaryFileName(_packageName, initialVersion));
                keep.Add(YooAssetConfiguration.GetPackageHashFileName(_packageName, initialVersion));
            }
            // 受保护版本的清单与哈希同样保留。
            foreach (var manifest in protectedManifests)
            {
                keep.Add(GetExpectedManifestFileName(manifest));
                keep.Add(GetExpectedHashFileName(manifest));
            }

            // 候选删除集合 = 所有已知版本的清单文件。
            var delete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var manifest in knownManifests)
            {
                delete.Add(GetExpectedManifestFileName(manifest));
                delete.Add(GetExpectedHashFileName(manifest));
            }
            // 减去受保护集合，剩下的才是可删的。
            delete.ExceptWith(keep);
            // YooAsset 的清单统一放在沙盒下的 ManifestFiles 目录。
            var manifestDirectory = Path.Combine(_sandboxRoot, "ManifestFiles");
            // 没有可删文件或目录不存在：无事可做。
            if (delete.Count == 0 || !Directory.Exists(manifestDirectory))
                return;
            foreach (var fileName in delete)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 只删文件不删目录：目录可能仍被其他版本使用。
                var path = Path.Combine(manifestDirectory, fileName);
                if (File.Exists(path))
                    File.Delete(path);
                // 每删一个文件让出一帧：避免大量小文件删除造成主线程卡顿尖刺。
                await Task.Yield();
            }
        }
#endif

        /// <summary>
        /// 等待预取清单完成，支持取消。
        /// </summary>
        /// <param name="operation">预取操作。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 取消后必须等操作自然结束再抛：预取会写沙盒文件，若提前返回，上层可能立刻开始另一个操作，
        /// 与仍在写入的预取产生文件竞争。
        /// </remarks>
        private static async Task AwaitPrefetchAsync(
            AsyncOperationBase operation,
            CancellationToken cancellationToken)
        {
            var task = ToTask(operation);
            try
            {
                await AsyncUtility.WithCancellation(task, cancellationToken);
            }
            // 取消：等操作真正停下再向上抛。
            catch (OperationCanceledException)
            {
                // 吞掉迟到异常，主因是取消。
                try
                {
                    await task;
                }
                catch
                {
                }
                throw;
            }
        }

        /// <summary>
        /// 所有热更入口的统一包装：检查释放 → 登记操作 → 取信号量 → 执行 → 释放。
        /// </summary>
        /// <param name="operation">业务逻辑，接收串联后的取消令牌。</param>
        /// <param name="cancellationToken">调用方令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        /// <remarks>
        /// 令牌串联让「用户取消」与「Provider 释放」都能立刻打断等待，
        /// 而执行体内部传给官方操作的令牌同理只用于等待，不影响官方流程。
        /// </remarks>
        private async Task RunUpdateOperationAsync(
            Func<CancellationToken, Task> operation,
            CancellationToken cancellationToken)
        {
            // 尽早失败，避免已释放后还去登记操作。
            ThrowIfDisposed();
            var completion = BeginOperation();
            // 串联令牌：释放 Provider 时能让等待中的热更立刻退出。
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            try
            {
                // 排队等待。取消发生在这里是合理的：还没开始任何实际操作。
                await _updateOperationGate.WaitAsync(lifetime.Token);
                try
                {
                    // 执行中如果 Provider 被释放，令牌会取消，操作应尽快退出。
                    await operation(lifetime.Token);
                    // 操作成功后再次确认未被释放：并发 Dispose 可能刚好完成，此时不应对外宣称成功。
                    ThrowIfDisposed();
                }
                finally
                {
                    _updateOperationGate.Release();
                }
            }
            finally
            {
                // 无论成败都结束登记，否则关停会一直等待。
                completion.TrySetResult(true);
            }
        }

        /// <summary>
        /// 根据配置计算内置与沙盒根目录，并校验平台支持。
        /// </summary>
        /// <returns>无返回值。</returns>
        /// <exception cref="InvalidOperationException">WebGL 上启用受管热更时抛出。</exception>
        /// <remarks>
        /// WebGL 不支持可写的沙盒文件系统与多线程下载，因此直接拒绝，
        /// 而不是等到运行期在下载阶段以更难懂的错误失败。
        /// </remarks>
        private void ConfigureUpdateFileSystems()
        {
            // 先校验配置：URL 缺失等问题应在这里暴露，而不是等到构建文件系统时。
            _updateConfig.Validate();
#if UNITY_WEBGL
            throw new InvalidOperationException("Managed YooAsset content updates are not supported on WebGL.");
#else
            var folder = YooAssetConfiguration.GetYooFolderName();
            // 目录名可配置（YooAsset 的 YooFolderName），为空时直接用 StreamingAssets 根。
            var builtinFolder = string.IsNullOrWhiteSpace(folder)
                ? Application.streamingAssetsPath
                : ResourceUpdateHttp.AppendPath(Application.streamingAssetsPath, folder);
            // 沙盒目录名与内置目录保持一致，便于运维对照排查。
            var cacheFolder = string.IsNullOrWhiteSpace(folder) ? "yoo" : folder;
            _builtinRoot = ResourceUpdateHttp.AppendPath(builtinFolder, _packageName);
            _sandboxRoot = Path.Combine(Application.persistentDataPath, cacheFolder, _packageName);
#endif
        }

        /// <summary>
        /// 读取随包版本号，并把随包的清单与哈希文件种到沙盒。
        /// </summary>
        /// <returns>随包版本号。</returns>
        /// <remarks>
        /// 为什么需要「种文件」：YooAsset 初始化时只从沙盒读清单，
        /// 而首次启动时沙盒是空的。把内置清单复制过去，包才能正常初始化；
        /// 之后的每次启动也依赖这些文件存在（回滚时会再次还原）。
        /// 返回的版本号同时被记录为 <see cref="_initialVersion"/>，作为回滚到内置资源的依据。
        /// </remarks>
        private async Task<string> LoadBundledVersionAsync()
        {
            // 版本号文件是包的入口：先读它才知道该加载哪份清单。
            var fileName = YooAssetConfiguration.GetPackageVersionFileName(_packageName);
            var versionBytes = await ReadBuiltinFileAsync(fileName);
            var version = DecodeBundledVersion(versionBytes);

            // 清单与哈希都需要沙盒副本，且必须在加载清单之前就位。
            var manifestName = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, version);
            var hashName = YooAssetConfiguration.GetPackageHashFileName(_packageName, version);
            // 顺序：哈希 → 清单 → 版本号。先写版本号会让包在清单缺失时误以为可用。
            await SeedSandboxFileAsync(hashName);
            await SeedSandboxFileAsync(manifestName);
            await SeedSandboxFileAsync(fileName);
            return version;
        }

        /// <summary>
        /// 解析并校验随包版本号。
        /// </summary>
        /// <param name="versionBytes">版本号文件的原始字节。</param>
        /// <returns>版本号字符串。</returns>
        /// <exception cref="InvalidDataException">内容非法时抛出。</exception>
        /// <remarks>
        /// 版本号会被拼进文件名，因此必须做完整的字符校验，防止安装包被篡改后造成路径穿越。
        /// 用严格 UTF-8 解码：非法字节立刻失败，而不是得到一串乱码版本号。
        /// </remarks>
        private static string DecodeBundledVersion(byte[] versionBytes)
        {
            var version = new UTF8Encoding(false, true).GetString(versionBytes).Trim();
            if (string.IsNullOrWhiteSpace(version) || version.Length > 240 ||
                version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                version.Contains('/') || version.Contains('\\') || version.Contains("..", StringComparison.Ordinal))
                throw new InvalidDataException("The bundled YooAsset package version is invalid.");
            return version;
        }

        /// <summary>
        /// 把随包的版本清单文件还原到沙盒，用于回滚到内置资源。
        /// </summary>
        /// <param name="version">随包版本号。</param>
        /// <returns>完成的任务。</returns>
        /// <exception cref="InvalidDataException">版本号在初始化后发生变化时抛出。</exception>
        /// <remarks>
        /// 先校验「当前安装包里的版本号仍是初始化时记录的那一个」：
        /// 若安装包被更新，内置清单已变，此时还原会得到与状态文件不匹配的组合。
        /// </remarks>
        private async Task RestoreBundledVersionFilesAsync(string version)
        {
            // 重新读取内置版本号，与记录值比对，防止安装包在运行期间被替换（编辑器下可能发生）。
            var versionFileName = YooAssetConfiguration.GetPackageVersionFileName(_packageName);
            var versionBytes = await ReadBuiltinFileAsync(versionFileName);
            if (!string.Equals(DecodeBundledVersion(versionBytes), version, StringComparison.Ordinal))
                throw new InvalidDataException("The bundled YooAsset package version changed after initialization.");

            // 依次还原版本号、清单与哈希三个文件。
            RestoreSandboxFile(versionFileName, versionBytes);
            var manifestName = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, version);
            var hashName = YooAssetConfiguration.GetPackageHashFileName(_packageName, version);
            RestoreSandboxFile(manifestName, await ReadBuiltinFileAsync(manifestName));
            RestoreSandboxFile(hashName, await ReadBuiltinFileAsync(hashName));
        }

        /// <summary>
        /// 把指定内容写入沙盒文件（原子替换），内容一致则跳过。
        /// </summary>
        /// <param name="fileName">文件名。</param>
        /// <param name="expectedBytes">期望内容。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 先比对长度与哈希再写：多数情况下内容已一致，跳过写入能省掉无谓的磁盘 IO 与磨损。
        /// 写入用临时文件 + 原子替换，避免掉电留下半个清单文件（半个清单会导致包启动失败）。
        /// </remarks>
        private void RestoreSandboxFile(string fileName, byte[] expectedBytes)
        {
            // 目标路径固定：沙盒下的 ManifestFiles 目录。
            var destination = Path.Combine(_sandboxRoot, "ManifestFiles", fileName);
            if (File.Exists(destination))
            {
                // 流式读取并计算哈希，避免把可能较大的清单整个读进内存。
                using var stream = File.OpenRead(destination);
                if (stream.Length == expectedBytes.LongLength &&
                    string.Equals(
                        ResourceVersionManifest.ComputeSha256(stream),
                        ResourceVersionManifest.ComputeSha256(expectedBytes),
                        StringComparison.OrdinalIgnoreCase))
                    return;
            }

            // 目录可能不存在（首次启动）。
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                // 先写临时文件，再原子替换。
                File.WriteAllBytes(temporaryPath, expectedBytes);
                if (File.Exists(destination))
                    File.Replace(temporaryPath, destination, null);
                else
                    File.Move(temporaryPath, destination);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        /// <summary>
        /// 把内置文件种到沙盒（仅当沙盒中不存在时）。
        /// </summary>
        /// <param name="fileName">文件名。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 只写不存在的情况：已存在说明沙盒里有更新（或至少同样有效）的版本，
        /// 覆盖会把热更后的状态退回去。
        /// </remarks>
        private async Task SeedSandboxFileAsync(string fileName)
        {
            var destination = Path.Combine(_sandboxRoot, "ManifestFiles", fileName);
            if (File.Exists(destination))
                return;
            var bytes = await ReadBuiltinFileAsync(fileName);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // 用固定后缀的临时文件（不需要随机名）：这里没有并发写入的路径。
            var temporary = destination + ".tmp";
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, destination);
        }

        /// <summary>
        /// 以 <c>UnityWebRequest</c> 读取 StreamingAssets 中的文件。
        /// </summary>
        /// <param name="fileName">文件名。</param>
        /// <returns>文件内容。</returns>
        /// <exception cref="InvalidDataException">读取失败时抛出。</exception>
        /// <remarks>
        /// 必须用 <c>UnityWebRequest</c> 而不是 <see cref="System.IO.File"/>：
        /// Android 的 StreamingAssets 在 apk/jar 里，普通文件 API 读不到。
        /// </remarks>
        private async Task<byte[]> ReadBuiltinFileAsync(string fileName)
        {
            var path = ResourceUpdateHttp.AppendPath(_builtinRoot, fileName);
            // FileUrl 会处理 jar:file: 前缀，Android 上能直接读到包内文件。
            using var request = UnityWebRequest.Get(ResourceUpdateHttp.FileUrl(path));
            // 本地读取也应设超时，防止某些平台上无限挂起。
            request.timeout = 60;
            var operation = request.SendWebRequest();
            while (!operation.isDone)
                await Task.Yield();
            if (request.result != UnityWebRequest.Result.Success)
                throw new InvalidDataException($"Failed to read bundled YooAsset file '{path}': {request.error}");
            return request.downloadHandler.data;
        }

        /// <summary>
        /// 校验沙盒中清单文件的长度与哈希。
        /// </summary>
        /// <param name="manifest">期望的清单。</param>
        /// <returns>无返回值。</returns>
        /// <exception cref="FileNotFoundException">沙盒中缺少清单文件时抛出。</exception>
        /// <exception cref="InvalidDataException">长度或哈希不匹配时抛出。</exception>
        /// <remarks>
        /// 只校验元数据（清单）文件，不逐个校验 bundle：bundle 由 YooAsset 自己的清单与缓存校验负责。
        /// </remarks>
        private void VerifyManifestHash(ResourceVersionManifest manifest)
        {
            var path = Path.Combine(_sandboxRoot, "ManifestFiles", GetExpectedManifestFileName(manifest));
            if (!File.Exists(path))
                throw new FileNotFoundException("YooAsset manifest cache is missing.", path);
            // 元数据条目一定存在（清单校验已保证），用 First 直接取并在缺失时快速失败。
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            // 先比长度再算哈希：长度不符时无需做一次昂贵的哈希计算。
            if (new FileInfo(path).Length != metadata.SizeBytes)
                throw new InvalidDataException("YooAsset manifest size does not match the resource version manifest.");
            // 流式计算，避免大文件一次性读入内存。
            using var stream = File.OpenRead(path);
            var hash = ResourceVersionManifest.ComputeSha256(stream);
            if (!string.Equals(hash, manifest.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("YooAsset manifest hash does not match the resource version manifest.");
        }

        /// <summary>
        /// 校验清单声明的下载总量与元数据大小是否在配置上限内。
        /// </summary>
        /// <param name="manifest">待校验清单。</param>
        /// <exception cref="InvalidDataException">超出上限时抛出。</exception>
        private void ValidateDownloadLimits(ResourceVersionManifest manifest)
        {
            if (manifest.DownloadSizeBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("YooAsset release exceeds the configured download size limit.");
            var metadata = manifest.Files.First(file =>
                string.Equals(file.FileName, manifest.MetadataFileName, StringComparison.OrdinalIgnoreCase));
            // 元数据大小同时要求非 0：0 字节的清单无法被 YooAsset 解析，属于清单错误。
            if (metadata.SizeBytes <= 0 || metadata.SizeBytes > _updateConfig.MaximumMetadataBytes)
                throw new InvalidDataException("YooAsset manifest exceeds the configured metadata size limit.");
        }

        /// <summary>
        /// 校验下载器的实时统计是否越界。
        /// </summary>
        /// <param name="totalBytes">总字节数。</param>
        /// <param name="currentBytes">已下载字节数。</param>
        /// <param name="manifest">清单，提供基准上限。</param>
        /// <exception cref="InvalidDataException">任一数值为负或超出上限时抛出。</exception>
        /// <remarks>
        /// 判断条件全部列出来而不是用 <c>Math.Max</c> 之类简化：
        /// 任何一个条件被违反都说明数据不可信，越早中断越能避免把磁盘写满。
        /// </remarks>
        private void ValidateDownloaderLimits(long totalBytes, long currentBytes, ResourceVersionManifest manifest)
        {
            if (totalBytes < 0 || totalBytes > manifest.DownloadSizeBytes ||
                totalBytes > _updateConfig.MaximumDownloadBytes ||
                currentBytes < 0 || currentBytes > totalBytes ||
                currentBytes > manifest.DownloadSizeBytes ||
                currentBytes > _updateConfig.MaximumDownloadBytes)
                throw new InvalidDataException("YooAsset download exceeded the resource release size limit.");
        }

        /// <summary>
        /// 计算并校验某版本清单在沙盒中的文件名。
        /// </summary>
        /// <param name="manifest">版本清单。</param>
        /// <returns>清单文件名。</returns>
        /// <exception cref="InvalidDataException">清单声明的元数据文件名与版本不匹配时抛出。</exception>
        /// <remarks>
        /// YooAsset 的清单文件名由包名 + 版本号推导。若清单里写的名字与推导结果不同，
        /// 说明清单被篡改或版本号不一致，此时按清单名字去读会读到一个不存在的文件。
        /// </remarks>
        private string GetExpectedManifestFileName(ResourceVersionManifest manifest)
        {
            var expected = YooAssetConfiguration.GetManifestBinaryFileName(_packageName, manifest.NativeVersion);
            // 强校验：文件名必须与版本推导结果一致，否则热更会把包指向错误版本的清单。
            if (manifest.MetadataFileName != expected)
                throw new InvalidDataException("YooAsset metadata does not match the requested package version.");
            return expected;
        }

        /// <summary>计算某版本在沙盒中的哈希文件名。</summary>
        /// <param name="manifest">版本清单。</param>
        /// <returns>哈希文件名。</returns>
        private string GetExpectedHashFileName(ResourceVersionManifest manifest)
            => YooAssetConfiguration.GetPackageHashFileName(_packageName, manifest.NativeVersion);

        /// <summary>
        /// 登记某个版本声明的远端文件，建立「文件名 → 内容目录」与「文件名 → 哈希」的映射。
        /// </summary>
        /// <param name="manifest">版本清单。</param>
        /// <returns>无返回值。</returns>
        /// <exception cref="InvalidDataException">同一文件名被登记为不同内容时抛出。</exception>
        /// <remarks>
        /// YooAsset 的远端服务接口只拿得到一个文件名（它会去掉目录），
        /// 所以必须由我们在下载前先登记每个文件属于哪个内容目录，否则拼不出 URL。
        /// 内容相同的文件（不同版本共用的 bundle）保留首次登记的路由：
        /// 这样即使新版本准备失败，也不会把正在生效的版本指向一个不完整的目录。
        /// </remarks>
        private void RegisterRemoteFiles(ResourceVersionManifest manifest)
        {
            GetExpectedManifestFileName(manifest);
            lock (_cleanupGate)
            {
                var paths = new Dictionary<string, string>(_remoteFilePaths, StringComparer.OrdinalIgnoreCase);
                var hashes = new Dictionary<string, string>(_remoteFileHashes, StringComparer.OrdinalIgnoreCase);
                foreach (var file in manifest.Files)
                {
                    // 同名不同哈希：说明两个版本用同一个文件名放了不同内容，YooAsset 的缓存会互相覆盖。
                    if (hashes.TryGetValue(file.FileName, out var knownHash) &&
                        !string.Equals(knownHash, file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"YooAsset remote file name '{file.FileName}' is reused with different content.");
                    // Shared immutable files keep their first route so a failed preparation cannot redirect the active release.
                    // 首次登记才写路由，后续同内容版本不覆盖，保证生效版本的路由稳定。
                    if (!paths.ContainsKey(file.FileName))
                        paths[file.FileName] = manifest.ContentPath;
                    hashes[file.FileName] = file.Sha256;
                }
                // 用新字典整体替换而不是就地修改：读取方（GetRemoteUrl）可能正在别的线程查表。
                _remoteFilePaths = paths;
                _remoteFileHashes = hashes;
            }
        }

        /// <summary>
        /// 由文件名查远端 URL。
        /// </summary>
        /// <param name="fileName">文件名。</param>
        /// <returns>完整远端地址。</returns>
        /// <exception cref="InvalidOperationException">没有版本登记过该文件时抛出。</exception>
        /// <remarks>
        /// 被 YooAsset 的远端服务在下载时同步调用，因此这里持锁只做一次字典查询，不做 IO。
        /// </remarks>
        private string GetRemoteUrl(string fileName)
        {
            lock (_cleanupGate)
            {
                // 未登记说明清单与 YooAsset 请求的文件不一致，属于状态错误。
                if (!_remoteFilePaths.TryGetValue(fileName, out var contentPath))
                    throw new InvalidOperationException($"No managed resource release provides remote file '{fileName}'.");
                return ResourceUpdateHttp.Combine(_updateConfig.RemoteContentBaseUrl, contentPath, fileName);
            }
        }

        /// <summary>
        /// 供 YooAsset 使用的远端服务实现。把「按文件名取 URL」的请求转给 Provider。
        /// </summary>
        /// <remarks>
        /// YooAsset 通过这个接口决定每个文件从哪下载；用它而不是直接配一个基础 URL，
        /// 是因为文件分散在按版本划分的多级目录里，必须按文件逐个解析。
        /// </remarks>
        private sealed class ResourceUpdateRemoteService : IRemoteService
        {
            /// <summary>所属 Provider，用于查询路由。</summary>
            private readonly YooAssetResourceProvider _owner;

            /// <summary>构造远端服务。</summary>
            /// <param name="owner">所属 Provider。</param>
            public ResourceUpdateRemoteService(YooAssetResourceProvider owner) => _owner = owner;

            /// <summary>返回该文件的下载地址列表。YooAsset 会依次尝试（这里只有一个）。</summary>
            /// <param name="fileName">文件名。</param>
            /// <returns>单元素地址列表。</returns>
            public IReadOnlyList<string> GetRemoteUrls(string fileName)
                => new[] { _owner.GetRemoteUrl(fileName) };
        }
    }
}
