#nullable enable

using Frame.Core;

namespace Frame.Gameplay
{
    [UnityEngine.Scripting.Preserve]
    public sealed class GameplayModule : ModuleBase
    {
        public override string Id => "Frame.Gameplay";
        public override int InitializeOrder => 80;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IGameFlowService>(resolver => new GameFlowService(resolver.Resolve<IEventBus>()));
            services.RegisterFactory<IEconomyService>(resolver => new EconomyService(resolver.Resolve<IEventBus>()));
        }
    }
}
