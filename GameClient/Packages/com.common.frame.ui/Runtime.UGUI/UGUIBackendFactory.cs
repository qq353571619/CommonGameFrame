#nullable enable

using Frame.Core;
using Frame.Resources;
using UnityEngine.Scripting;

namespace Frame.UI.UGUI
{
    [Preserve]
    [UIBackendFactory(UIBackendKind.UGUI)]
    public sealed class UGUIBackendFactory : IUIBackendFactory
    {
        public IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services)
            => new UGUIBackend(resources, settings);
    }
}
