#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Resources
{
    /// <summary>
    /// 热更流程的阶段。UI 通常直接用它来决定文案与进度条形态，因此该枚举的取值语义必须稳定。
    /// </summary>
    public enum ResourceUpdatePhase
    {
        /// <summary>空闲：没有进行中的流程，也没有失败残留。</summary>
        Idle,
        /// <summary>检查：拉取远端清单并与本地版本比较。</summary>
        Check,
        /// <summary>下载：按清单补齐缺失文件。此阶段耗时最长，进度条主要服务于它。</summary>
        Download,
        /// <summary>激活：把已下载的内容切换为生效版本。一旦成功，旧版本就只剩回滚价值。</summary>
        Activate,
        /// <summary>清理：删除不再被任何已知版本引用的旧文件。</summary>
        Cleanup,
        /// <summary>完成：本次流程成功结束。资源可用，但不代表已经是最新版本（可能选择了跳过）。</summary>
        Complete,
        /// <summary>失败：流程中止。<see cref="ResourceUpdateSnapshot.Error"/> 里带有具体原因。</summary>
        Failed
    }

    /// <summary>
    /// 热更错误码。业务层据此决定是「提示重试」「强制退出」还是「忽略继续」。
    /// </summary>
    /// <remarks>
    /// 刻意区分 <see cref="Failed"/> 这类粗粒度状态：同样是失败，
    /// 网络问题可以重试，而版本不兼容只能引导玩家去商店更新客户端，UI 分支完全不同。
    /// </remarks>
    public enum ResourceUpdateErrorCode
    {
        /// <summary>无错误。</summary>
        None,
        /// <summary>热更被配置关闭。属于正常状态，不应弹错误提示。</summary>
        Disabled,
        /// <summary>配置非法（缺 URL、数值越界等）。属于部署错误，应尽早暴露。</summary>
        ConfigurationInvalid,
        /// <summary>当前后端不支持热更（例如只实现了加载接口的 Provider）。</summary>
        UnsupportedBackend,
        /// <summary>远端清单格式错误、哈希不符或字段缺失。</summary>
        InvalidManifest,
        /// <summary>清单要求的应用版本高于当前客户端，必须走商店强更。</summary>
        IncompatibleVersion,
        /// <summary>网络层失败：超时、DNS、非 2xx 响应等。</summary>
        Network,
        /// <summary>文件下载失败：长度或哈希与清单不符。</summary>
        Download,
        /// <summary>仍有资源句柄在使用，激活被拒绝。避免在玩家正看着某个资源时把它换掉。</summary>
        ActiveResources,
        /// <summary>激活阶段失败。此时本地状态应保持指向旧版本。</summary>
        Activation,
        /// <summary>缓存清理失败。不影响当前版本可用性，只需记录。</summary>
        CacheCleanup,
        /// <summary>没有可回滚的目标版本。</summary>
        RollbackUnavailable,
        /// <summary>状态文件读写失败。文件系统异常或权限问题。</summary>
        StatePersistence,
        /// <summary>服务已释放，不再接受请求。</summary>
        Disposed
    }

    /// <summary>
    /// 一次进度快照。不可变值类型，可以安全地在任意线程捕获后再切回主线程使用。
    /// </summary>
    /// <remarks>
    /// 构造函数里对数值做了钳制，保证 UI 拿到的进度永远落在合法区间：
    /// 进度条组件对 NaN 与越界值往往没有防御，曲线救国的钳制比让 UI 各自处理更划算。
    /// </remarks>
    public readonly struct ResourceUpdateProgress
    {
        /// <summary>默认值：空闲、0 进度、无清单。用作事件订阅前的占位值。</summary>
        public static ResourceUpdateProgress Default => new(ResourceUpdatePhase.Idle, 0f, null);

        /// <summary>构造进度快照。</summary>
        /// <param name="phase">当前阶段。</param>
        /// <param name="progress">0~1 的整体进度，越界会被钳制，NaN 会被当成 0。</param>
        /// <param name="manifest">相关版本清单，可为 null。</param>
        /// <param name="downloadedBytes">已下载字节数，负数会被钳制为 0。</param>
        /// <param name="totalBytes">总字节数，负数会被钳制为 0。</param>
        /// <param name="completedFiles">已完成文件数。</param>
        /// <param name="totalFiles">总文件数。</param>
        public ResourceUpdateProgress(
            ResourceUpdatePhase phase,
            float progress,
            ResourceVersionManifest? manifest,
            long downloadedBytes = 0,
            long totalBytes = 0,
            int completedFiles = 0,
            int totalFiles = 0)
        {
            Phase = phase;
            Progress = float.IsNaN(progress) ? 0f : Math.Clamp(progress, 0f, 1f);
            Manifest = manifest;
            DownloadedBytes = Math.Max(0, downloadedBytes);
            TotalBytes = Math.Max(0, totalBytes);
            CompletedFiles = Math.Max(0, completedFiles);
            TotalFiles = Math.Max(0, totalFiles);
        }

        /// <summary>当前阶段。</summary>
        public ResourceUpdatePhase Phase { get; }
        /// <summary>整体进度，保证落在 0~1。下载阶段按字节数计算，检查阶段是离散的两档。</summary>
        public float Progress { get; }
        /// <summary>本次流程涉及的清单。检查阶段为远端候选版本，下载阶段为目标版本。</summary>
        public ResourceVersionManifest? Manifest { get; }
        /// <summary>已下载字节数。用于显示「12.3 MB / 45.6 MB」。</summary>
        public long DownloadedBytes { get; }
        /// <summary>需下载的总字节数。为 0 表示本次无需下载。</summary>
        public long TotalBytes { get; }
        /// <summary>已完成文件数。文件数量少时比字节数更直观。</summary>
        public int CompletedFiles { get; }
        /// <summary>总文件数。</summary>
        public int TotalFiles { get; }
    }

    /// <summary>检查更新的结果。即使没有更新也会带回远端清单，便于 UI 展示「已是最新版本 x.y.z」。</summary>
    public readonly struct ResourceUpdateCheckResult
    {
        /// <summary>构造结果。</summary>
        /// <param name="hasUpdate">是否存在可用的新版本。</param>
        /// <param name="manifest">远端清单，可为 null（例如请求失败后的降级路径）。</param>
        /// <param name="downloadSizeBytes">需要下载的字节数，负数会被钳制为 0。</param>
        public ResourceUpdateCheckResult(bool hasUpdate, ResourceVersionManifest? manifest, long downloadSizeBytes)
        {
            HasUpdate = hasUpdate;
            Manifest = manifest;
            DownloadSizeBytes = Math.Max(0, downloadSizeBytes);
        }

        /// <summary>是否存在比当前更新的版本。</summary>
        public bool HasUpdate { get; }
        /// <summary>远端清单。</summary>
        public ResourceVersionManifest? Manifest { get; }
        /// <summary>为达到该版本需要下载的字节数（已扣除本地已有的文件）。</summary>
        public long DownloadSizeBytes { get; }
    }

    /// <summary>
    /// 下载 / 激活 / 整体更新的结果。用两个布尔位而非单一枚举，是因为「已下载」与「已激活」是独立事实：
    /// 例如开启了「只下载不激活」的策略，或激活复用了之前下载好的内容。
    /// </summary>
    public readonly struct ResourceUpdateResult
    {
        /// <summary>构造结果。</summary>
        /// <param name="manifest">本次操作对应的清单。</param>
        /// <param name="downloaded">本次是否真正执行了下载（本地已完整时为 false）。</param>
        /// <param name="activated">本次是否真正执行了激活。</param>
        public ResourceUpdateResult(ResourceVersionManifest manifest, bool downloaded, bool activated)
        {
            Manifest = manifest;
            Downloaded = downloaded;
            Activated = activated;
        }

        /// <summary>本次操作对应的清单。</summary>
        public ResourceVersionManifest Manifest { get; }
        /// <summary>是否发生了实际下载。false 表示内容在本地已齐备。</summary>
        public bool Downloaded { get; }
        /// <summary>是否发生了实际激活。false 表示版本未变化。</summary>
        public bool Activated { get; }
    }

    /// <summary>
    /// 热更服务的完整状态快照。所有属性都是一次性拷贝，读它不会与流程线程产生竞争。
    /// </summary>
    public readonly struct ResourceUpdateSnapshot
    {
        /// <summary>构造快照。</summary>
        /// <param name="phase">当前阶段。</param>
        /// <param name="active">当前生效版本。</param>
        /// <param name="available">已就绪可激活的版本。</param>
        /// <param name="previous">可回滚的上一个版本。</param>
        /// <param name="progress">最近一次进度。</param>
        /// <param name="error">最近一次错误，无错误时为 null。</param>
        public ResourceUpdateSnapshot(
            ResourceUpdatePhase phase,
            ResourceVersionManifest? active,
            ResourceVersionManifest? available,
            ResourceVersionManifest? previous,
            ResourceUpdateProgress progress,
            ResourceUpdateException? error)
        {
            Phase = phase;
            Active = active;
            Available = available;
            Previous = previous;
            Progress = progress;
            Error = error;
        }

        /// <summary>当前阶段。</summary>
        public ResourceUpdatePhase Phase { get; }
        /// <summary>当前生效版本。null 表示使用随包资源。</summary>
        public ResourceVersionManifest? Active { get; }
        /// <summary>已准备完成、等待激活的版本。非 null 时 UI 可以提示「重启后生效」。</summary>
        public ResourceVersionManifest? Available { get; }
        /// <summary>可回滚到的上一个版本。</summary>
        public ResourceVersionManifest? Previous { get; }
        /// <summary>最近一次进度。</summary>
        public ResourceUpdateProgress Progress { get; }
        /// <summary>最近一次失败的原因；成功后会被清空。</summary>
        public ResourceUpdateException? Error { get; }
        /// <summary>是否可以回滚。等价于存在 <see cref="Previous"/>。</summary>
        public bool CanRollback => Previous != null;
    }

    /// <summary>
    /// 资源热更服务：编排「检查 → 下载 → 激活 → 清理」整条链路，并对外暴露状态与进度。
    /// </summary>
    /// <remarks>
    /// 生命周期由 <see cref="ResourceModule"/> 管理，同一时刻只允许一个流程在跑（内部用信号量串行化）。
    /// 所有方法都应在主线程调用；进度回调与 <see cref="StateChanged"/> 也保证在主线程触发，
    /// 因此 UI 可以直接在回调里改控件，不需要再切线程。
    /// 重要约束：激活期间资源加载会被拒绝（抛 <see cref="ResourceUpdateInProgressException"/>），
    /// 业务层应在进入激活阶段前主动释放所有句柄，否则激活会因 <see cref="ResourceUpdateErrorCode.ActiveResources"/> 失败。
    /// </remarks>
    public interface IResourceUpdateService
    {
        /// <summary>当前状态快照。读取无副作用，可高频调用。</summary>
        ResourceUpdateSnapshot Snapshot { get; }
        /// <summary>
        /// 状态变更事件。只要阶段、进度或错误之一发生变化就会触发，调用频率可能较高，
        /// 订阅方应避免在这里做重量级操作。
        /// </summary>
        event EventHandler<ResourceUpdateSnapshot>? StateChanged;

        /// <summary>
        /// 初始化：读取本地状态、恢复生效版本、按需检查更新。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <remarks>
        /// 即使配置里关闭了热更也会正常返回：关闭是一种合法状态，不应让内核启动失败。
        /// </remarks>
        Task InitializeAsync(CancellationToken cancellationToken = default);
        /// <summary>
        /// 检查远端是否有新版本。<b>只拉清单，不下载内容。</b>
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>检查结果，含远端清单与需下载的字节数。</returns>
        /// <exception cref="ResourceUpdateException">网络或清单元数据非法时抛出。</exception>
        Task<ResourceUpdateCheckResult> CheckForUpdatesAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        /// <summary>
        /// 下载指定版本的资源文件，<b>但不激活</b>。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示使用最近一次检查得到的结果。</param>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。取消后已下载的文件会保留，下次可续传。</param>
        /// <returns>下载结果，<see cref="ResourceUpdateResult.Activated"/> 恒为 false。</returns>
        /// <exception cref="ResourceUpdateException">下载失败或文件校验不通过时抛出。</exception>
        Task<ResourceUpdateResult> DownloadAsync(
            ResourceVersionManifest? manifest = null,
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        /// <summary>
        /// 激活指定版本。成功后新版本立即生效，旧版本变为可回滚目标。
        /// </summary>
        /// <param name="manifest">目标版本；null 表示使用已下载完成的待激活版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活结果。</returns>
        /// <exception cref="ResourceUpdateException">仍有活跃句柄或后端激活失败时抛出。</exception>
        /// <remarks>
        /// 激活不涉及文件移动，只是切换后端读取的目录与状态指针，因此很快；
        /// 真正的代价在之后的「重新加载」——已加载的旧资源不会被自动替换。
        /// </remarks>
        Task<ResourceUpdateResult> ActivateAsync(
            ResourceVersionManifest? manifest = null,
            CancellationToken cancellationToken = default);
        /// <summary>
        /// 一键完成「检查 → 下载 → 激活 → 清理」。这是启动流程通常调用的入口。
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>最终结果。</returns>
        /// <exception cref="ResourceUpdateException">任一阶段失败时抛出，错误码标明失败阶段。</exception>
        Task<ResourceUpdateResult> UpdateAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        /// <summary>
        /// 回滚到上一个可用版本。
        /// </summary>
        /// <param name="progress">进度回调，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>回滚结果。</returns>
        /// <exception cref="ResourceUpdateException">没有可回滚版本（<see cref="ResourceUpdateErrorCode.RollbackUnavailable"/>）时抛出。</exception>
        /// <remarks>
        /// 回滚不删除任何文件，只切换指针，因此即时完成；如果当前版本已被清理掉，回滚会失败而不是重新下载。
        /// </remarks>
        Task<ResourceUpdateResult> RollbackAsync(
            IProgress<ResourceUpdateProgress>? progress = null,
            CancellationToken cancellationToken = default);
        /// <summary>
        /// 清理磁盘上不再被任何已知版本引用的文件，保留生效版本与回滚版本。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>清理完成的任务。</returns>
        /// <exception cref="ResourceUpdateException">清理失败时抛出，但不会影响当前版本的可用性。</exception>
        Task ClearCacheAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 热更领域的统一异常。携带 <see cref="ResourceUpdateErrorCode"/>，让上层无需解析消息文本就能分支处理。
    /// </summary>
    /// <remarks>
    /// 之所以不用 <see cref="InvalidOperationException"/> 等内置类型：内置类型无法携带错误码，
    /// 上层只能靠字符串匹配，一旦文案改了就全错。
    /// </remarks>
    public sealed class ResourceUpdateException : Exception
    {
        /// <summary>构造异常。</summary>
        /// <param name="code">错误码。</param>
        /// <param name="message">面向开发者的描述，会进日志。</param>
        /// <param name="innerException">底层异常，可为 null。</param>
        public ResourceUpdateException(ResourceUpdateErrorCode code, string message, Exception? innerException = null)
            : base(message, innerException)
        {
            ErrorCode = code;
        }

        /// <summary>错误码。供上层做分支判断。</summary>
        public ResourceUpdateErrorCode ErrorCode { get; }
    }

    /// <summary>
    /// 更新进行中拒绝加载的专用异常。单独成类型是为了让调用方能精确捕获，
    /// 而不必去比对 <see cref="InvalidOperationException"/> 的消息文本。
    /// </summary>
    /// <remarks>
    /// 继承 <see cref="InvalidOperationException"/> 而非 <see cref="Exception"/>，
    /// 是保持「在错误状态下调用」的语义一致性，也让已有的宽泛 catch 能继续捕获它。
    /// </remarks>
    public sealed class ResourceUpdateInProgressException : InvalidOperationException
    {
        /// <summary>构造异常。消息固定，因为该场景的处置方式只有「等激活完再试」一种。</summary>
        public ResourceUpdateInProgressException()
            : base("Resource content is being updated. Retry the load after activation completes.")
        {
        }
    }
}
