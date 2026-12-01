#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.Scenes
{
    [UnityEngine.Scripting.Preserve]
    public sealed class SceneModule : ModuleBase
    {
        private SceneService? _service;
        public override string Id => "Frame.Scenes";
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };
        public override int InitializeOrder => 10;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<ISceneService>(resolver => _service = new SceneService(resolver.Resolve<IResourceService>()));
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_service != null)
                await _service.DisposeAsync();
        }
    }
}
