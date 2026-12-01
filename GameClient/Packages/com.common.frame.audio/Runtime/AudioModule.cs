#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.Audio
{
    [UnityEngine.Scripting.Preserve]
    public sealed class AudioModule : ModuleBase
    {
        private AudioService? _service;
        public static AudioServiceOptions DefaultOptions { get; } = new();
        public override string Id => "Frame.Audio";
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };
        public override int InitializeOrder => 30;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IAudioService>(resolver => _service = new AudioService(
                resolver.Resolve<IResourceService>(),
                resolver.Resolve<TickDispatcher>(),
                DefaultOptions));
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 即使 token 已取消，也必须完成音频资源清理后再报告取消。
            try
            {
                if (_service != null)
                    await _service.DisposeAsync();
            }
            finally
            {
                _service = null;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
