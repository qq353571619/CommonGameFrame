#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine.InputSystem;

namespace Frame.Input
{
    [UnityEngine.Scripting.Preserve]
    public sealed class InputModule : ModuleBase
    {
        private InputService? _service;
        public override string Id => "Frame.Input";
        public override int InitializeOrder => 40;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IInputService>(resolver =>
            {
                _service = new InputService(InputSystem.actions, resolver.Resolve<TickDispatcher>(), resolver.Resolve<IEventBus>());
                return _service;
            });
        }

        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            services.Resolve<IInputService>();
            return Task.CompletedTask;
        }

        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            _service?.Dispose();
            return Task.CompletedTask;
        }
    }
}
