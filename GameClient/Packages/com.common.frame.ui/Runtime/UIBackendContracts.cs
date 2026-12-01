#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine;

namespace Frame.UI
{
    public interface IUIBackend : IDisposable
    {
        string Id { get; }
        string DefaultPanelLayer { get; }
        string DefaultWidgetLayer { get; }
        IUIViewHost PoolRoot { get; }

        Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default);
        IUIViewLease CreateHost(string name, string layerId);
    }

    public interface IUIViewLease : IDisposable
    {
        IUIViewHost Host { get; }
    }

    public interface IUIViewHost
    {
        object Native { get; }
        string Name { get; set; }

        IUIViewHost? FindChild(string path);
        void SetParent(IUIViewHost? parent);
        void SetActive(bool active);
        void SetVisible(bool visible);
        void SetInteractable(bool interactable);
        void SetLayer(string layerId, int siblingOrder);
        void SetLocalPosition(Vector2 position);
        void SetWorldPosition(Vector3 position);
        void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset);
    }

    public interface IUIBackendProvider
    {
        IUIBackend Create(IResourceService resources, UIBackendSettings settings);
    }

    public interface IUIBackendFactory
    {
        IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services);
    }
}
