#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    /// <summary>
    /// 资源句柄基类型。句柄即「一次加载的所有权凭证」，Dispose 之后底层引用计数才被归还。
    /// </summary>
    /// <remarks>
    /// 句柄被设计成 <see cref="IDisposable"/> 而不是仅提供 Release 方法，是为了能用 <c>using</c> 语法，
    /// 让释放路径在异常时也能走到。重复 Dispose 必须安全（幂等），因为业务代码常在 finally 与 using 中重复释放。
    /// </remarks>
    public interface IResourceHandle : IDisposable
    {
        /// <summary>加载时使用的 key，回传给日志与诊断面板时无需业务方另行记录。</summary>
        string Key { get; }
        /// <summary>是否已释放。释放后访问 <c>Asset</c> / <c>Instance</c> 属于未定义行为。</summary>
        bool IsReleased { get; }
    }

    /// <summary>资产句柄。泛型协变（<c>out T</c>）允许把 <c>IAssetHandle&lt;Texture2D&gt;</c> 当成 <c>IAssetHandle&lt;Object&gt;</c> 使用。</summary>
    /// <typeparam name="T">资产的具体类型。</typeparam>
    /// <remarks>
    /// 协变只对只读位置成立，所以 <see cref="Asset"/> 只能是只读属性；一旦允许写入就会出现类型不安全的赋值。
    /// </remarks>
    public interface IAssetHandle<out T> : IResourceHandle where T : Object
    {
        /// <summary>资产对象。句柄释放后该引用可能已被销毁，不应缓存到句柄生命周期之外。</summary>
        T Asset { get; }
    }

    /// <summary>实例句柄。与资产句柄的区别是它对应场景中的 GameObject，额外承担销毁职责。</summary>
    /// <typeparam name="T">实例的组件类型，通常是 <see cref="GameObject"/>。</typeparam>
    public interface IObjectHandle<out T> : IResourceHandle where T : Object
    {
        /// <summary>实例化出来的组件。销毁由句柄负责，业务方不应擅自 Destroy 后再 Dispose。</summary>
        T Instance { get; }
    }

    /// <summary>场景句柄。场景卸载只能在运行时异步进行。</summary>
    public interface ISceneHandle : IResourceHandle
    {
        /// <summary>已加载的场景。</summary>
        Scene Scene { get; }
        /// <summary>异步卸载场景。Dispose 不会等待卸载完成，需要确定性时长的场景请显式调用本方法。</summary>
        /// <returns>卸载完成的任务。</returns>
        Task UnloadAsync();
    }

    /// <summary>
    /// 资源服务：业务层唯一应当依赖的资源加载入口。负责缓存、引用计数、并发合并与统计，
    /// 把具体后端的差异藏在 <see cref="IResourceProvider"/> 后面。
    /// </summary>
    /// <remarks>
    /// 所有方法都必须在主线程调用：Unity 的资产加载与实例化都要求主线程，服务内部不会为你切换线程。
    /// 但返回的 Task 可以跨线程 await，await 之后的续体是否回到主线程取决于调用方的同步上下文。
    /// 服务本身由 <see cref="ResourceModule"/> 注册到内核容器，随内核生命周期创建与销毁。
    /// </remarks>
    public interface IResourceService
    {
        /// <summary>运行期统计快照。每次访问都返回同一个实例，字段由服务内部更新，非线程安全。</summary>
        ResourceServiceStats Stats { get; }
        /// <summary>加载资产并返回带引用计数的句柄。相同 key 的并发请求会被合并为一次底层加载。</summary>
        /// <typeparam name="T">资产类型，需与资源本身一致。</typeparam>
        /// <param name="key">资源地址。</param>
        /// <param name="cancellationToken">取消令牌。取消只会影响本次等待，不会中断已被其他调用方共享的底层加载。</param>
        /// <returns>资产句柄，调用方负责 Dispose。</returns>
        Task<IAssetHandle<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken = default) where T : Object;
        /// <summary>实例化预制体。</summary>
        /// <param name="key">预制体资源地址。</param>
        /// <param name="parent">父节点，null 表示挂在当前激活场景根下。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实例句柄，Dispose 时会销毁实例并释放引用。</returns>
        Task<IObjectHandle<GameObject>> InstantiateAsync(string key, Transform? parent = null, CancellationToken cancellationToken = default);
        /// <summary>加载场景。</summary>
        /// <param name="key">场景资源地址。</param>
        /// <param name="mode">加载模式。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>场景句柄。</returns>
        Task<ISceneHandle> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken = default);
        /// <summary>批量预加载，用于把明显的卡顿提前到加载界面。失败不会抛出，只计入统计。</summary>
        /// <param name="keys">资源地址集合。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>全部预加载任务（含失败）完成时结束。</returns>
        Task PreloadAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 资源服务统计。用于性能面板与线上问题排查，所有字段都是单调累加或当前值快照。
    /// </summary>
    /// <remarks>
    /// 字段的 setter 是 internal，外部只能读：统计口径必须由 <see cref="ResourceService"/> 统一维护，
    /// 否则面板上会看到互相矛盾的数字。
    /// </remarks>
    public sealed class ResourceServiceStats
    {
        /// <summary>服务是否已完成初始化。未初始化时调用加载方法会抛异常。</summary>
        public bool IsInitialized { get; internal set; }
        /// <summary>当前存活的资产句柄数量。持续增长通常意味着业务侧漏了 Dispose。</summary>
        public int ActiveAssetHandles { get; internal set; }
        /// <summary>当前存活的实例句柄数量。含已销毁但未 Dispose 的实例。</summary>
        public int ActiveObjectHandles { get; internal set; }
        /// <summary>当前存活的场景句柄数量。</summary>
        public int ActiveSceneHandles { get; internal set; }
        /// <summary>正在进行中的加载请求数（已合并的并发请求也算多个）。</summary>
        public int PendingLoads { get; internal set; }
        /// <summary>命中内部缓存的累计次数。命中率高说明重复加载被有效合并。</summary>
        public long CacheHits { get; internal set; }
        /// <summary>未命中缓存的累计次数，对应真正打到后端的加载。</summary>
        public long CacheMisses { get; internal set; }
        /// <summary>累计发起的加载请求数，含缓存命中与失败。</summary>
        public long TotalLoads { get; internal set; }
        /// <summary>累计失败的加载数。线上该值上升通常意味着资源缺失或版本不一致。</summary>
        public long FailedLoads { get; internal set; }
        /// <summary>累计被取消的加载数，用于区分「失败」与「主动放弃」。</summary>
        public long CanceledLoads { get; internal set; }
    }
}
