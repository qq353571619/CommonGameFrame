#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;
using UnityEngine.SceneManagement;
using YooAsset;
using Object = UnityEngine.Object;
using SceneHandle = YooAsset.SceneHandle;

// 与 Addressables 侧同理：Provider 只被特性标记、通过反射发现，没有任何静态引用，
// 必须显式声明「始终链接本程序集」，否则 IL2CPP 裁剪后运行时会找不到后端实现。
[assembly: UnityEngine.Scripting.AlwaysLinkAssembly]

namespace Frame.Resources.YooAsset
{
    /// <summary>
    /// YooAsset 后端的工厂。无状态，由注册表缓存复用。
    /// </summary>
    /// <remarks>
    /// 只负责把包名传给 Provider。包名的合法性校验放在 Provider 构造函数里，
    /// 保证「不管从哪条路径创建」都会被检查到。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    [ResourceProviderFactory(ResourceBackend.YooAsset)]
    public sealed class YooAssetResourceProviderFactory : IResourceProviderFactory
    {
        /// <summary>创建 Provider 实例。</summary>
        /// <param name="packageName">资源包名。</param>
        /// <returns>新的 YooAsset Provider。</returns>
        public IResourceProvider Create(string packageName) => new YooAssetResourceProvider(packageName);
    }

    /// <summary>
    /// YooAsset 后端的资源提供者。同时实现加载与热更两套接口。
    /// </summary>
    /// <remarks>
    /// 与 Addressables 的设计差异在于「包」的概念：YooAsset 用 <c>ResourcePackage</c> 表示一个资源包，
    /// 包的初始化与销毁是全局共享的（见内嵌的 <see cref="YooAssetRuntime"/>），
    /// 因此本类的职责更接近「一个包的租约持有者 + 一层生命周期编排」。
    ///
    /// 三条必须遵守的约束：
    /// 1) 包按包名全局共享并引用计数，Provider 不能直接 Destroy 包，必须成对调用 Acquire/Release；
    /// 2) 加载句柄（<c>HandleBase</c>）必须 Release，否则包的资源不会真正卸载；
    /// 3) 取消只退出等待，不能取消官方操作，因此清理必须等操作自然结束后再做。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed partial class YooAssetResourceProvider : IResourceProvider, IResourceUpdateProvider
    {
        /// <summary>资源包名。同时作为 YooAsset 的包标识与本地目录名。</summary>
        private readonly string _packageName;
        // 操作登记表只短期持锁，等待加载或清理时不会占用它。
        private readonly object _cleanupGate = new();
        /// <summary>在途操作集合。关停时等待它们全部结束，避免包在有人使用时被销毁。</summary>
        private readonly HashSet<Task> _operations = new();
        /// <summary>在途操作的异常收集。这些异常没有调用方可以接收（例如迟到的清理任务），只能在排空时统一报告。</summary>
        private readonly List<Exception> _operationErrors = new();
        // 初始化与销毁串行，避免获取引用和释放引用交错。
        private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
        /// <summary>
        /// Provider 级生命周期令牌。Dispose 时取消，使所有正在等待的加载/更新尽快退出，
        /// 而不是让关停流程干等一个可能持续数分钟的网络请求。
        /// </summary>
        private readonly CancellationTokenSource _lifetimeCts = new();
        /// <summary>延迟释放任务，保证并发 Dispose 只执行一次，并让所有调用方拿到同一个结果。</summary>
        private readonly Lazy<Task> _disposeTask;
        /// <summary>当前持有的包。null 表示尚未初始化或已释放。</summary>
        private ResourcePackage? _package;
        /// <summary>是否已经 Acquire 过包（0/1）。用于保证 Release 与 Acquire 严格配对。</summary>
        private int _packageAcquired;
        /// <summary>释放标志（0/1）。</summary>
        private int _disposed;

        /// <summary>后端类型，恒为 YooAsset。</summary>
        public ResourceBackend Backend => ResourceBackend.YooAsset;
        /// <summary>资源包名，供热更状态目录与诊断使用。</summary>
        public string PackageName => _packageName;

        /// <summary>构造 Provider。</summary>
        /// <param name="packageName">资源包名，不能为 null。</param>
        /// <exception cref="ArgumentException">包名不符合文件路径命名规范时抛出。</exception>
        /// <remarks>构造阶段不做任何 YooAsset 调用：初始化的成败需要异步报告给调用方。</remarks>
        public YooAssetResourceProvider(string packageName)
        {
            ResourceUpdateStateStore.ValidatePackageName(packageName);
            _packageName = packageName;
            _disposeTask = new Lazy<Task>(DisposeCoreAsync, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>
        /// 初始化：获取（或创建）包并完成 YooAsset 的初始化流程。幂等。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <exception cref="ObjectDisposedException">Provider 已释放时抛出。</exception>
        /// <exception cref="InvalidOperationException">包初始化失败或没有可用清单时抛出。</exception>
        /// <remarks>
        /// 关键点：官方初始化由同包的多个调用方共享，单个调用方取消不能终止它，
        /// 因此这里把「调用方的令牌」与「Provider 生命周期令牌」串联后只用于等待；
        /// 真正传给官方初始化的永远是 <c>None</c> 或共享令牌（见 <see cref="InitializePackageCoreAsync"/>）。
        /// 初始化失败会顺手释放已获取的包引用，保证不会留下「引用了但没初始化成功」的悬挂包。
        /// </remarks>
        public async Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            // 串联两个令牌：调用方取消或 Provider 释放都能让等待立刻结束。
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
            // 串行化初始化与销毁：并发的 Acquire/Release 交错会让引用计数无法收敛。
            await _lifecycleGate.WaitAsync(lifetime.Token);
            try
            {
                ThrowIfDisposed();
                // 已初始化且包仍有效：直接返回，这是最常见的快路径。
                if (_package != null && _package.PackageValid)
                    return;

                // 按包名获取包：同包共享同一个实例，引用计数 +1。
                var package = await YooAssetRuntime.AcquirePackageAsync(_packageName, lifetime.Token);
                _package = package;
                // 用 Volatile 写：其它线程可能在无锁路径上读这个标志来决策是否 Release。
                Volatile.Write(ref _packageAcquired, 1);

                try
                {
                    await YooAssetRuntime.InitializePackageAsync(
                        _packageName,
                        () => InitializePackageCoreAsync(package),
                        lifetime.Token);
                    // 初始化后再次检查取消/释放：初始化可能耗时较久，期间状态可能已变。
                    lifetime.Token.ThrowIfCancellationRequested();
                    ThrowIfDisposed();
                }
                catch (Exception exception)
                {
                    try
                    {
                        // 初始化失败必须把包引用还回去，否则包会一直留在全局表里且引用计数不为 0。
                        await ReleasePackageAsync();
                    }
                    catch (Exception cleanupException)
                    {
                        // 两个异常都保留：初始化失败是主因，清理失败会泄漏，排查时都需要。
                        throw new AggregateException(
                            $"Failed to initialize and clean up YooAsset package '{_packageName}'.",
                            exception,
                            cleanupException);
                    }
                    throw;
                }
            }
            finally
            {
                // 释放信号量放在 finally：即使异常也不能把 Provider 永久锁死。
                _lifecycleGate.Release();
            }
        }

        // 官方初始化由同包共享，单个调用方取消不能终止它。
        /// <summary>
        /// 官方包初始化的实际内容：按运行模式选择文件系统 → 请求版本 → 加载清单。
        /// </summary>
        /// <param name="package">目标包。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <exception cref="InvalidOperationException">模拟构建缺少目录、或最终没有可用清单时抛出。</exception>
        /// <remarks>
        /// 三种模式分别对应：编辑器模拟（直接读工程产物）、受管热更（内置 + 沙盒两层文件系统）、
        /// 离线模式（只读内置）。模式在编译期与配置共同决定，运行期不可切换。
        /// 这里所有官方操作都传 <see cref="CancellationToken.None"/>：它们是共享的，
        /// 单个 Provider 的取消会让其他调用方拿到半初始化的包。
        /// </remarks>
        private async Task InitializePackageCoreAsync(ResourcePackage package)
        {
            // 只有从未初始化过的包才需要走完整流程；已初始化的包可能由同包的其他 Provider 完成。
            if (package.InitializeStatus == EOperationStatus.None)
            {
                InitializePackageOptions options;
#if UNITY_EDITOR
                var buildResult = EditorSimulateBuildInvoker.Build(_packageName, (int)EBundleType.VirtualAssetBundle);
                // 模拟构建的根目录为空说明打包产物缺失，继续下去只会在加载清单时抛出更难懂的错误。
                if (string.IsNullOrWhiteSpace(buildResult.PackageRootDirectory))
                    throw new InvalidOperationException($"YooAsset simulation did not produce a package directory for '{_packageName}'.");
                options = new EditorSimulateModeOptions
                {
                    EditorFileSystemParameters = FileSystemParameters.CreateDefaultEditorFileSystemParameters(
                        buildResult.PackageRootDirectory)
                };
#else
                // 受管热更：内置文件系统提供随包资源，沙盒文件系统指向可写的下载目录，
                // YooAsset 会按优先级从两层里找文件——这就是「热更覆盖随包」的实现方式。
                if (_updateConfig.Enabled)
                {
                    ConfigureUpdateFileSystems();
                    var fileSystems = new CustomPlayModeOptions();
                    fileSystems.FileSystemParameterList.Add(FileSystemParameters.CreateDefaultBuiltinFileSystemParameters(_builtinRoot));
                    fileSystems.FileSystemParameterList.Add(FileSystemParameters.CreateDefaultSandboxFileSystemParameters(
                        new ResourceUpdateRemoteService(this), _sandboxRoot));
                    options = fileSystems;
                }
                else
                {
                    options = new OfflinePlayModeOptions
                    {
                        BuiltinFileSystemParameters = FileSystemParameters.CreateDefaultBuiltinFileSystemParameters()
                    };
                }
#endif
                var initialize = package.InitializePackageAsync(options);
                await AwaitOperationAsync(ToTask(initialize), CancellationToken.None);
                EnsureSucceeded(initialize, $"initialize YooAsset package '{_packageName}'");
            }

            // 包仍无效说明前面既没加载成功也没能复用，此时必须走完整的版本请求与清单加载。
            if (!package.PackageValid)
            {
                string packageVersion;
#if UNITY_EDITOR
                var version = package.RequestPackageVersionAsync();
                await AwaitOperationAsync(ToTask(version), CancellationToken.None);
                EnsureSucceeded(version, $"request YooAsset package version '{_packageName}'");
                packageVersion = version.PackageVersion;
#else
                if (_updateConfig.Enabled)
                    packageVersion = await LoadBundledVersionAsync();
                else
                {
                    var version = package.RequestPackageVersionAsync();
                    await AwaitOperationAsync(ToTask(version), CancellationToken.None);
                    EnsureSucceeded(version, $"request YooAsset package version '{_packageName}'");
                    packageVersion = version.PackageVersion;
                }
#endif

                // 记录内置版本：回滚到随包资源时需要它来还原清单文件。
                lock (_cleanupGate)
                    _initialVersion ??= packageVersion;
                // 超时时间取自配置；未启用热更时用 60 秒的保守默认值（本地读取其实瞬间完成）。
                var manifest = package.LoadPackageManifestAsync(new LoadPackageManifestOptions(packageVersion, _updateConfig.Enabled ? _updateConfig.RequestTimeoutSeconds : 60));
                await AwaitOperationAsync(ToTask(manifest), CancellationToken.None);
                EnsureSucceeded(manifest, $"load YooAsset package manifest '{_packageName}'");
            }

            // 兜底断言：走到这里包仍无效，说明清单加载静默失败了，必须显式报错。
            if (!package.PackageValid)
                throw new InvalidOperationException($"YooAsset package '{_packageName}' has no active manifest.");
        }

        /// <summary>
        /// 加载资产并返回租约。
        /// </summary>
        /// <typeparam name="T">资产类型。</typeparam>
        /// <param name="key">资源地址。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>资产租约，释放时归还 YooAsset 句柄。</returns>
        /// <exception cref="InvalidOperationException">资产类型不匹配或句柄状态失败时抛出。</exception>
        /// <remarks>
        /// 这里对「句柄」与「操作」做了区分：YooAsset 的句柄只在 Release 时归还，
        /// 而操作可能因取消而延迟完成，因此取消后仍要持有句柄直到操作结束（由 <see cref="AwaitOperationAsync"/> 处理）。
        /// 用闭包捕获 <c>released</c> 而不是字段，保证每个租约独立幂等。
        /// </remarks>
        public async Task<ResourceAssetLease<T>> LoadAssetAsync<T>(string key, CancellationToken cancellationToken) where T : Object
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 登记本次操作：关停时会等它结束，避免句柄在包销毁后被使用。
            var operation = BeginOperation();
            try
            {
                // 取包并校验有效性：未初始化时给出明确的「not initialized」错误。
                var package = GetInitializedPackage();
                AssetHandle? handle = null;
                var released = 0;
                // 释放动作抽成局部委托，正常返回与异常路径共用，保证只有一份释放逻辑。
                Action releaseHandle = () =>
                {
                    if (Interlocked.Exchange(ref released, 1) == 0)
                        handle?.Release();
                };
                try
                {
                    // LoadAssetAsync 本身是同步返回句柄、异步完成加载的，因此先拿句柄再等待。
                    handle = package.LoadAssetAsync<T>(key);
                    await AwaitOperationAsync(WaitForHandleAsync(handle), cancellationToken);
                    // 状态校验必须做：YooAsset 失败时不抛异常，只把状态置为 Failed。
                    EnsureSucceeded(handle, $"load YooAsset asset '{key}'");
                    // 等待结束后再检查取消：取消可能恰好发生在加载完成之后，此时不应把资产交给调用方。
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    // 用泛型取资产：类型不匹配时返回 null，由下面显式报错，而不是让调用方拿到 null 引用。
                    var asset = handle.GetAssetObject<T>();
                    if (asset == null)
                        throw new InvalidOperationException($"YooAsset asset '{key}' is not a {typeof(T).Name}.");

                    return new ResourceAssetLease<T>(asset, releaseHandle);
                }
                // 任何失败都要释放句柄，否则失败的加载会永久占用一份引用计数。
                catch
                {
                    releaseHandle();
                    throw;
                }
            }
            finally
            {
                // 无论成功失败都要结束登记，否则关停会一直等这个操作。
                operation.TrySetResult(true);
            }
        }

        /// <summary>
        /// 实例化预制体并返回租约。
        /// </summary>
        /// <param name="key">预制体地址。</param>
        /// <param name="parent">父节点，null 表示场景根。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>实例租约，释放时销毁实例并归还句柄。</returns>
        /// <exception cref="InvalidOperationException">实例化结果为空或操作失败时抛出。</exception>
        /// <remarks>
        /// 这里同时持有「资产句柄」与「实例化操作」两样东西：
        /// 实例的生命周期由资产句柄保证，句柄不释放，底层预制体就不会被卸载。
        /// 取消后仍可能产出一个实例（操作已完成但等待被中断），因此 catch 里必须把它销毁，
        /// 否则会在场景里留下一个「没人管」的 GameObject。
        /// </remarks>
        public async Task<ResourceAssetLease<GameObject>> InstantiateAsync(
            string key,
            Transform? parent,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = BeginOperation();
            try
            {
                var package = GetInitializedPackage();
                // 三个变量在 try 外声明，catch 里需要它们做清理。
                AssetHandle? assetHandle = null;
                GameObject? instance = null;
                InstantiateOperation? yooOperation = null;
                try
                {
                    // 先加载资产句柄，再由句柄发起实例化：这样实例与资产共享同一个引用计数。
                    assetHandle = package.LoadAssetAsync<GameObject>(key);
                    // inWorldSpace: false —— 保持预制体自身的本地变换，避免 UI 挂到 Canvas 后位置被重置。
                    yooOperation = assetHandle.InstantiateAsync(new InstantiateOptions(true, parent, inWorldSpace: false));
                    await AwaitOperationAsync(ToTask(yooOperation), cancellationToken);
                    instance = yooOperation.Result;
                    // 操作状态校验：YooAsset 失败时 Result 可能是 null，先校验能给出更准确的错误。
                    EnsureSucceeded(yooOperation, $"instantiate YooAsset asset '{key}'");
                    if (instance == null)
                        throw new InvalidOperationException($"YooAsset did not instantiate a GameObject for '{key}'.");
                    // 实例化完成后再检查取消：此时实例已经创建，若已取消应交由 catch 销毁。
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    var handle = assetHandle;
                    var result = instance;
                    var released = 0;
                    // 释放顺序：先销毁实例，再归还句柄。反过来会让预制体在实例仍存在时被卸载。
                    return new ResourceAssetLease<GameObject>(result, () =>
                    {
                        if (Interlocked.Exchange(ref released, 1) != 0)
                            return;
                        try
                        {
                            // result 可能已被外部销毁（Unity 的伪 null），判空避免对已销毁对象再 Destroy。
                            if (result != null)
                                Object.Destroy(result);
                        }
                        finally
                        {
                            handle.Release();
                        }
                    });
                }
                catch
                {
                    // 取消可能发生在操作已完成、Result 尚未返回的窗口。
                    // 取消可能发生在「操作已完成、Result 尚未返回」的窗口，这里主动取消只是尽力而为。
                    yooOperation?.Cancel();
                    // 两种来源都要检查：局部变量可能还没赋值，但操作结果已经有了。
                    var completedInstance = instance ?? yooOperation?.Result;
                    if (completedInstance != null)
                        Object.Destroy(completedInstance);
                    // 资产句柄必须归还，即使实例化失败。
                    assetHandle?.Release();
                    throw;
                }
            }
            finally
            {
                operation.TrySetResult(true);
            }
        }

        /// <summary>
        /// 加载场景并返回租约。
        /// </summary>
        /// <param name="key">场景地址。</param>
        /// <param name="mode">加载模式。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>场景租约，卸载回调负责卸载并释放句柄。</returns>
        /// <exception cref="InvalidOperationException">场景无效或加载失败时抛出。</exception>
        /// <remarks>
        /// 场景加载失败的处理比其他资源复杂：若加载尚未结束，不能立刻释放句柄，
        /// 否则 YooAsset 会在迟到完成时访问已释放对象。因此这里准备了「等加载结束再清理」的路径，
        /// 并把清理任务登记到操作表，保证关停时会等它完成。
        /// </remarks>
        public async Task<ResourceSceneLease> LoadSceneAsync(
            string key,
            LoadSceneMode mode,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var operation = BeginOperation();
            try
            {
                var package = GetInitializedPackage();
                SceneHandle? handle = null;
                Task? loadTask = null;
                try
                {
                    // allowSceneActivation: true —— 加载完成即激活，语义与 Addressables 侧保持一致。
                    handle = package.LoadSceneAsync(key, mode, allowSceneActivation: true);
                    loadTask = WaitForHandleAsync(handle);
                    await AwaitOperationAsync(loadTask, cancellationToken);
                    EnsureSucceeded(handle, $"load YooAsset scene '{key}'");
                    cancellationToken.ThrowIfCancellationRequested();
                    ThrowIfDisposed();

                    // 无效场景通常意味着加载被取消或底层失败，但状态仍是 Succeeded，必须显式判断。
                    var scene = handle.SceneObject;
                    if (!scene.IsValid())
                        throw new InvalidOperationException($"YooAsset produced an invalid scene for '{key}'.");

                    var sceneHandle = handle;
                    var unloadStarted = 0;
                    // 卸载用 Interlocked 保证只启动一次：句柄 Dispose 与服务关闭都可能触发。
                    return new ResourceSceneLease(scene, async () =>
                    {
                        if (Interlocked.Exchange(ref unloadStarted, 1) == 0)
                            await UnloadSceneAsync(sceneHandle, scene, key);
                    });
                }
                catch (Exception loadException)
                {
                    // 句柄已创建就必须清理，否则会泄漏一份场景引用。
                    if (handle != null)
                    {
                        // 加载未结束时保留句柄，等迟到场景真正加载完再卸载。
                        // 未完成时才需要等；已完成则直接走同步清理。
                        var waitForLoad = loadTask != null && loadTask.IsCompleted == false;
                        var cleanup = waitForLoad
                            ? CleanupSceneAfterLoadCompletionAsync(handle, loadTask!, key)
                            : CleanupSceneAfterLoadFailureAsync(handle, key);
                        TrackOperation(cleanup);

                        // 已取消时不等待清理：调用方要的是尽快退出。清理任务已登记，关停时会兜底等待。
                        if (cancellationToken.IsCancellationRequested == false)
                        {
                            try
                            {
                                // 未取消时等待清理完成，把清理失败与加载失败一起报告，保留两条线索。
                                await cleanup;
                            }
                            catch (Exception cleanupException)
                            {
                                throw new AggregateException(
                                    $"Failed to clean up YooAsset scene '{key}' after loading failed.",
                                    loadException,
                                    cleanupException);
                            }
                        }
                    }
                    throw;
                }
            }
            finally
            {
                operation.TrySetResult(true);
            }
        }

        /// <summary>释放 Provider。所有调用方共享同一个释放任务，后调用者不会提前拿到成功。</summary>
        /// <returns>代表释放完成的 <c>ValueTask</c>。</returns>
        // 所有并发关停调用共享同一个完成 Task，后调用者不会提前返回成功。
        public ValueTask DisposeAsync() => new(_disposeTask.Value);

        /// <summary>
        /// 释放核心：置标志 → 取消生命周期令牌 → 排空在途操作 → 释放包引用。
        /// </summary>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 先取消令牌再排空，顺序很关键：取消能让卡在网络请求上的操作尽快返回，
        /// 排空才可能真正收敛。若先排空，可能等上几分钟。
        /// 所有异常都先收集再统一抛出，保证释放流程不会因为单步失败而中断。
        /// </remarks>
        private async Task DisposeCoreAsync()
        {
            Volatile.Write(ref _disposed, 1);
            var errors = new List<Exception>();
            try
            {
                // 取消所有等待中的操作，让它们尽快退出。
                _lifetimeCts.Cancel();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 与初始化互斥：保证「初始化中途被释放」也不会出现引用计数错乱。
            await _lifecycleGate.WaitAsync();
            try
            {
                try
                {
                    // 排空在途操作：它们可能还在使用包。
                    await DrainOperationsAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                try
                {
                    // 最后才归还包引用：此时已确认没有操作在使用它。
                    await ReleasePackageAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
                _updateOperationGate.Dispose();
            }
            finally
            {
                _lifecycleGate.Release();
                _lifetimeCts.Dispose();
            }

            // 单个异常原样抛出，多个异常打包，便于调用方按需要处理。
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException($"Failed to dispose YooAsset package '{_packageName}'.", errors);
        }

        /// <summary>
        /// 开始一次操作登记，返回完成信号。
        /// </summary>
        /// <returns>完成信号，调用方在 finally 里 TrySetResult 表示结束。</returns>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        /// <remarks>
        /// 「检查释放标志」与「加入集合」必须在同一把锁内完成，否则会出现
        /// 「刚检查完未释放、Dispose 已排空集合、然后才加入」的漏网操作。
        /// </remarks>
        private TaskCompletionSource<bool> BeginOperation()
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_cleanupGate)
            {
                // 与 Dispose 的置位/排空竞争同一把锁，决定操作是否属于关停前。
                if (Volatile.Read(ref _disposed) != 0)
                    throw new ObjectDisposedException(nameof(YooAssetResourceProvider));
                // 登记的是 completion.Task 而不是操作本身，保证登记与结束是同一时刻。
                _operations.Add(completion.Task);
            }
            // 第二次登记是为了在任务失败时收集异常（见 TrackOperation）。
            TrackOperation(completion.Task);
            return completion;
        }

        /// <summary>
        /// 跟踪一个后台任务：失败时记录异常并写日志，结束后从集合移除。
        /// </summary>
        /// <param name="operation">要跟踪的任务。</param>
        /// <returns>无返回值。</returns>
        /// <remarks>
        /// 这类任务（例如迟到的场景清理）没有调用方可以接收异常，
        /// 若不在这里记录，异常会被静默吞掉，表现为「有时候资源泄漏但没有任何日志」。
        /// </remarks>
        private void TrackOperation(Task operation)
        {
            lock (_cleanupGate)
                _operations.Add(operation);

            _ = operation.ContinueWith(completed =>
            {
                // 记录到 _operationErrors，由 DrainOperationsAsync 统一抛出，让释放流程能反映清理失败。
                if (completed.IsFaulted)
                {
                    lock (_cleanupGate)
                        _operationErrors.Add(completed.Exception!);
                    UnityEngine.Debug.LogException(completed.Exception);
                }
                // 移除放在最后：保证异常记录与移除是同一个临界区，不会出现「已移除但异常没记上」。
                lock (_cleanupGate)
                    _operations.Remove(operation);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>
        /// 排空所有在途操作。
        /// </summary>
        /// <returns>完成的任务。</returns>
        /// <exception cref="AggregateException">存在操作失败时抛出。</exception>
        /// <remarks>
        /// 与 Addressables 侧一样用循环：等待期间可能有新任务被登记（例如场景加载的迟到清理），
        /// 必须一直等到集合真正为空。
        /// 收集到的异常在排空完成后统一抛出，避免中断后续清理。
        /// </remarks>
        private async Task DrainOperationsAsync()
        {
            while (true)
            {
                Task[] pending;
                // 快照后锁外等待，避免持锁 await。
                lock (_cleanupGate)
                    pending = _operations.ToArray();
                // 集合为空是唯一的正常退出条件。
                if (pending.Length == 0)
                    break;

                try
                {
                    // 吞掉异常：失败信息已由 TrackOperation 记录到 _operationErrors。
                    await Task.WhenAll(pending);
                }
                catch
                {
                }
            }

            // 取出并清空错误列表：清空是为了让本方法可重入（例如释放流程被调用两次）。
            Exception[] errors;
            lock (_cleanupGate)
            {
                errors = _operationErrors.ToArray();
                _operationErrors.Clear();
            }
            // 有失败就报告，让调用方知道清理没有完全成功（可能残留句柄或场景）。
            if (errors.Length > 0)
                throw new AggregateException($"Failed to clean up YooAsset operations in package '{_packageName}'.", errors);
        }

        /// <summary>
        /// 等场景加载结束，再执行清理。
        /// </summary>
        /// <param name="handle">场景句柄。</param>
        /// <param name="loadTask">场景加载任务。</param>
        /// <param name="key">场景地址，用于错误消息。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 不能提前释放句柄：YooAsset 的加载操作在完成时会写入句柄，提前释放会导致访问已释放对象。
        /// 也不能 <c>ConfigureAwait(false)</c>：后续卸载是 Unity API，必须回到主线程。
        /// </remarks>
        private static async Task CleanupSceneAfterLoadCompletionAsync(SceneHandle handle, Task loadTask, string key)
        {
            try
            {
                // 不能 ConfigureAwait(false)，后续卸载必须回到 Unity 主线程。
                // 加载失败也要继续清理：失败的加载同样可能已经把场景加进内存。
                await loadTask;
            }
            catch
            {
            }
            await CleanupSceneAfterLoadFailureAsync(handle, key);
        }

        /// <summary>
        /// 取得已初始化的包。
        /// </summary>
        /// <returns>可用的包。</returns>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        /// <exception cref="InvalidOperationException">尚未初始化时抛出。</exception>
        private ResourcePackage GetInitializedPackage()
        {
            ThrowIfDisposed();
            var package = _package;
            if (package == null || !package.PackageValid)
                throw new InvalidOperationException($"YooAsset package '{_packageName}' is not initialized.");
            return package;
        }

        /// <summary>已释放则抛 <see cref="ObjectDisposedException"/>。</summary>
        /// <exception cref="ObjectDisposedException">已释放时抛出。</exception>
        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(YooAssetResourceProvider));
        }

        /// <summary>
        /// 归还包引用，引用计数归零时由全局运行时销毁包。
        /// </summary>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 用 <see cref="Interlocked.Exchange(ref int, int)"/> 保证「Acquire 一次只 Release 一次」：
        /// 重复 Release 会让全局引用计数提前归零，销毁正在被别人使用的包。
        /// </remarks>
        private async Task ReleasePackageAsync()
        {
            // 从未获取过（或已归还）：只清空本地字段，不做全局操作。
            if (Interlocked.Exchange(ref _packageAcquired, 0) == 0)
            {
                _package = null;
                return;
            }

            try
            {
                // 全局运行时会判断引用计数，必要时真正销毁包。
                await YooAssetRuntime.ReleasePackageAsync(_packageName);
            }
            finally
            {
                _package = null;
            }
        }

        /// <summary>
        /// 等待操作完成，同时支持取消。
        /// </summary>
        /// <param name="operationTask">操作任务。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 取消只退出等待，操作仍在继续；因此取消分支必须挂一个观察者，
        /// 否则操作最终失败时产生的未观察异常会污染日志（甚至在某些运行时上被当成未处理异常）。
        /// </remarks>
        private static async Task AwaitOperationAsync(
            Task operationTask,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 只在「确实是本令牌取消」时才拦截，其它取消异常继续向上抛。
                await AsyncUtility.WithCancellation(operationTask, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 调用方取消只退出等待，迟到失败仍由 Observe 观察。
                // 挂观察者，确保迟到失败不会变成未观察异常。
                _ = ObserveOperationAsync(operationTask);
                // 重新抛出取消，保持调用方看到的语义一致。
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        /// <summary>观察任务并吞掉异常。用于「已经没人等待」的后台操作。</summary>
        /// <param name="operationTask">要观察的任务。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks><c>ConfigureAwait(false)</c>：不需要回到主线程，避免在主线程阻塞时形成死锁。</remarks>
        private static async Task ObserveOperationAsync(Task operationTask)
        {
            try
            {
                await operationTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 把 YooAsset 的 <see cref="AsyncOperationBase"/> 转成 <see cref="Task"/>。
        /// </summary>
        /// <param name="operation">YooAsset 操作。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 已完成时直接返回 <see cref="Task.CompletedTask"/>，避免无谓的分配与一次线程跳转。
        /// 未完成时挂 Completed 回调：YooAsset 的操作在主线程推进，回调因此也在主线程触发，
        /// 续体会自然回到主线程，符合后续 Unity API 调用的要求。
        /// </remarks>
        private static Task ToTask(AsyncOperationBase operation)
        {
            // 已经完成：不需要再注册回调。
            if (operation.IsDone)
                return Task.CompletedTask;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            operation.Completed += _ => completion.TrySetResult(true);
            return completion.Task;
        }

        /// <summary>把 YooAsset 句柄当作可等待对象等待其完成。</summary>
        /// <param name="handle">资源或场景句柄。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>抽成方法只是为了让调用处能显式表达「我要等的是句柄而不是操作」。</remarks>
        private static async Task WaitForHandleAsync(HandleBase handle)
        {
            await handle;
        }

        /// <summary>
        /// YooAsset 的全局包表与系统初始化状态。
        /// </summary>
        /// <remarks>
        /// 之所以要有这一层：YooAsset 的 <c>YooAssets.Initialize()</c> 与 <c>ResourcePackage</c> 都是进程级全局资源，
        /// 但框架里可能同时存在多个 Provider（例如 AB 测试的两套包）。
        /// 直接把「获取/创建/销毁」散落在 Provider 里，必然会出现引用计数错乱、
        /// 或者某个 Provider 释放时把别人正在用的包销毁掉。
        /// 因此这里统一做引用计数，并保证「销毁中的包」不会被新的调用方重新收养。
        ///
        /// 线程模型：<c>Gate</c> 只保护字典与计数，临界区内绝不允许 await（否则会长时间持锁阻塞主线程）。
        /// </remarks>
        private sealed class YooAssetRuntime
        {
            // 只保护包表与引用计数，任何 await 都不允许放在这把锁内。
            // 只保护包表与引用计数，任何 await 都不允许放在这把锁内。
            private static readonly object Gate = new();
            /// <summary>包名 → 包登记。全局唯一，跨 Provider 共享。</summary>
            private static readonly Dictionary<string, PackageEntry> Packages = new(StringComparer.Ordinal);
            /// <summary>YooAssets 系统本身的引用计数。归零时才 Destroy，避免影响其他使用者。</summary>
            private static int _systemReferences;
            /// <summary>系统是否由本框架初始化。只有自己初始化的才允许自己销毁。</summary>
            private static bool _ownsSystem;

            /// <summary>
            /// 子系统注册阶段重置静态状态。
            /// </summary>
            /// <remarks>
            /// 必须挂在 <c>SubsystemRegistration</c>：编辑器关闭「Enter Play Mode Options 的域重载」时，
            /// 静态字段会保留上一次运行的值，导致新一次运行以为包还在、从而跳过初始化，
            /// 表现为「第二次进 Play 模式资源全部加载失败」。
            /// </remarks>
            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
            private static void Reset()
            {
                // 整体清空：此时不可能有正在进行的操作，直接重置即可。
                lock (Gate)
                {
                    Packages.Clear();
                    _systemReferences = 0;
                    _ownsSystem = false;
                }
            }

            /// <summary>
            /// 获取（必要时创建）一个包，并使其引用计数 +1。
            /// </summary>
            /// <param name="packageName">包名。</param>
            /// <param name="cancellationToken">取消令牌。</param>
            /// <returns>可用的包实例。</returns>
            /// <remarks>
            /// 若目标包正在销毁中，这里会等待销毁完成再重试获取，而不是直接返回一个即将失效的实例。
            /// 这是并发「释放旧 Provider + 创建新 Provider」时的关键保护。
            /// </remarks>
            public static async Task<ResourcePackage> AcquirePackageAsync(
                string packageName,
                CancellationToken cancellationToken)
            {
                // 循环：遇到「正在销毁」的包就等它销毁完再重试，直到拿到可用实例。
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Task? destruction;
                    lock (Gate)
                    {
                        // 包已登记。
                        if (Packages.TryGetValue(packageName, out var entry))
                        {
                            // 正在销毁：记下销毁任务，跳出锁后等待。
                            if (entry.Destruction != null)
                            {
                                destruction = entry.Destruction;
                            }
                            else
                            {
                                // 引用计数 +1 并直接复用，这是最常见的热路径。
                                entry.References++;
                                return entry.Package;
                            }
                        }
                        // 首次使用该包名：先确保 YooAssets 系统本身已初始化。
                        else
                        {
                            var acquiredSystem = false;
                            try
                            {
                                // 系统未初始化则初始化，并记住「是我们初始化的」，以便最后一个使用者负责销毁。
                                if (!YooAssets.IsInitialized)
                                {
                                    YooAssets.Initialize();
                                    _ownsSystem = true;
                                    _systemReferences = 1;
                                }
                                else
                                {
                                    _systemReferences++;
                                }
                                acquiredSystem = true;

                                ResourcePackage package;
                                // 已存在同名的包（可能由项目其他系统创建）：复用而不是重复创建，
                                // 否则 YooAssets 会抛「包名重复」或者出现两个包争抢同一目录。
                                var ownsPackage = !YooAssets.TryGetPackage(packageName, out package);
                                if (ownsPackage)
                                    package = YooAssets.CreatePackage(packageName);
                                // 登记所有权：只有自己创建的包才在释放时销毁。
                                Packages.Add(packageName, new PackageEntry(package, ownsPackage));
                                return package;
                            }
                            catch
                            {
                                // 创建过程中失败：必须把刚加的系统引用还回去，否则 YooAssets 永远不会被销毁。
                                if (acquiredSystem)
                                    ReleaseSystemReference();
                                throw;
                            }
                        }
                    }

                    // 销毁中的包不能被新调用方重新收养，等待它结束后再重试获取。
                    // 等待销毁完成，然后重新进入循环尝试获取。
                    await AsyncUtility.WithCancellation(destruction!, cancellationToken);
                }
            }

            /// <summary>
            /// 共享初始化：同一个包的多个调用方共用一次官方初始化。
            /// </summary>
            /// <param name="packageName">包名。</param>
            /// <param name="initialize">真正的初始化逻辑，只会被执行一次。</param>
            /// <param name="cancellationToken">取消令牌，仅影响本次等待。</param>
            /// <returns>初始化完成的任务。</returns>
            /// <remarks>
            /// 这是「取消语义正确」的关键：<paramref name="initialize"/> 传给官方时不带取消令牌，
            /// 而等待方用 <see cref="AsyncUtility.WithCancellation"/> 独立取消。
            /// 于是「某个调用方取消」与「官方初始化被中断」彻底解耦——
            /// 前者只是不再等，后者永远不会发生。
            /// </remarks>
            public static async Task InitializePackageAsync(
                string packageName,
                Func<Task> initialize,
                CancellationToken cancellationToken)
            {
                Lazy<Task> initialization;
                lock (Gate)
                {
                    // 包不存在或正在销毁时不能初始化：说明获取阶段与初始化阶段之间状态变了。
                    if (!Packages.TryGetValue(packageName, out var entry) || entry.Destruction != null)
                        throw new InvalidOperationException($"YooAsset package '{packageName}' is not available for initialization.");
                    // 同包共享一个初始化 Task，取消某个等待者不会取消官方初始化。
                    // Lazy 而不是手动判空 + 赋值：保证并发首访问时工厂只执行一次。
                    initialization = entry.Initialization ??= new Lazy<Task>(
                        () => InitializeEntryAsync(entry, initialize),
                        LazyThreadSafetyMode.ExecutionAndPublication);
                }

                // 取消只影响等待，不影响已启动的初始化。
                await AsyncUtility.WithCancellation(initialization.Value, cancellationToken);
            }

            /// <summary>
            /// 归还包引用；计数归零时销毁包。
            /// </summary>
            /// <param name="packageName">包名。</param>
            /// <returns>完成的任务。</returns>
            /// <remarks>
            /// 销毁任务被登记在 <see cref="PackageEntry.Destruction"/> 上并先于实际销毁发布：
            /// 否则在「计数归零」与「销毁开始」之间的窗口里，新的获取方会把包当成可用实例拿走，
            /// 随后它就被销毁了——这正是最难复现的那类偶现崩溃。
            /// </remarks>
            public static async Task ReleasePackageAsync(string packageName)
            {
                Task destruction;
                lock (Gate)
                {
                    // 包不在表里：说明已被完全销毁，重复释放是无害的。
                    if (!Packages.TryGetValue(packageName, out var entry))
                        return;
                    // 已经在销毁中：复用同一个任务，避免重复销毁。
                    if (entry.Destruction != null)
                    {
                        destruction = entry.Destruction;
                    }
                    else
                    {
                        // 还有别的使用者，只减计数。
                        entry.References--;
                        if (entry.References > 0)
                            return;

                        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        // 先发布销毁 Task，防止销毁开始前有新的获取方插入。
                        // 先发布销毁任务再启动实际销毁：让后续获取方看到「正在销毁」并等待。
                        entry.Destruction = completion.Task;
                        _ = DestroyEntryAsync(entry, completion);
                        destruction = completion.Task;
                    }
                }

                // 等待销毁完成，把失败传给调用方。
                await destruction;
            }

            /// <summary>初始化入口。抽成方法是为了让 <see cref="Lazy{T}"/> 能捕获它。</summary>
            /// <param name="entry">包登记。</param>
            /// <param name="initialize">初始化逻辑。</param>
            /// <returns>完成的任务。</returns>
            private static async Task InitializeEntryAsync(PackageEntry entry, Func<Task> initialize)
            {
                await initialize();
            }

            /// <summary>
            /// 销毁一个包：等初始化结束 → DestroyPackageAsync → 从 YooAssets 移除 → 清表 → 归还系统引用。
            /// </summary>
            /// <param name="entry">包登记。</param>
            /// <param name="completion">销毁完成信号。</param>
            /// <returns>完成的任务。</returns>
            /// <remarks>
            /// 失败时保留登记（不 TrySetResult 而是 SetException）：
            /// 包可能仍注册在 YooAssets 里，若此时把它从表里删掉，就再也没有任何东西能追踪到它，
            /// 会导致「包泄漏且系统引用计数永远不归零」。
            /// </remarks>
            private static async Task DestroyEntryAsync(PackageEntry entry, TaskCompletionSource<bool> completion)
            {
                Exception? error = null;
                try
                {
                    // 初始化还没结束就销毁会让 YooAsset 处于半初始化状态，必须等它自然结束。
                    if (entry.Initialization != null)
                    {
                        try
                        {
                            // 官方包仍在初始化时不能销毁，先等它自然结束。
                            // 官方包仍在初始化时不能销毁，先等它自然结束。
                            await entry.Initialization.Value;
                        }
                        catch
                        {
                        }
                    }

                    // 只销毁自己创建的包；别人的包只从我们的表里移除，不碰它的内容。
                    if (entry.OwnsPackage && YooAssets.IsInitialized && YooAssets.ContainsPackage(entry.Package.PackageName))
                    {
                        // 从未初始化过的包不能 Destroy（YooAsset 会抛），直接移除即可。
                        if (entry.Package.InitializeStatus != EOperationStatus.None)
                        {
                            var destroy = entry.Package.DestroyPackageAsync();
                            await destroy;
                            EnsureSucceeded(destroy, $"destroy YooAsset package '{entry.Package.PackageName}'");
                        }
                        // 从 YooAssets 全局表里移除，否则同名包无法再次创建。
                        if (YooAssets.ContainsPackage(entry.Package.PackageName))
                            YooAssets.RemovePackage(entry.Package.PackageName);
                    }
                }
                catch (Exception exception)
                {
                    error = exception;
                }

                // 只有销毁完全成功才清理登记与系统引用；失败则保留，等待人工介入或下次重试。
                if (error == null)
                {
                    try
                    {
                        // 双重确认：只移除仍是自己的那一条登记，避免误删同包名的新登记。
                        lock (Gate)
                        {
                            if (Packages.TryGetValue(entry.Package.PackageName, out var current) &&
                                ReferenceEquals(current, entry))
                            {
                                Packages.Remove(entry.Package.PackageName);
                            }
                            // 归还系统引用：最后一个包销毁后 YooAssets 本身也会被销毁。
                            ReleaseSystemReference();
                        }
                    }
                    catch (Exception exception)
                    {
                        error = exception;
                    }
                }

                // 销毁失败时保留登记，避免包仍注册在 YooAssets 中却失去引用跟踪。
                // 销毁失败时保留登记，避免包仍注册在 YooAsset 中却失去引用跟踪。
                if (error == null)
                    completion.TrySetResult(true);
                else
                    completion.TrySetException(error);
            }

            /// <summary>归还一份 YooAssets 系统引用，归零且由我们初始化时销毁系统。</summary>
            /// <returns>无返回值。</returns>
            /// <remarks>
            /// 必须判断 <c>_ownsSystem</c>：若系统在框架启动前就由项目其他代码初始化，
            /// 销毁它会让那些代码直接崩溃。
            /// </remarks>
            private static void ReleaseSystemReference()
            {
                // 计数已是 0：说明调用方多减了一次，直接返回避免负数。
                if (_systemReferences <= 0)
                    return;
                _systemReferences--;
                // 还有使用者，继续持有。
                if (_systemReferences != 0)
                    return;

                var ownsSystem = _ownsSystem;
                _ownsSystem = false;
                // 只有自己初始化的系统才销毁，避免影响外部使用者。
                if (ownsSystem && YooAssets.IsInitialized)
                    YooAssets.Destroy();
            }
        }

        /// <summary>包登记。字段全部指向同一个包的运行期状态。</summary>
        private sealed class PackageEntry
        {
            /// <summary>构造登记。</summary>
            /// <param name="package">包实例。</param>
            /// <param name="ownsPackage">是否由本框架创建（决定释放时是否销毁）。</param>
            public PackageEntry(ResourcePackage package, bool ownsPackage)
            {
                Package = package;
                OwnsPackage = ownsPackage;
            }

            /// <summary>包实例。</summary>
            public ResourcePackage Package { get; }
            /// <summary>是否由本框架创建并拥有。</summary>
            public bool OwnsPackage { get; }
            /// <summary>共享初始化任务。首次初始化时赋值，之后复用。</summary>
            public Lazy<Task>? Initialization { get; set; }
            /// <summary>销毁任务。非 null 表示该包正在销毁，新的获取方必须等待。</summary>
            public Task? Destruction { get; set; }
            /// <summary>引用计数。创建即为 1，表示创建者自己持有的那一份。</summary>
            public int References { get; set; } = 1;
        }

        /// <summary>
        /// 在加载已失败的情况下清理场景：能卸载就卸载，不能卸载就只释放句柄。
        /// </summary>
        /// <param name="handle">场景句柄。</param>
        /// <param name="key">场景地址。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 场景可能只是「加载失败但部分对象已进内存」，也可能根本没加载起来。
        /// 前者必须卸载，后者只需释放句柄，否则会对一个无效场景调用卸载而抛异常。
        /// </remarks>
        private static async Task CleanupSceneAfterLoadFailureAsync(SceneHandle handle, string key)
        {
            // 句柄已失效，无事可做。
            if (!handle.IsValid)
                return;
            var scene = handle.SceneObject;
            // 场景已加载：走完整的卸载流程（会同时释放句柄）。
            if (scene.IsValid() && scene.isLoaded)
            {
                await UnloadSceneAsync(handle, scene, key);
                return;
            }
            // 场景未加载成功：只归还句柄即可。
            handle.Release();
        }

        /// <summary>
        /// 卸载场景并释放句柄。
        /// </summary>
        /// <param name="handle">场景句柄。</param>
        /// <param name="scene">场景对象。</param>
        /// <param name="key">场景地址，用于错误消息。</param>
        /// <returns>完成的任务。</returns>
        /// <remarks>
        /// 先判 <c>Scene.isLoaded</c>：场景可能已被业务方手动卸载（例如切场景），
        /// 此时再调用卸载会抛「场景无效」，把一次正常的清理变成错误。
        /// </remarks>
        private static async Task UnloadSceneAsync(SceneHandle handle, Scene scene, string key)
        {
            // 句柄已释放：重复清理是无害的空操作。
            if (!handle.IsValid)
                return;
            // 场景无效或已卸载：只需归还句柄。
            if (!scene.IsValid() || !scene.isLoaded)
            {
                handle.Release();
                return;
            }

            // 发起卸载并等待完成。
            var unload = handle.UnloadSceneAsync();
            await unload;
            try
            {
                // 状态校验放在卸载之后：YooAsset 的卸载失败会体现在操作状态上。
                EnsureSucceeded(unload, $"unload YooAsset scene '{key}'");
            }
            catch
            {
                // 卸载失败也要释放句柄，否则场景引用永远无法归还。
                if (handle.IsValid)
                    handle.Release();
                throw;
            }
            if (handle.IsValid)
                handle.Release();
        }

        /// <summary>校验 YooAsset 操作是否成功。</summary>
        /// <param name="operation">操作。</param>
        /// <param name="action">动作描述，用于错误消息。</param>
        /// <exception cref="InvalidOperationException">状态非 Succeeded 时抛出，带底层错误。</exception>
        /// <remarks>YooAsset 的失败不抛异常，只置状态，因此每个关键操作后都必须调用本方法。</remarks>
        private static void EnsureSucceeded(AsyncOperationBase operation, string action)
        {
            if (operation.Status != EOperationStatus.Succeeded)
                throw new InvalidOperationException($"Failed to {action}: {operation.Error}");
        }

        /// <summary>校验 YooAsset 句柄是否加载成功。</summary>
        /// <param name="handle">资源/场景句柄。</param>
        /// <param name="action">动作描述。</param>
        /// <exception cref="InvalidOperationException">状态非 Succeeded 时抛出，带底层错误。</exception>
        /// <remarks>重载是为了同时支持操作（<c>AsyncOperationBase</c>）与句柄（<c>HandleBase</c>）两类对象。</remarks>
        private static void EnsureSucceeded(HandleBase handle, string action)
        {
            if (handle.Status != EOperationStatus.Succeeded)
                throw new InvalidOperationException($"Failed to {action}: {handle.Error}");
        }
    }
}
