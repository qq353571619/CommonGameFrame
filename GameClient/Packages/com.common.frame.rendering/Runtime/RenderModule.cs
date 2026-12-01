#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Rendering
{
    [UnityEngine.Scripting.Preserve]
    public sealed class RenderModule : ModuleBase
    {
        private CameraService? _cameras;
        private QualityService? _quality;

        public override string Id => "Frame.Rendering";
        public override int InitializeOrder => 90;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<ICameraService>(resolver => _cameras = new CameraService(
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<TickDispatcher>()));
            services.RegisterFactory<IQualityService>(() => _quality = new QualityService());
        }

        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _ = services.Resolve<ICameraService>();
            _ = services.Resolve<IQualityService>();
            return Task.CompletedTask;
        }

        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            var errors = new List<Exception>();
            try
            {
                _cameras?.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                _quality?.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            _cameras = null;
            _quality = null;
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more rendering services failed during shutdown.", errors);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
