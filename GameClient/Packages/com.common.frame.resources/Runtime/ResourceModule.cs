#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Resources
{
    [UnityEngine.Scripting.Preserve]
    public sealed class ResourceModule : ModuleBase
    {
        private ResourceService? _service;
        private ResourceUpdateService? _updateService;
        public override string Id => "Frame.Resources";
        public override int InitializeOrder => 0;

        public override void ConfigureServices(IServiceRegistry services)
        {
            var config = ResourceProviderConfig.Load();
            var provider = ResourceProviderRegistry.CreateDefault();
            _service = new ResourceService(provider);
            _updateService = new ResourceUpdateService(_service, provider, config?.Update);
            services.RegisterInstance<IResourceService>(_service);
            services.RegisterFactory<ResourceService>(() => _service!);
            services.RegisterInstance<IResourceUpdateService>(_updateService);
            services.RegisterFactory<ResourceUpdateService>(() => _updateService!);
        }

        public override async Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            if (_service != null)
                await _service.InitializeAsync(cancellationToken);
            if (_updateService != null)
                await _updateService.InitializeAsync(cancellationToken);
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_updateService != null)
                await _updateService.DisposeAsync();
            if (_service != null)
                await _service.DisposeAsync();
        }
    }
}
