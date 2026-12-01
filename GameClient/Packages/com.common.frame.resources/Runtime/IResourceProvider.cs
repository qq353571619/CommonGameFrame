#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Frame.Resources
{
    /// <summary>
    /// 一次资产加载的租约（lease）：持有期间资产不会被卸载，用完必须调用 <see cref="Release"/> 归还引用。
    /// </summary>
    /// <remarks>
    /// 之所以用「租约」而不是直接返回资产对象，是因为底层（Addressables / AssetBundle）按引用计数管理卸载：
    /// Provider 无法知道业务方什么时候用完，只能把释放时机交还给调用方。忘记 Release 的后果是资产常驻内存，
    /// 直到切场景或 Provider 整体销毁才被回收。
    /// 该结构体是只读的且不可释放，被拷贝后每个副本都持有同一个 Release 委托，业务层必须只保留一份并以它为释放依据。
    /// </remarks>
    public readonly struct ResourceAssetLease<T> where T : Object
    {
        /// <summary>已加载完成、可直接使用的资产对象。生命周期由本租约保证，不在 Release 之后使用。</summary>
        public T Asset { get; }
        /// <summary>
        /// 归还引用的回调。约定为幂等（多次调用只有第一次生效），但调用方仍应保证只调一次，
        /// 避免依赖 Provider 的幂等实现细节。
        /// </summary>
        public Action Release { get; }

        /// <summary>构造租约。</summary>
        /// <param name="asset">已加载的资产，不能为 null。</param>
        /// <param name="release">归还引用的回调，不能为 null，否则租约永远无法释放。</param>
        /// <exception cref="ArgumentNullException">任一参数为 null 时抛出。</exception>
        public ResourceAssetLease(T asset, Action release)
        {
            Asset = asset ?? throw new ArgumentNullException(nameof(asset));
            Release = release ?? throw new ArgumentNullException(nameof(release));
        }
    }

    /// <summary>
    /// 一次场景加载的租约。场景是 Unity 的全局状态而非普通资产，因此释放动作被建模成异步的 <see cref="Unload"/>。
    /// </summary>
    /// <remarks>
    /// 场景卸载必须走异步（<c>SceneManager.UnloadSceneAsync</c>），而且通常要等 <c>allowSceneActivation</c> 生效，
    /// 所以这里不能像资产租约那样提供一个同步的 Release 委托。
    /// </remarks>
    public readonly struct ResourceSceneLease
    {
        /// <summary>已加载的场景句柄，可直接传给 <c>SceneManager.SetActiveScene</c> 等 API。</summary>
        public Scene Scene { get; }
        /// <summary>卸载该场景的异步回调。卸载完成后场景句柄失效，不可再次使用。</summary>
        public Func<Task> Unload { get; }

        /// <summary>构造场景租约。</summary>
        /// <param name="scene">已加载完成的场景。</param>
        /// <param name="unload">卸载回调，不能为 null，否则场景会一直驻留在内存里。</param>
        /// <exception cref="ArgumentNullException"><paramref name="unload"/> 为 null 时抛出。</exception>
        public ResourceSceneLease(Scene scene, Func<Task> unload)
        {
            Scene = scene;
            Unload = unload ?? throw new ArgumentNullException(nameof(unload));
        }
    }

    /// <summary>
    /// 资源后端抽象。上层只依赖这组方法，屏蔽 Addressables 与 YooAsset 的 API 差异。
    /// </summary>
    /// <remarks>
    /// 所有方法都返回 <see cref="Task"/>，但实现可能在主线程同步完成（例如资产已在缓存中），
    /// 调用方不应当把「返回 Task」理解为「一定在后台线程执行」——Unity 的资产加载大多必须在主线程发起。
    /// 实现方必须保证同一 key 的并发请求被合并，否则会重复触发底层 IO。
    /// </remarks>
    public interface IResourceProvider
    {
        /// <summary>当前实现对应的后端类型。用于日志、诊断面板与后端能力分支判断。</summary>
        ResourceBackend Backend { get; }
        /// <summary>初始化后端。<see cref="ResourceService.InitializeAsync"/> 首次调用时驱动，只会执行一次。</summary>
        /// <param name="cancellationToken">取消令牌。取消后后端可能处于半初始化状态，调用方不应继续使用。</param>
        Task InitializeAsync(CancellationToken cancellationToken);
        /// <summary>按 key 异步加载资产，返回带引用计数的租约。</summary>
        /// <typeparam name="T">期望的资产类型。实现方需在类型不匹配时报错而不是返回 null。</typeparam>
        /// <param name="key">资源地址 / 定位键，格式由具体后端决定。</param>
        /// <param name="cancellationToken">取消令牌。取消后不得泄露底层句柄。</param>
        /// <returns>资产租约；调用方负责调用其 Release。</returns>
        Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object;
        /// <summary>按 key 实例化预制体，返回实例句柄而非资产本身。</summary>
        /// <param name="key">预制体的资源地址。</param>
        /// <param name="parent">可选父节点，为 null 时挂在场景根。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实例句柄；销毁实例与释放引用由句柄负责。</returns>
        Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken);
        /// <summary>异步加载场景。</summary>
        /// <param name="key">场景资源地址。</param>
        /// <param name="mode">加载模式，单场景模式会替换当前场景，附加模式用于分块流式加载。</param>
        /// <param name="cancellationToken">取消令牌。已开始激活的场景无法真正取消，实现方需自行处理残留。</param>
        /// <returns>场景租约。</returns>
        Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken);
        /// <summary>
        /// 释放后端持有的全部资源。由 <see cref="ResourceService.DisposeAsync"/> 在关闭阶段调用，只会调用一次。
        /// </summary>
        /// <returns>异步释放任务。</returns>
        ValueTask DisposeAsync();
    }

    /// <summary>
    /// 标记一个类为某后端的 Provider 工厂。注册表通过反射扫描该特性完成发现，
    /// 因此新增后端不需要修改任何中心化代码。
    /// </summary>
    /// <remarks>
    /// 只允许标在类上且不继承（<c>Inherited = false</c>），避免派生类意外继承父类的后端归属。
    /// 同一后端出现多个标记会被注册表视为配置错误并抛异常，而不是「后注册的覆盖先注册的」——
    /// 静默覆盖会让打包后实际生效的后端取决于程序集扫描顺序，极难排查。
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class ResourceProviderFactoryAttribute : Attribute
    {
        /// <summary>该工厂负责创建的后端类型。</summary>
        public ResourceBackend Backend { get; }

        /// <summary>构造特性。</summary>
        /// <param name="backend">工厂产出的 Provider 所属后端。</param>
        public ResourceProviderFactoryAttribute(ResourceBackend backend)
        {
            Backend = backend;
        }
    }

    /// <summary>后端 Provider 工厂。实现类由 <see cref="ResourceProviderFactoryAttribute"/> 标记并被反射实例化。</summary>
    /// <remarks>
    /// 工厂被设计成无状态且由注册表缓存复用，因此不能把「某个包的 Provider」状态存在工厂上，
    /// 必须存在每次 <see cref="Create"/> 返回的实例里。
    /// </remarks>
    public interface IResourceProviderFactory
    {
        /// <summary>为指定包创建 Provider 实例。</summary>
        /// <param name="packageName">资源包名，需满足 <see cref="ResourceUpdateStateStore.ValidatePackageName"/> 的命名约定。</param>
        /// <returns>新建的 Provider，调用方独占其生命周期。</returns>
        IResourceProvider Create(string packageName);
    }
}
