#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine.Scripting;

namespace Frame.Config
{
    [Preserve]
    public sealed class ConfigModule : ModuleBase
    {
        private ConfigService? _service;

        public override string Id => "Frame.Config";
        public override IReadOnlyList<string> Dependencies => ModuleDependencies;
        public override int InitializeOrder => 45;

        private static readonly string[] ModuleDependencies = { "Frame.Resources" };

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<ConfigService>(CreateService);
            services.RegisterFactory<IConfigService>(resolver => resolver.Resolve<ConfigService>());
        }

        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            _service = services.Resolve<ConfigService>();
            return _service.LoadAsync(cancellationToken);
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_service == null)
                return;

            try
            {
                await _service.DisposeAsync();
            }
            finally
            {
                _service = null;
            }
        }

        private ConfigService CreateService(IServiceResolver resolver)
        {
            var catalog = ConfigCatalog.Load();
            if (catalog == null)
                throw new InvalidOperationException("ConfigCatalog was not found in a Resources directory. Create it with Common Frame > Config Catalog.");

            return _service = new ConfigService(catalog, resolver.Resolve<IResourceService>());
        }
    }
}
