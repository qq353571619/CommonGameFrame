#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Localization
{
    [UnityEngine.Scripting.Preserve]
    public sealed class LocalizationModule : ModuleBase
    {
        public override string Id => "Frame.Localization";
        public override int InitializeOrder => 70;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<ILocalizationService>(resolver => new LocalizationService(resolver.Resolve<IEventBus>()));
        }
    }
}
