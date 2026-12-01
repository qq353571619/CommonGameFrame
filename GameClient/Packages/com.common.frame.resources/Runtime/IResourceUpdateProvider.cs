#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Resources
{
    /// <summary>
    /// 资源热更的后端抽象：只描述「如何把一份版本清单落成可用的本地资源」，不关心下载、校验与状态机。
    /// 这些编排职责属于 <see cref="ResourceUpdateService"/>。
    /// </summary>
    /// <remarks>
    /// 生命周期约定：<see cref="RestoreAsync"/> 在初始化阶段把已有磁盘状态恢复成后端可用的形态；
    /// <see cref="PrepareAsync"/> 只负责把文件准备好、不改变「当前生效版本」；
    /// 只有 <see cref="ActivateAsync"/> 成功之后，新版本才算真正上线。
    /// 这个顺序是为了保证任何一步失败都不会让玩家失去可用的旧资源。
    /// 实现方必须是幂等的：同一步骤被重复调用（例如启动重试）不能破坏已有状态。
    /// </remarks>
    public interface IResourceUpdateProvider
    {
        /// <summary>后端管理的包名。与 <see cref="ResourceProviderConfig.PackageName"/> 保持一致。</summary>
        string PackageName { get; }
        /// <summary>注入热更配置。必须在其它方法之前调用，通常由注册表在创建 Provider 时完成。</summary>
        /// <param name="config">配置副本，实现方可以持有但不应修改共享实例。</param>
        void Configure(ResourceUpdateConfig config);
        /// <summary>恢复上次运行遗留的本地状态，使后端能直接使用已下载的资源。</summary>
        /// <param name="manifest">当前被认为生效的清单。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>恢复完成的任务。</returns>
        Task RestoreAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken);
        /// <summary>
        /// 为指定清单准备本地文件（下载缺失资源、构建依赖描述等），但<b>不切换</b>当前生效版本。
        /// </summary>
        /// <param name="manifest">目标版本的清单。</param>
        /// <param name="progress">进度回调，可为 null；实现方需保证回调在主线程触发。</param>
        /// <param name="cancellationToken">取消令牌。取消后已下载的文件应保留以便续传。</param>
        /// <returns>准备完成的任务。</returns>
        Task PrepareAsync(
            ResourceVersionManifest manifest,
            IProgress<ResourceUpdateProgress>? progress,
            CancellationToken cancellationToken);
        /// <summary>把已准备完成的清单切换为生效版本。此调用成功后新版本即可被加载。</summary>
        /// <param name="manifest">目标版本清单。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>激活完成的任务。</returns>
        Task ActivateAsync(ResourceVersionManifest manifest, CancellationToken cancellationToken);
        /// <summary>
        /// 回滚到指定版本。传 null 表示回退到「无内置清单」的初始状态。
        /// </summary>
        /// <param name="manifest">要回滚到的清单；null 表示清空后端状态。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>回滚完成的任务。</returns>
        Task RollbackAsync(ResourceVersionManifest? manifest, CancellationToken cancellationToken);
        /// <summary>
        /// 清理磁盘上不再需要的资源，保留 <paramref name="protectedManifests"/> 中列出的版本。
        /// </summary>
        /// <param name="knownManifests">当前所知的全部清单，用于判断哪些文件归属于哪个版本。</param>
        /// <param name="protectedManifests">必须保留的清单，通常是当前生效版本与回滚目标版本。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>清理完成的任务。</returns>
        Task ClearCacheAsync(
            IReadOnlyList<ResourceVersionManifest> knownManifests,
            IReadOnlyList<ResourceVersionManifest> protectedManifests,
            CancellationToken cancellationToken);
    }
}
