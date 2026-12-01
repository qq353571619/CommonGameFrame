#nullable enable

using System;
using UnityEngine;
using UnityEngine.UI;

namespace Frame.UI.UGUI
{
    internal sealed class UGUIViewHost : IUIViewHost
    {
        private readonly GameObject _gameObject;
        private bool _interactable = true;
        private bool _visible = true;

        public UGUIViewHost(GameObject gameObject) => _gameObject = gameObject;

        public object Native => _gameObject;
        public string Name
        {
            get => _gameObject.name;
            set => _gameObject.name = value;
        }

        public IUIViewHost? FindChild(string path)
        {
            var child = string.IsNullOrEmpty(path) ? null : _gameObject.transform.Find(path);
            return child == null ? null : new UGUIViewHost(child.gameObject) { Backend = Backend };
        }

        public void SetParent(IUIViewHost? parent)
        {
            if (parent != null && parent.Native is not GameObject parentObject)
                throw new InvalidOperationException("UGUI hosts cannot be parented to a different UI backend.");
            _gameObject.transform.SetParent((parent?.Native as GameObject)?.transform, worldPositionStays: false);
        }

        public void SetActive(bool active) => _gameObject.SetActive(active);

        public void SetVisible(bool visible)
        {
            _visible = visible;
            ApplyCanvasGroup();
        }

        public void SetInteractable(bool interactable)
        {
            _interactable = interactable;
            ApplyCanvasGroup();
        }

        public void SetLayer(string layerId, int siblingOrder) => ((UGUIBackend)Backend).SetHostLayer(this, layerId, siblingOrder);

        internal IUIBackend Backend { get; set; } = null!;

        public void SetLocalPosition(Vector2 position)
        {
            if (_gameObject.TryGetComponent<RectTransform>(out var rectTransform))
                rectTransform.anchoredPosition = position;
        }

        public void SetWorldPosition(Vector3 position) => _gameObject.transform.position = position;

        public void SetScreenPosition(Vector3 screenPosition, Camera? camera, Vector2 offset)
        {
            if (!_gameObject.TryGetComponent<RectTransform>(out var rectTransform))
                return;

            if (_gameObject.transform.parent is RectTransform parentRect)
            {
                if (RectTransformUtility.ScreenPointToLocalPointInRectangle(parentRect, screenPosition, camera, out var local))
                    rectTransform.anchoredPosition = local + offset;
                return;
            }

            rectTransform.anchoredPosition = new Vector2(screenPosition.x - Screen.width * 0.5f, screenPosition.y - Screen.height * 0.5f) + offset;
        }

        internal GameObject GameObject => _gameObject;

        internal void ConfigureCanvas()
        {
            var canvas = _gameObject.GetComponent<Canvas>();
            if (canvas == null)
                return;
            canvas.overrideSorting = true;
        }

        private CanvasGroup CanvasGroup
        {
            get
            {
                var canvasGroup = _gameObject.GetComponent<CanvasGroup>();
                if (canvasGroup == null)
                    canvasGroup = _gameObject.AddComponent<CanvasGroup>();
                return canvasGroup;
            }
        }

        private void ApplyCanvasGroup()
        {
            if (_gameObject == null)
                return;

            var canvasGroup = CanvasGroup;
            canvasGroup.alpha = _visible ? 1f : 0f;
            canvasGroup.interactable = _interactable && _visible;
            canvasGroup.blocksRaycasts = _interactable && _visible;
        }
    }
}
