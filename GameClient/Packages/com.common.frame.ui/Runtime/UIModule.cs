#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.UI
{
    [UnityEngine.Scripting.Preserve]
    public sealed class UIModule : ModuleBase
    {
        private IUIService? _service;
        private IUIBackend? _backend;

        public override string Id => "Frame.UI";
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };
        public override int InitializeOrder => 20;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IUIBackend>(resolver =>
            {
                var resources = resolver.Resolve<IResourceService>();
                var settings = UIBackendConfiguration.LoadOrDefault();
                _backend = resolver.TryResolve<IUIBackendProvider>(out var provider)
                    ? provider.Create(resources, settings)
                    : UIBackendRegistry.CreateDefault(resources, resolver);
                return _backend;
            });
            services.RegisterFactory<IUIService>(resolver => _service = new UIService(
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<IUIBackend>()));
            services.RegisterFactory<IUIWidgetService>(resolver => resolver.Resolve<IUIService>().Widgets);
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var errors = new List<Exception>();
            if (_service != null)
            {
                try
                {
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

            _service = null;
            _backend = null;
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more UI module resources failed during shutdown.", errors);
        }
    }
}
