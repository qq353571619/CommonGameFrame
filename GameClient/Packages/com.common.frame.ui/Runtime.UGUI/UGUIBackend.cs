#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Frame.Resources;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace Frame.UI.UGUI
{
    public sealed class UGUIBackend : IUIBackend
    {
        private readonly IResourceService _resources;
        private readonly UIBackendSettings _settings;
        private readonly Dictionary<string, UILayerDefinition> _layerDefinitions;
        private readonly Dictionary<string, GameObject> _layers = new();
        private GameObject? _root;
        private GameObject? _poolRoot;
        private IUIViewHost? _poolHost;
        private EventSystem? _ownedEventSystem;
        private bool _disposed;

        public UGUIBackend(IResourceService resources, UIBackendSettings? settings = null)
        {
            _resources = resources ?? throw new ArgumentNullException(nameof(resources));
            _settings = settings ?? new UIBackendSettings();
            _settings.Validate();

            _layerDefinitions = _settings.Layers.ToDictionary(layer => layer.Id);
            EnsureRoot();
        }

        public string Id => "UGUI";
        public string DefaultPanelLayer => _settings.DefaultPanelLayer;
        public string DefaultWidgetLayer => _settings.DefaultWidgetLayer;
        public IUIViewHost PoolRoot => GetPoolRoot();

        public async Task<IUIViewLease> InstantiateAsync(string address, string layerId, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            var handle = await _resources.InstantiateAsync(address, GetLayer(layerId).transform, cancellationToken);
            if (_disposed)
            {
                handle.Dispose();
                throw new ObjectDisposedException(nameof(UGUIBackend));
            }

            if (handle.Instance == null)
            {
                handle.Dispose();
                throw new InvalidOperationException($"UI resource '{address}' did not produce a GameObject.");
            }

            var lease = new UGUIViewLease(handle.Instance, handle);
            try
            {
                ((UGUIViewHost)lease.Host).Backend = this;
                ((UGUIViewHost)lease.Host).ConfigureCanvas();
                SetHostLayer((UGUIViewHost)lease.Host, layerId, 0);
                lease.Host.SetActive(false);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        public IUIViewLease CreateHost(string name, string layerId)
        {
            ThrowIfDisposed();
            var instance = new GameObject(name, typeof(RectTransform));
            var lease = new UGUIViewLease(instance, null);
            try
            {
                ((UGUIViewHost)lease.Host).Backend = this;
                SetHostLayer((UGUIViewHost)lease.Host, layerId, 0);
                lease.Host.SetActive(false);
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        internal void SetHostLayer(UGUIViewHost host, string layerId, int siblingOrder)
        {
            ThrowIfDisposed();
            var layer = GetLayer(layerId);
            host.GameObject.transform.SetParent(layer.transform, worldPositionStays: false);
            host.GameObject.transform.SetSiblingIndex(Math.Max(0, siblingOrder));

            var canvas = host.GameObject.GetComponent<Canvas>();
            if (canvas != null)
            {
                var layerCanvas = layer.GetComponent<Canvas>();
                canvas.renderMode = layerCanvas.renderMode;
                canvas.worldCamera = layerCanvas.worldCamera;
                canvas.overrideSorting = true;
                canvas.sortingOrder = _settings.BaseSortingOrder + _layerDefinitions[layerId].SortingOrder + Math.Max(0, siblingOrder);
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            if (_root != null)
                Destroy(_root);
            if (_ownedEventSystem != null)
                Destroy(_ownedEventSystem.gameObject);
            _root = null;
            _poolRoot = null;
            _poolHost = null;
            _layers.Clear();
        }

        private GameObject GetLayer(string layerId)
        {
            if (!_layerDefinitions.ContainsKey(layerId))
                throw new ArgumentException($"UI layer '{layerId}' is not configured.", nameof(layerId));
            if (_layers.TryGetValue(layerId, out var layer))
                return layer;

            var definition = _layerDefinitions[layerId];
            Camera? worldCamera = null;
            if (definition.RenderMode == UILayerRenderMode.WorldSpace)
            {
                worldCamera = _settings.WorldCamera != null ? _settings.WorldCamera : Camera.main;
                if (worldCamera == null)
                    throw new InvalidOperationException($"World-space UI layer '{layerId}' requires a camera in UIBackendSettings.WorldCamera or Camera.main.");
            }

            EnsureEventSystem();
            layer = new GameObject($"[UI:{layerId}]", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            layer.transform.SetParent(_root!.transform, worldPositionStays: false);
            var canvas = layer.GetComponent<Canvas>();
            canvas.renderMode = definition.RenderMode == UILayerRenderMode.WorldSpace ? RenderMode.WorldSpace : RenderMode.ScreenSpaceOverlay;
            canvas.worldCamera = worldCamera;
            canvas.sortingOrder = _settings.BaseSortingOrder + definition.SortingOrder;
            var scaler = layer.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = _settings.ReferenceResolution;
            scaler.matchWidthOrHeight = Mathf.Clamp01(_settings.MatchWidthOrHeight);
            _layers.Add(layerId, layer);
            return layer;
        }

        private IUIViewHost GetPoolRoot()
        {
            ThrowIfDisposed();
            if (_poolHost != null)
                return _poolHost;

            _poolRoot = new GameObject("[UI.Pool]", typeof(RectTransform));
            _poolRoot.transform.SetParent(_root!.transform, worldPositionStays: false);
            _poolHost = new UGUIViewHost(_poolRoot) { Backend = this };
            return _poolHost;
        }

        private void EnsureRoot()
        {
            if (_root != null)
                return;
            _root = new GameObject("[Frame.UI]");
            _root.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(_root);
        }

        private void EnsureEventSystem()
        {
            if (Object.FindAnyObjectByType<EventSystem>() != null)
                return;

            var eventSystemObject = new GameObject("[Frame.UI.EventSystem]", typeof(EventSystem), typeof(InputSystemUIInputModule));
            eventSystemObject.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(eventSystemObject);
            _ownedEventSystem = eventSystemObject.GetComponent<EventSystem>();
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(UGUIBackend));
        }

        private static void Destroy(Object instance)
        {
            if (Application.isPlaying)
                Object.Destroy(instance);
            else
                Object.DestroyImmediate(instance);
        }
    }
}
