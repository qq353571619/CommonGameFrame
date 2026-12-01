#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.Exceptions;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using UnityAddressables = UnityEngine.AddressableAssets.Addressables;
using Object = UnityEngine.Object;
using ValueTask = System.Threading.Tasks.ValueTask;

// 保证本程序集即便没有任何代码被显式引用，也不会被 IL2CPP 的托管代码裁剪掉：
// Provider 完全通过反射（ResourceProviderFactoryAttribute）发现，
// 裁剪器看不到任何静态引用，会把它整个删掉，最终表现为「启动时报找不到后端」。
[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Frame.Resources.Addressables
{
    /// <summary>
    /// Addressables 后端的工厂。只做一件事：把包名交给 Provider。
    /// </summary>
    /// <remarks>
    /// 工厂本身无状态，注册表会缓存并复用同一个实例，因此不能在这里保存任何与包相关的状态。
    /// <c>Preserve</c> 与装配件级的 <c>AlwaysLinkAssembly</c> 一起，构成防止裁剪的双保险。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    [ResourceProviderFactory(ResourceBackend.Addressables)]
    public sealed class AddressablesResourceProviderFactory : IResourceProviderFactory
    {
        /// <summary>创建 Provider 实例。</summary>
        /// <param name="packageName">资源包名，会由构造方做路径安全校验。</param>
        /// <returns>新的 Addressables Provider。</returns>
        public IResourceProvider Create(string packageName) => new AddressablesResourceProvider(packageName);
    }

    /// <summary>
    /// Addressables 后端的资源提供者。同时实现加载与热更两套接口，是本包中体量最大的类型。
    /// </summary>
    /// <remarks>
    /// 用 <c>partial</c> 拆成两个文件：本文件只放「加载侧」（初始化、加载资产/实例/场景、释放），
    /// 热更侧（目录管理、下载、激活、回滚）在 <c>AddressablesResourceUpdateProvider.cs</c> 中。
    /// 拆分的边界是「是否触碰 catalog 状态」——加载侧完全不关心资源来自随包还是热更目录。
    ///
    /// 关键的 Addressables 语义约束（踩过的坑都在这里）：
    /// 1) 每个 <c>AsyncOperationHandle</c> 都必须 Release，否则引用的 AssetBundle 永远不会卸载；
    /// 2) 取消 <c>Task</c> 不会取消底层操作，操作仍会跑完，因此释放必须等它完成（见 <c>TrackLateOperation</c>）；
    /// 3) <c>InitializeAsync</c> 返回的句柄是共享的，并发调用方拿到同一个句柄，谁都不能随便 Release 别人的那份。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed partial class AddressablesResourceProvider : IResourceProvider, IResourceUpdateProvider
    {
        /// <summary>资源包名。参与本地目录拼接，构造时已校验，之后不可变。</summary>
        private readonly string _packageName;

        /// <summary>后端类型，恒为 Addressables。</summary>
        public ResourceBackend Backend => ResourceBackend.Addressables;
        /// <summary>资源包名，供热更状态目录与诊断使用。</summary>
        public string PackageName => _packageName;

        /// <summary>
        /// 初始化 Addressables 运行时。幂等，并发调用会共享同一次初始化。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。取消只影响本次等待，不会中断底层初始化。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <exception cref="OperationException">Addressables 初始化失败时抛出。</exception>
        /// <remarks>
        /// 这里对句柄做了一次额外的 <c>Acquire</c>：并发调用方共享同一个句柄，但释放责任是各自的，
        /// 我们自己拿一份引用，才能在 finally 里安全 Release 而不影响别人。
        /// 若不加这一次 Acquire，Release 会把别人还在用的初始化句柄一起销毁。
        /// </remarks>
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            // 取消要尽早生效，避免已经取消的请求还去触发一次 InitializeAsync。
            cancellationToken.ThrowIfCancellationRequested();
            // Addressables 的初始化句柄是全局共享的。这里补一次 Acquire，
            // 使本 Provider 拥有一份独立引用，后续 Release 不会误伤其他持有者。
            // Concurrent callers get the same handle without an extra reference, so this provider holds its own.
            var operation = UnityAddressables.InitializeAsync();
            UnityAddressables.ResourceManager.Acquire(operation);
            try
            {
                // 等待期间支持取消；底层初始化一旦开始就必须跑完，不能真的中断。
                await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, "initialize Addressables");
                // 安装 InternalIdTransformFunc：它是热更「改路径」的唯一入口，
                // 必须在任何资源加载之前完成安装，否则首批加载会绕过热更目录。
                ConfigureUpdateCallbacks();
                // 并发数直接影响 Addressables 的 WebRequestQueue，全局生效，因此只在启用热更时设置，
                // 避免影响不关心热更的项目。
                if (_updateConfig.Enabled)
                    UnityEngine.ResourceManagement.WebRequestQueue.SetMaxConcurrentRequests(_updateConfig.MaximumConcurrency);
                // 记录「随包状态」作为回滚兜底：没有它，热更失败后就无法退回内置资源。
                lock (_updateGate)
                {
                    _initialized = true;
                    _initialState ??= new CatalogState
                    {
                        Routes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                        Locators = GetContentLocatorInfos(null)
                    };
                }
            }
            finally
            {
                // IsValid 判断不能省：初始化作业可能已经自行释放句柄，重复 Release 会抛异常。
                if (operation.IsValid())
                    UnityAddressables.Release(operation);
            }
        }

        /// <summary>
        /// 加载资产并返回租约。
        /// </summary>
        /// <typeparam name="T">资产类型。</typeparam>
        /// <param name="key">Addressables 地址或 label。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>资产租约，释放时归还 Addressables 引用计数。</returns>
        /// <exception cref="OperationException">句柄无效、加载失败或返回空资产时抛出。</exception>
        /// <remarks>
        /// 取消的语义需要特别注意：<see cref="AsyncUtility.WithCancellation"/> 只是让等待提前结束，
        /// 底层操作仍在继续。因此 catch 里必须区分「已完成」与「仍在进行」——
        /// 前者可以直接 Release，后者要等它完成后再 Release，否则 Addressables 内部会残留未释放的句柄。
        /// </remarks>
        public async Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            // 句柄在 try 之外声明：catch 里需要它来清理。
            AsyncOperationHandle<T> operation = default;
            try
            {
                operation = UnityAddressables.LoadAssetAsync<T>(key);
                var asset = await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"load Addressables asset '{key}'");
                if (asset == null)
                    throw new OperationException($"Addressables returned a null asset for '{key}'.");
                var released = 0;
                return new ResourceAssetLease<T>(asset, () =>
                {
                    // 租约的释放用 Interlocked 保证幂等：服务层已经保证只释放一次，
                    // 但 Provider 不能假设调用方一定守约，多一层保护成本极低。
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        UnityAddressables.Release(operation);
                });
            }
            // 失败路径的清理：无论是加载失败还是等待被取消，句柄都必须归还。
            catch
            {
                if (operation.IsValid())
                {
                    // 已完成：直接 Release。此时操作不会再触碰句柄，安全。
                    if (operation.IsDone)
                        UnityAddressables.Release(operation);
                    else
                        // 未完成：底层仍在跑，提前 Release 会让 Addressables 在回调里访问已释放的句柄。
                        // 交给 TrackLateOperation 等它结束后再释放。
                        TrackLateOperation(operation, () => UnityAddressables.Release(operation));
                }
                throw;
            }
        }

        /// <summary>
        /// 实例化预制体并返回租约。
        /// </summary>
        /// <param name="key">预制体地址。</param>
        /// <param name="parent">父节点，null 表示挂在当前激活场景根下。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实例租约，释放时销毁实例并归还引用计数。</returns>
        /// <exception cref="OperationException">句柄无效、加载失败或实例为空时抛出。</exception>
        /// <remarks>
        /// <c>instantiateInWorldSpace: false</c> 是刻意的：UI 与场景物件都希望保持预制体自身的本地变换，
        /// 若按世界坐标实例化，挂在 Canvas 下的 UI 会因为世界坐标被重置而跑到屏幕外。
        /// 释放走 <c>ReleaseInstance</c> 而非 <c>Release</c>：前者才会真正 Destroy 实例。
        /// </remarks>
        public async Task<ResourceAssetLease<GameObject>> InstantiateAsync(string key, Transform? parent, CancellationToken cancellationToken)
        {
            AsyncOperationHandle<GameObject> operation = default;
            try
            {
                operation = UnityAddressables.InstantiateAsync(key, parent, instantiateInWorldSpace: false);
                var instance = await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"instantiate Addressables asset '{key}'");
                if (instance == null)
                    throw new OperationException($"Addressables returned a null instance for '{key}'.");
                var released = 0;
                return new ResourceAssetLease<GameObject>(instance, () =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        // ReleaseInstance 同时承担「销毁实例」与「归还引用计数」两件事，
                        // 用错成 Release 会留下一个永远不会被销毁的 GameObject。
                        UnityAddressables.ReleaseInstance(operation);
                });
            }
            catch
            {
                if (operation.IsValid())
                {
                    if (operation.IsDone)
                        UnityAddressables.ReleaseInstance(operation);
                    else
                        TrackLateOperation(operation, () => UnityAddressables.ReleaseInstance(operation));
                }
                throw;
            }
        }

        /// <summary>
        /// 加载场景并返回租约。
        /// </summary>
        /// <param name="key">场景地址。</param>
        /// <param name="mode">加载模式。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>场景租约，卸载回调负责卸载场景并释放句柄。</returns>
        /// <exception cref="OperationException">加载失败时抛出。</exception>
        /// <remarks>
        /// <c>activateOnLoad: true</c> 表示加载完成即激活。若将来需要「加载完但不切换」的预加载语义，
        /// 需要改成 false 并在外部显式激活，同时租约结构也要相应扩展。
        /// 卸载回调里用 <c>unloadStarted</c> 标志做幂等：场景卸载可能被多处触发（句柄 Dispose + 服务关闭），
        /// 第二次卸载会抛「场景不存在」异常并污染关闭日志。
        /// </remarks>
        public async Task<ResourceSceneLease> LoadSceneAsync(string key, LoadSceneMode mode, CancellationToken cancellationToken)
        {
            var operation = UnityAddressables.LoadSceneAsync(key, mode, activateOnLoad: true);
            try
            {
                await AsyncUtility.WithCancellation(operation.Task, cancellationToken);
                EnsureSucceeded(operation, $"load Addressables scene '{key}'");
                // 场景租约的卸载是异步的，因此用 Interlocked 保证只启动一次。
                var unloadStarted = 0;
                return new ResourceSceneLease(operation.Result.Scene, async () =>
                {
                    // 句柄已失效说明已经被释放过，直接返回，避免重复卸载。
                    if (!operation.IsValid() || Interlocked.Exchange(ref unloadStarted, 1) != 0)
                        return;
                    try
                    {
                        await UnloadSceneAsync(operation, key);
                    }
                    catch
                    {
                        // 卸载失败时仍要释放句柄，否则这个句柄再也没有机会被归还。
                        if (operation.IsValid())
                            UnityAddressables.Release(operation);
                        throw;
                    }
                });
            }
            // 加载失败：如果句柄已经创建，必须把它清理掉再向外抛，
            // 否则失败的场景加载会留下一个占着内存的句柄。
            catch (Exception loadException)
            {
                if (operation.IsValid())
                {
                    try
                    {
                        await UnloadSceneAsync(operation, key);
                    }
                    catch (Exception releaseException)
                    {
                        // 两个异常都要保留：加载失败是主因，清理失败会让资源泄漏，排查时两者都需要看到。
                        throw new AggregateException($"Failed to clean up Addressable scene '{key}'.", loadException, releaseException);
                    }
                }
                throw;
            }
        }

        /// <summary>
        /// 卸载场景并释放相关句柄。
        /// </summary>
        /// <param name="operation">场景加载句柄。</param>
        /// <param name="key">场景地址，仅用于错误消息。</param>
        /// <returns>卸载完成的任务。</returns>
        /// <exception cref="OperationException">卸载失败时抛出。</exception>
        /// <remarks>
        /// 用 <c>autoReleaseHandle: false</c> 手动管理卸载句柄与加载句柄的释放：
        /// 自动释放只在成功路径生效，失败时（例如场景已被手动卸载）就会泄漏，
        /// 而失败恰恰是最需要保证清理的场景。
        /// </remarks>
        private static async Task UnloadSceneAsync(AsyncOperationHandle<SceneInstance> operation, string key)
        {
            var unload = UnityAddressables.UnloadSceneAsync(operation, autoReleaseHandle: false);
            // 手动释放，确保卸载失败也不会泄漏场景句柄。
            // 手动释放，确保卸载失败也不会泄漏场景句柄。
            try
            {
                await unload.Task;
                EnsureSucceeded(unload, $"unload Addressables scene '{key}'");
            }
            // finally：卸载成功与否都要归还两个句柄，这是本方法存在的唯一价值。
            finally
            {
                if (unload.IsValid())
                    UnityAddressables.Release(unload);
                if (operation.IsValid())
                    UnityAddressables.Release(operation);
            }
        }

        /// <summary>释放 Provider。实际逻辑在热更侧（需要处理 catalog 句柄与回调还原）。</summary>
        /// <returns>代表释放完成的 <c>ValueTask</c>，多次调用返回同一个任务。</returns>
        public ValueTask DisposeAsync() => new(_updateDisposeTask.Value);

        /// <summary>
        /// 校验 Addressables 操作是否成功。
        /// </summary>
        /// <param name="operation">操作句柄。</param>
        /// <param name="action">动作描述，用于拼装错误消息。</param>
        /// <exception cref="OperationException">句柄无效或状态非 Succeeded 时抛出。</exception>
        /// <remarks>
        /// 先判 <c>IsValid</c> 再读 <c>Status</c>：对已释放的句柄读状态在部分 Addressables 版本上会抛异常，
        /// 那样错误信息会变成「访问已释放对象」，完全掩盖真正的原因。
        /// </remarks>
        private static void EnsureSucceeded(AsyncOperationHandle operation, string action)
        {
            // 句柄无效通常意味着上一步就失败了（例如加载被取消后自行释放），给出明确消息便于定位。
            if (!operation.IsValid())
                throw new OperationException($"Failed to {action}: the operation handle is invalid.");
            // 把 Addressables 的原始异常塞进 InnerException：里面才有 HTTP 状态码、bundle 名等关键线索。
            if (operation.Status != AsyncOperationStatus.Succeeded)
                throw new OperationException($"Failed to {action}.", operation.OperationException);
        }
    }
}
