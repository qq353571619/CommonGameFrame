#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.UI
{
    /// <summary>
    /// UI 模块：把 UI 服务接进框架的生命周期，负责注册服务与在关闭时释放它们。
    /// </summary>
    /// <remarks>
    /// 三种服务全部用「工厂」而非「实例」注册，这是刻意为之：
    /// 一来 UI 后端的创建需要拿到 <see cref="IResourceService"/>，只有到解析阶段才能取到；
    /// 二来若某个项目全程不需要 UI（例如纯服务端逻辑的测试场景），没人解析就不会创建任何对象，
    /// 也就不会有 Canvas、EventSystem 这类 Unity 对象被无端生成。
    ///
    /// 关闭时会主动释放自己创建的服务与后端，而不是只依赖服务容器统一释放：
    /// 关闭顺序受模块依赖拓扑控制，UI 先关、资源后关，才能保证 UI 在释放过程中还能安全地归还资源句柄。
    /// 两条释放路径都会走到，因此 <see cref="UIService"/> 与 <see cref="IUIBackend"/> 的释放都必须幂等。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class UIModule : ModuleBase
    {
        /// <summary>本模块创建的 UI 服务。为 null 表示从未被解析过，无需释放。</summary>
        private IUIService? _service;

        /// <summary>本模块创建的后端。与 <see cref="_service"/> 一样，为 null 表示从未创建。</summary>
        private IUIBackend? _backend;

        /// <summary>模块标识。</summary>
        public override string Id => "Frame.UI";

        /// <summary>
        /// 依赖的资源模块。
        /// </summary>
        /// <remarks>
        /// 必须声明：UI 的服务工厂里会 <c>Resolve&lt;IResourceService&gt;()</c>，
        /// 若拓扑排序没有把资源模块排在前面，第一次打开界面就会拿到「服务未注册」的异常。
        /// </remarks>
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };

        /// <summary>
        /// 初始化顺序。
        /// </summary>
        /// <remarks>
        /// 20 表示「靠前但不在最前」：UI 本身没有需要预热的重资源，
        /// 但它提供的服务会被大量业务模块在初始化阶段使用（例如弹一个启动提示），因此不能排太后。
        /// </remarks>
        public override int InitializeOrder => 20;

        /// <summary>
        /// 注册 UI 相关服务。
        /// </summary>
        /// <param name="services">服务注册表。</param>
        /// <remarks>
        /// 三个注册之间存在隐式依赖链：<see cref="IUIWidgetService"/> 依赖 <see cref="IUIService"/>，
        /// <see cref="IUIService"/> 依赖 <see cref="IUIBackend"/>。全部用「带解析上下文的工厂」注册，
        /// 让这条链在第一次解析时按需展开，而不是在这里就强制创建所有对象。
        ///
        /// 顺序也有讲究：必须先解析 <see cref="IUIBackend"/> 再构造 <see cref="UIService"/>，
        /// 因为 UIService 的构造函数需要后端，且此时后端的配置与层级已经搭建完毕。
        /// </remarks>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 后端工厂。注意这里读的是「创建那一刻」的配置：
            // 配置在运行期不会变，所以不需要监听变化；但要保证配置校验尽早发生，问题在启动时暴露。
            services.RegisterFactory<IUIBackend>(resolver =>
            {
                var resources = resolver.Resolve<IResourceService>();
                var settings = UIBackendConfiguration.LoadOrDefault();

                // 优先使用业务注册的 Provider：它可能需要在创建时做额外装配（自研后端、自定义图集管理器等）。
                // 找不到才回退到基于特性发现的注册表，让框架自带的后端零配置可用。
                _backend = resolver.TryResolve<IUIBackendProvider>(out var provider)
                    ? provider.Create(resources, settings)
                    : UIBackendRegistry.CreateDefault(resources, resolver);
                return _backend;
            });

            // UI 服务工厂。用「外部传入后端」的重载，因此服务不拥有后端所有权 ——
            // 后端由本模块的 Shutdown 统一释放，避免两处都认为自己该释放（虽然幂等，但责任应当唯一）。
            services.RegisterFactory<IUIService>(resolver => _service = new UIService(
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<IUIBackend>()));

            // 控件服务是 UI 服务的附属物，直接暴露它的实例：
            // 若在这里再 new 一个 UIWidgetService，它会持有另一个缓存，导致控件实例与面板实例无法复用。
            services.RegisterFactory<IUIWidgetService>(resolver => resolver.Resolve<IUIService>().Widgets);
        }

        /// <summary>
        /// 关闭模块：释放 UI 服务，再释放后端。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <exception cref="AggregateException">释放过程中出现多个错误。</exception>
        /// <remarks>
        /// 顺序必须是「服务先、后端后」：服务的释放过程要销毁面板与控件，这些操作需要后端仍然可用。
        /// 若先释放后端，面板销毁时会访问已失效的宿主，抛出难以归因的空引用。
        ///
        /// 两个释放都做异常收集而不是遇错即停：服务释放失败时后端仍必须被释放，
        /// 否则整棵 UI 层级会以「无主」状态留在场景里，同时被 <c>DontDestroyOnLoad</c> 保护着跨场景存活。
        /// </remarks>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 关闭阶段不可取消：走到这里说明内核已经在拆解，半途停下会留下不一致状态。
            // 这里的检查只是为了响应「调用前就已经被取消」的情况。
            cancellationToken.ThrowIfCancellationRequested();
            var errors = new List<Exception>();

            if (_service != null)
            {
                try
                {
                    // 用异步释放：组织层面要等面板的 OnCloseAsync 走完，否则可能在动画或网络请求中途被销毁。
                    await _service.DisposeAsync();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            if (_backend != null)
            {
                try
                {
                    _backend.Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            // 置空引用，避免内核重启后本模块复用上一次的已释放实例。
            _service = null;
            _backend = null;
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more UI module resources failed during shutdown.", errors);
        }
    }
}
