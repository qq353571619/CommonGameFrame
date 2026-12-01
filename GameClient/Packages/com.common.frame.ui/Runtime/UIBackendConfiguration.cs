#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.UI
{
    public enum UIBackendKind
    {
        UGUI,
        FGUI
    }

    public enum UILayerRenderMode
    {
        ScreenOverlay,
        WorldSpace
    }

    [Serializable]
    public sealed class UILayerDefinition
    {
        public string Id = "Default";
        public int SortingOrder;
        public UILayerRenderMode RenderMode;
    }

    [Serializable]
    public sealed class UIBackendSettings
    {
        public UIBackendKind Backend = UIBackendKind.UGUI;
        public int BaseSortingOrder;
        public Vector2 ReferenceResolution = new(1920f, 1080f);
        public float MatchWidthOrHeight = 0.5f;
        public Camera? WorldCamera;
        public string DefaultPanelLayer = "Default";
        public string DefaultWidgetLayer = "HUD";
        public UILayerDefinition[] Layers =
        {
            new() { Id = "Default", SortingOrder = 0 },
            new() { Id = "World", SortingOrder = 50, RenderMode = UILayerRenderMode.WorldSpace },
            new() { Id = "HUD", SortingOrder = 100 },
            new() { Id = "Popup", SortingOrder = 200 },
            new() { Id = "Modal", SortingOrder = 300 },
            new() { Id = "Toast", SortingOrder = 400 }
        };

        public void Validate()
        {
            if (Layers == null || Layers.Length == 0)
                throw new ArgumentException("At least one UI layer is required.", nameof(Layers));

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layer in Layers)
            {
                if (layer == null || string.IsNullOrWhiteSpace(layer.Id))
                    throw new ArgumentException("UI layer identifiers cannot be empty.", nameof(Layers));
                if (!ids.Add(layer.Id))
                    throw new ArgumentException("UI layer identifiers must be unique.", nameof(Layers));
            }

            ValidateDefaultLayer(DefaultPanelLayer, nameof(DefaultPanelLayer), ids);
            ValidateDefaultLayer(DefaultWidgetLayer, nameof(DefaultWidgetLayer), ids);
        }

        private static void ValidateDefaultLayer(string? layerId, string propertyName, HashSet<string> ids)
        {
            if (string.IsNullOrWhiteSpace(layerId))
                throw new ArgumentException("The default UI layer identifier cannot be empty.", propertyName);
            if (!ids.Contains(layerId!))
                throw new ArgumentException($"The default UI layer '{layerId}' is not configured.", propertyName);
        }
    }

    [CreateAssetMenu(menuName = "Common Frame/UI Backend Config", fileName = "UIBackendConfiguration")]
    public sealed class UIBackendConfiguration : ScriptableObject
    {
        public const string ResourcePath = "UIBackendConfiguration";

        public UIBackendSettings Settings = new();

        public static UIBackendSettings LoadOrDefault()
        {
            var settings = UnityEngine.Resources.Load<UIBackendConfiguration>(ResourcePath)?.Settings ?? new UIBackendSettings();
            settings.Validate();
            return settings;
        }
    }
}
