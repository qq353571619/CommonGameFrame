#if FAIRYGUI_SDK
#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FairyGUI;
using Frame.Core;
using Frame.Resources;
using UnityEngine;
using UnityEngine.Scripting;

namespace Frame.UI.FGUI
{
    public interface IFGUIPackageProvider
    {
        Task<GObject> LoadAsync(string address, CancellationToken cancellationToken = default);
        void Release(GObject view);
    }

    [Preserve]
    [UIBackendFactory(UIBackendKind.FGUI)]
    public sealed class FGUIBackendFactory : IUIBackendFactory
    {
        public IUIBackend Create(IResourceService resources, UIBackendSettings settings, IServiceResolver services)
        {
            if (!services.TryResolve<IFGUIPackageProvider>(out var provider))
                throw new InvalidOperationException("FairyGUI is selected, but no IFGUIPackageProvider is registered.");
            return new FGUIBackend(settings, provider);
        }
    }

    public sealed class FGUIBackend : IUIBackend
    {
        private readonly UIBackendSettings _settings;
        private readonly IFGUIPackageProvider _provider;
        private readonly Dictionary<string, int> _layerOrders;
        private readonly GComponent _root = new();
        private readonly GComponent _pool = new();
        private bool _disposed;

        public FGUIBackend(UIBackendSettings settings, IFGUIPackageProvider provider)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _settings.Validate();
            _layerOrders = settings.Layers.ToDictionary(layer => layer.Id, layer => layer.SortingOrder);

            _root.name = "[Frame.UI]";
            _pool.name = "[UI.Pool]";
            GRoot.inst.AddChild(_root);
            _root.AddChild(_pool);
            _root.sortingOrder = _settings.BaseSortingOrder;
            _pool.sortingOrder = 0;
            PoolRoot = new FGUIViewHost(this, _pool);
        }

        public string Id => "FGUI";
        public string DefaultPanelLayer => _settings.DefaultPanelLayer;
        public string DefaultWidgetLayer => _settings.DefaultWidgetLayer;
        public IUIViewHost PoolRoot { get; }

        public async Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var view = await _provider.LoadAsync(address, cancellationToken);
            if (_disposed)
            {
                _provider.Release(view);
                throw new ObjectDisposedException(nameof(FGUIBackend));
            }

            if (view is not GComponent component)
            {
                _provider.Release(view);
                throw new InvalidOperationException($"FairyGUI resource '{address}' did not produce a GComponent.");
            }

            var host = new FGUIViewHost(this, component);
            try
            {
                SetHostLayer(host, layerId, 0);
                component.visible = false;
                return new FGUIViewLease(host, _provider, providerOwned: true);
            }
            catch
            {
                _provider.Release(component);
                throw;
            }
        }

        public IUIViewLease CreateHost(string name, string layerId)
        {
            ThrowIfDisposed();
            var component = new GComponent
            {
                name = name
            };
            var host = new FGUIViewHost(this, component);
            try
            {
                SetHostLayer(host, layerId, 0);
                component.visible = false;
                return new FGUIViewLease(host, _provider, providerOwned: false);
            }
            catch
            {
                component.Dispose();
                throw;
            }
        }

        internal void SetHostLayer(FGUIViewHost host, string layerId, int siblingOrder)
        {
            ThrowIfDisposed();
            if (!_layerOrders.ContainsKey(layerId))
                throw new ArgumentException($"UI layer '{layerId}' is not configured.", nameof(layerId));
            host.Component.RemoveFromParent();
            _root.AddChild(host.Component);
            host.Component.sortingOrder = _settings.BaseSortingOrder + _layerOrders[layerId] + Math.Max(0, siblingOrder);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _root.RemoveFromParent();
            _root.Dispose();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FGUIBackend));
        }
    }

    internal sealed class FGUIViewHost : IUIViewHost
    {
        private readonly FGUIBackend _backend;
        private bool _active = true;
        private bool _interactable = true;
        private bool _visible = true;

        public FGUIViewHost(FGUIBackend backend, GComponent component)
        {
            _backend = backend;
            Component = component;
        }

        public GComponent Component { get; }
        public object Native => Component;
        public string Name
        {
            get => Component.name;
            set => Component.name = value;
        }

        public IUIViewHost? FindChild(string path)
        {
            var child = string.IsNullOrEmpty(path) ? null : Component.GetChild(path);
            return child as GComponent is null ? null : new FGUIViewHost(_backend, (GComponent)child);
        }

        public void SetParent(IUIViewHost? parent)
        {
            if (parent != null && parent is not FGUIViewHost)
                throw new InvalidOperationException("FairyGUI hosts cannot be parented to a different UI backend.");
            Component.RemoveFromParent();
            if (parent is FGUIViewHost fguiParent)
                fguiParent.Component.AddChild(Component);
        }

        public void SetActive(bool active)
        {
            _active = active;
            ApplyState();
        }

        public void SetVisible(bool visible)
        {
            _visible = visible;
            ApplyState();
        }

        public void SetInteractable(bool interactable)
        {
            _interactable = interactable;
            ApplyState();
        }

        private void ApplyState()
        {
            var effectiveVisible = _active && _visible;
            Component.visible = effectiveVisible;
            Component.touchable = _interactable && effectiveVisible ? Touchable.On : Touchable.Off;
        }

        public void SetLayer(string layerId, int siblingOrder) => _backend.SetHostLayer(this, layerId, siblingOrder);

        public void SetLocalPosition(Vector2 position) => Component.xy = position;

        public void SetWorldPosition(Vector3 position)
            => throw new NotSupportedException("FairyGUI WorldSpace widgets require a project-provided container renderer.");

        public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset)
        {
            if (camera != null)
                throw new NotSupportedException("FairyGUI screen projection with a world camera requires a project adapter.");
            Component.xy = new Vector2(screenPosition.x - Stage.inst.width * 0.5f, screenPosition.y - Stage.inst.height * 0.5f) + offset;
        }
    }

    internal sealed class FGUIViewLease : IUIViewLease
    {
        private readonly IFGUIPackageProvider _provider;
        private readonly bool _providerOwned;
        private int _released;

        public FGUIViewLease(FGUIViewHost host, IFGUIPackageProvider provider, bool providerOwned)
        {
            Host = host;
            _provider = provider;
            _providerOwned = providerOwned;
        }

        public IUIViewHost Host { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;
            var view = (GObject)Host.Native;
            view.RemoveFromParent();
            if (_providerOwned)
                _provider.Release(view);
            else
                view.Dispose();
        }
    }

    public abstract class FGUIPanel : UIPanel
    {
        protected GComponent View => Host.Native as GComponent ?? throw new InvalidOperationException("The active backend is not FairyGUI.");
    }

    public abstract class FGUIComponent : UIComponent
    {
        protected GComponent View => Host.Native as GComponent ?? throw new InvalidOperationException("The active backend is not FairyGUI.");
    }
}
#endif
