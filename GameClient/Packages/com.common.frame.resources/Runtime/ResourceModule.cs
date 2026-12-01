#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Resources
{
    /// <summary>
    /// 资源模块。把资源服务与热更服务注册进内核容器，并在内核生命周期里驱动它们的初始化与释放。
    /// </summary>
    /// <remarks>
    /// 之所以做成模块而不是静态单例，是为了让「初始化顺序」由内核的拓扑排序统一管理：
    /// 资源服务必须在 UI 模块之前就绪，但它自己不关心这一点，交给声明式的 <see cref="InitializeOrder"/> 表达。
    /// <c>Preserve</c> 特性防止 IL2CPP 在裁剪时把只被反射引用的模块类型裁掉。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class ResourceModule : ModuleBase
    {
        /// <summary>资源服务实例。在 <see cref="ConfigureServices"/> 里创建，字段本身让 <see cref="InitializeAsync"/> 能复用同一实例。</summary>
        private ResourceService? _service;
        /// <summary>热更服务实例。依赖资源服务，因此必须在其之后创建。</summary>
        private ResourceUpdateService? _updateService;
        /// <summary>模块 Id，用于日志与依赖声明。全局唯一，改动会影响其他模块对它的引用。</summary>
        public override string Id => "Frame.Resources";
        /// <summary>
        /// 初始化顺序号。取 0 表示尽可能早：资源是所有上层模块（UI、音频、配置表）的前置依赖。
        /// </summary>
        /// <remarks>
        /// 顺序号只在拓扑排序无法确定先后时作为平局裁决，真正的强依赖仍应通过模块依赖声明表达。
        /// </remarks>
        public override int InitializeOrder => 0;

        /// <summary>
        /// 注册服务。此阶段只允许「建对象 + 注册」，不允许真正加载资源。
        /// </summary>
        /// <param name="services">内核服务注册表。</param>
        /// <remarks>
        /// 内核会把所有模块的注册阶段跑完再统一进入初始化，因此这里创建的对象在注册时可能还解析不到
        /// 别的模块的服务，只能注册、不能使用。
        /// </remarks>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 配置为 null 是合法状态（项目还没配），此时注册表会按「已编译进来的后端」自动挑选默认实现。
            var config = ResourceProviderConfig.Load();
            // 创建 Provider 是纯托管操作，不触碰 Unity 资源系统，放在注册阶段是安全的。
            // 真正的初始化（打开 catalog、读清单）推迟到 InitializeAsync。
            var provider = ResourceProviderRegistry.CreateDefault();
            _service = new ResourceService(provider);
            _updateService = new ResourceUpdateService(_service, provider, config?.Update);
            // 同时以接口和具体类型注册：接口给业务层用，具体类型给需要统计/热更的框架内部代码用。
            services.RegisterInstance<IResourceService>(_service);
            services.RegisterFactory<ResourceService>(() => _service!);
            services.RegisterInstance<IResourceUpdateService>(_updateService);
            services.RegisterFactory<ResourceUpdateService>(() => _updateService!);
        }

        /// <summary>
        /// 初始化服务。先初始化资源服务再初始化热更服务——热更的 Restore 阶段需要资源服务已经可用。
        /// </summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">取消令牌，取消会由内核触发模块回滚。</param>
        /// <returns>初始化完成的任务。</returns>
        /// <remarks>
        /// 用 null 判断而不是断言：<see cref="ConfigureServices"/> 若因异常未被调用，这里静默跳过比抛
        /// <see cref="NullReferenceException"/> 更容易定位，因为内核会把最后失败的模块 Id 报出来。
        /// </remarks>
        public override async Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            if (_service != null)
                await _service.InitializeAsync(cancellationToken);
            if (_updateService != null)
                await _updateService.InitializeAsync(cancellationToken);
        }

        /// <summary>
        /// 关闭服务。顺序与初始化严格相反：先关热更再关资源，因为热更服务在关闭时可能还要通过资源服务收尾。
        /// </summary>
        /// <param name="cancellationToken">取消令牌。这里刻意不透传给 Dispose，避免关闭流程被中途取消导致资源泄漏。</param>
        /// <returns>关闭完成的任务。</returns>
        /// <remarks>
        /// 两个字段关闭后不置空：内核保证关闭只会发生一次，且模块实例本身随后就会被丢弃。
        /// </remarks>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_updateService != null)
                await _updateService.DisposeAsync();
            if (_service != null)
                await _service.DisposeAsync();
        }
    }
}
