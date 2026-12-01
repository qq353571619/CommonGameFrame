#nullable enable

using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    [UnityEngine.Scripting.Preserve]
    public sealed class NetworkModule : ModuleBase
    {
        public override string Id => "Frame.Net";
        public override int InitializeOrder => 60;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterInstance<INetworkTransportFactory>(new LoopbackTransportFactory());
            services.RegisterInstance(new NetworkSessionOptions());
            services.RegisterFactory<NetworkSession>(resolver => new NetworkSession(
                resolver.Resolve<INetworkTransportFactory>(),
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<NetworkSessionOptions>()));
        }
    }
}
