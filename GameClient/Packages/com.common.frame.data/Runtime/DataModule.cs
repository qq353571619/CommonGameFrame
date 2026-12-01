#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Data
{
    [UnityEngine.Scripting.Preserve]
    public sealed class DataModule : ModuleBase
    {
        private SaveService? _service;
        public override string Id => "Frame.Data";
        public override int InitializeOrder => 50;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IJsonSerializer>(() => new JsonUtilitySerializer());
            services.RegisterFactory<ISaveService>(resolver =>
            {
                var crypto = resolver.TryResolve<IAuthenticatedSaveCrypto>(out var authenticated)
                    ? authenticated
                    : resolver.TryResolve<ISaveCrypto>(out var legacy) ? legacy : null;
                _service = new SaveService(json: resolver.Resolve<IJsonSerializer>(), crypto: crypto);
                return _service;
            });
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (_service != null)
                    await _service.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _service = null;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
