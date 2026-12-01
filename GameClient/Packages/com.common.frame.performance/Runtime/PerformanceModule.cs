#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Performance
{
    [UnityEngine.Scripting.Preserve]
    public sealed class PerformanceModule : ModuleBase
    {
        private PerformanceMonitor? _monitor;
        private PerformanceOverlay? _overlay;
        public override string Id => "Frame.Performance";
        public override int InitializeOrder => 100;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IPerformanceMonitor>(resolver => _monitor = new PerformanceMonitor(resolver.Resolve<TickDispatcher>()));
            services.RegisterFactory<IPerformanceReporter>(() => new JsonPerformanceReporter());
            services.RegisterFactory<IHotUpdatePerformanceReporter>(resolver =>
                resolver.Resolve<IPerformanceReporter>() as IHotUpdatePerformanceReporter
                ?? throw new InvalidOperationException("The configured performance reporter does not support hot update snapshots."));
        }

        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            services.Resolve<IPerformanceMonitor>();
            if (Application.isEditor || Debug.isDebugBuild)
                _overlay = PerformanceOverlay.Attach(services.Resolve<IPerformanceMonitor>(), services.Resolve<IPerformanceReporter>());
            return Task.CompletedTask;
        }

        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            _overlay?.Dispose();
            _monitor?.Dispose();
            return Task.CompletedTask;
        }
    }
}
