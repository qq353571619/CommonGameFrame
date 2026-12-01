#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 启动入口。挂在启动场景的一个 GameObject 上，负责把「模块目录资产」变成「正在运行的内核」。
    /// </summary>
    /// <remarks>
    /// 启动链路：<see cref="StartAsync"/> → 执行启动扩展合成模块清单 → 视配置尝试热更激活 →
    /// 交给 <see cref="CommonKernel.BootstrapAsync(IReadOnlyList{ModuleDescriptor}, CancellationToken)"/>。
    /// 它是唯一持有启动取消令牌的地方，销毁时会取消未完成的启动。
    /// </remarks>
    [DefaultExecutionOrder(-10000)]
    public sealed class CommonBootstrap : MonoBehaviour
    {
        /// <summary>模块目录资产，决定本项目启动哪些模块。</summary>
        [SerializeField] private ModuleCatalog catalog = null!;

        /// <summary>是否跨场景保留。关闭后切场景会销毁启动器，通常只在特殊调试场景下关。</summary>
        [SerializeField] private bool persistAcrossScenes = true;

        /// <summary>销毁时是否连带关闭内核。设为 false 可用于「启动器随场景销毁、内核继续运行」的场景。</summary>
        [SerializeField] private bool shutdownOnDestroy = true;

        /// <summary>是否启用热更流程。</summary>
        [SerializeField] private bool hotUpdateEnabled;

        /// <summary>热更代码包的逻辑名称。</summary>
        [SerializeField] private string hotUpdateCodePackageName = "HotUpdate.Code";

        /// <summary>热更失败时的处置策略。</summary>
        [SerializeField] private HotUpdateFailurePolicy hotUpdateFailurePolicy = HotUpdateFailurePolicy.FailFast;

        /// <summary>没有外部包源时，是否回退到随包内置的 StreamingAssets 包。</summary>
        [SerializeField] private bool activateBundledHotUpdate = true;

        /// <summary>启动取消源。销毁时取消，用于中断耗时启动。</summary>
        private CancellationTokenSource? _shutdown;

        /// <summary>
        /// 已合成好的模块清单。缓存下来是因为热更激活与正式启动都要用同一份，
        /// 且扩展可能读磁盘，不宜重复执行。
        /// </summary>
        private IReadOnlyList<ModuleDescriptor>? _preparedModules;

        /// <summary>热更运行时。懒创建，只有开启热更时才会存在。</summary>
        private HotUpdateRuntime? _hotUpdateRuntime;

        /// <summary>启动任务。保证 <see cref="StartAsync"/> 多次调用只执行一次。</summary>
        private Task? _startupTask;

        /// <summary>外部注入的热更包源（如 CDN、本地目录）。设置后优先于内置包源。</summary>
        public IHotUpdatePackageSource? PackageSource { get; set; }

        /// <summary>外部注入的内置包源，覆盖默认的 StreamingAssets 实现。</summary>
        public IHotUpdatePackageSource? BundledPackageSource { get; set; }

        /// <summary>外部注入的程序集加载器，默认用 HybridCLR 实现。</summary>
        public IHotUpdateAssemblyLoader? AssemblyLoader { get; set; }

        /// <summary>外部注入的热更包存储，用于持久化已激活的版本。</summary>
        public HotUpdatePackageStore? PackageStore { get; set; }

        /// <summary>热更模块注册表，热更激活成功后可用。</summary>
        public HotUpdateModuleRegistry? HotUpdateModules => _hotUpdateRuntime?.Modules;

        /// <summary>已合成的模块清单。未准备完成时访问会抛异常，避免读到空清单。</summary>
        public IReadOnlyList<ModuleDescriptor> PreparedModules
        {
            get
            {
                if (_preparedModules == null)
                    throw new InvalidOperationException("Bootstrap preparation has not completed.");
                return _preparedModules;
            }
        }

        /// <summary>替换模块目录（编辑器工具与测试用）。会清掉已缓存的清单。</summary>
        public void SetCatalog(ModuleCatalog value)
        {
            catalog = value ?? throw new ArgumentNullException(nameof(value));

            // 清单来自旧目录，必须失效。
            _preparedModules = null;
        }

        /// <summary>配置热更参数（编辑器工具与测试用）。</summary>
        public void ConfigureHotUpdate(
            bool enabled,
            string codePackageName,
            HotUpdateFailurePolicy failurePolicy,
            bool activateBundledPackage)
        {
            hotUpdateEnabled = enabled;

            // 包名会参与路径拼接，先做合法性校验，防止 .. 之类的越界路径。
            hotUpdateCodePackageName = HotUpdatePackagePaths.ValidateCodePackageName(codePackageName);
            hotUpdateFailurePolicy = failurePolicy;
            activateBundledHotUpdate = activateBundledPackage;
        }

        /// <summary>手动激活指定热更包（例如玩家在设置里切换版本后重新加载）。</summary>
        public Task<HotUpdateActivationResult> ActivateHotUpdateAsync(
            IHotUpdatePackageSource source,
            CancellationToken cancellationToken = default)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            // 未开启热更时不允许绕配置执行，避免出现「配置说关、运行时却加载了热更代码」的状态。
            if (!hotUpdateEnabled)
                throw new InvalidOperationException("Hot update is disabled in CommonBootstrap.");

            // 必须先完成准备，否则 HotUpdateRuntime 拿不到模块清单。
            if (_preparedModules == null)
                throw new InvalidOperationException("Bootstrap preparation has not completed.");
            return EnsureHotUpdateRuntime().ActivateAsync(source, cancellationToken);
        }

        private void Awake()
        {
            // 只对根对象做 DontDestroyOnLoad：子对象跟着父对象走，单独调用会打警告。
            if (persistAcrossScenes && transform.parent == null)
                DontDestroyOnLoad(gameObject);
        }

        /// <summary>Unity 生命周期入口。故意丢弃任务：异常已在内部记录，不希望抛回引擎。</summary>
        private void Start() => _ = StartAsync();

        /// <summary>启动内核。多次调用返回同一个任务（幂等）。</summary>
        public Task StartAsync() => _startupTask ??= StartCoreAsync();

        /// <summary>启动主流程。</summary>
        private async Task StartCoreAsync()
        {
            // 编辑器里忘记挂目录是最常见的配置错误，给出明确提示而不是抛 NullReference。
            if (catalog == null)
            {
                Debug.LogError("CommonBootstrap requires a ModuleCatalog asset.");
                return;
            }

            _shutdown = new CancellationTokenSource();
            try
            {
                // 合成模块清单。??= 保留已有结果，避免重复执行扩展。
                _preparedModules ??= await BootstrapPreparation.PrepareAsync(catalog, _shutdown.Token);

                if (hotUpdateEnabled)
                {
                    var runtime = EnsureHotUpdateRuntime();
                    HotUpdateActivationResult? activation;

                    // 有外部包源就用它（通常是最新版本）；否则尝试恢复上次成功激活的版本。
                    if (PackageSource != null)
                        activation = await runtime.ActivateAsync(PackageSource, _shutdown.Token);
                    else
                        activation = await runtime.ResumeAsync(_shutdown.Token);

                    // 恢复失败且允许回退时，用随包内置的版本兜底，保证游戏至少能跑起来。
                    if (activation == null && activateBundledHotUpdate)
                    {
                        activation = await runtime.ActivateAsync(
                            BundledPackageSource ?? new HotUpdateStreamingAssetsPackageSource(hotUpdateCodePackageName),
                            _shutdown.Token);
                    }

                    // 两种情况都要提前结束：
                    // 1) 热更包激活成功 —— 热更程序集里通常自带自己的启动逻辑，会自行启动内核；
                    // 2) 内核已经在运行 —— 说明热更代码已经把内核拉起来了，这里不能再启一次。
                    if (activation?.Succeeded == true || CommonKernel.Instance.State == KernelState.Running)
                        return;

                    // 走到这里说明热更没成功。若内核已被热更代码改成半启动状态，继续启动会撞状态检查，
                    // 因此提前抛出更明确的错误。
                    if (CommonKernel.Instance.State is not (KernelState.Created or KernelState.Stopped))
                        throw new InvalidOperationException($"Hot update recovery left the kernel in state '{CommonKernel.Instance.State}'.");
                }

                // 正常（或热更失败后）走标准启动。
                await CommonKernel.Instance.BootstrapAsync(_preparedModules, _shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                // 取消属于预期路径（场景卸载、运行结束），用普通日志而非错误。
                Debug.Log("Common kernel bootstrap was cancelled.");
            }
            catch (Exception exception)
            {
                // 启动失败已经由内核做过回滚，这里只负责记录。
                Debug.LogException(exception);
            }
            finally
            {
                // OnDestroy 已经先跑过（_shutdown 被置空）说明启动器是被销毁打断的，
                // 这种情况由 OnDestroy 负责关闭内核，此处不重复处理。
                if (shutdownOnDestroy && _shutdown == null)
                    await CommonKernel.Instance.ShutdownAsync();
            }
        }

        /// <summary>懒创建热更运行时。参数从 Inspector 字段与外部注入属性汇总而来。</summary>
        private HotUpdateRuntime EnsureHotUpdateRuntime()
        {
            if (_preparedModules == null)
                throw new InvalidOperationException("Bootstrap preparation has not completed.");

            return _hotUpdateRuntime ??= new HotUpdateRuntime(
                hotUpdateCodePackageName,

                // 用委托而不是直接传清单：运行时每次需要模块列表时都读最新值，避免持有过期快照。
                () => _preparedModules,
                new HotUpdateRuntimeOptions
                {
                    FailurePolicy = hotUpdateFailurePolicy,

                    // 内置包源：允许外部注入覆盖；未注入且未开启回退时为 null，运行时据此跳过本地兜底。
                    BundledPackageSource = BundledPackageSource ?? (activateBundledHotUpdate
                        ? new HotUpdateStreamingAssetsPackageSource(hotUpdateCodePackageName)
                        : null),
                    AssemblyLoader = AssemblyLoader,
                    PackageStore = PackageStore
                });
        }

        private void OnDestroy()
        {
            // 先摘下引用再取消：finally 块通过 _shutdown == null 判断「是否被销毁打断」。
            var shutdown = _shutdown;
            _shutdown = null;

            try
            {
                // 取消未完成的启动，让 await 尽快返回。
                shutdown?.Cancel();
            }
            catch (Exception exception)
            {
                // 取消回调里若有人抛异常，不能阻断后续的 Dispose 与内核关闭。
                Debug.LogException(exception);
            }
            finally
            {
                shutdown?.Dispose();
            }

            // 只有内核真正在跑或正在停时才需要关闭；Created/Stopped 状态下没有资源要回收。
            if (shutdownOnDestroy && CommonKernel.Instance.State is KernelState.Running or KernelState.Stopping)
                CommonKernel.Instance.Shutdown();
        }
    }
}
