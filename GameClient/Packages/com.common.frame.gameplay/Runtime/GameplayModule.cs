#nullable enable

using Frame.Core;

namespace Frame.Gameplay
{
    /// <summary>
    /// 玩法模块。注册流程服务与经济服务，二者都只依赖事件总线。
    /// </summary>
    /// <remarks>
    /// <see cref="InitializeOrder"/> 为 80，位于基础设施之后、渲染与性能之前：
    /// 玩法服务是纯逻辑，不触碰 Unity 渲染对象，提前初始化可以让后续模块在启动期就读取余额或流程状态。
    /// 模块本身没有关闭逻辑 —— 两个服务都不持有原生资源，交由容器统一释放即可。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class GameplayModule : ModuleBase
    {
        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Gameplay";

        /// <summary>初始化顺序。</summary>
        public override int InitializeOrder => 80;

        /// <summary>注册玩法服务工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 两个服务都是无状态持有者（状态在各自的字典里），每次解析新建实例即可，无需单例化。
            services.RegisterFactory<IGameFlowService>(resolver => new GameFlowService(resolver.Resolve<IEventBus>()));
            services.RegisterFactory<IEconomyService>(resolver => new EconomyService(resolver.Resolve<IEventBus>()));
        }
    }
}
