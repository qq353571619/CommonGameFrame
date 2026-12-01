#nullable enable

using System;
using Frame.Core;
using Frame.Localization;
using Frame.UI;
using Frame.UI.UGUI;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Game.Client
{
    public sealed class SampleGameView : UGUIPanel
    {
        private readonly SampleGameSession _session;
        private readonly ILocalizationService _localization;
        private readonly IEventBus _events;
        private readonly UnityAction _toggleLocale;
        private SampleHeaderComponent? _header;
        private SampleActionsComponent? _actions;
        private IDisposable? _localeSubscription;
        private Button? _languageButton;
        private Text? _languageText;
        private Text? _hintText;
        private bool _disposed;

        public SampleGameView(SampleGameSession session, ILocalizationService localization, IEventBus events)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _localization = localization ?? throw new ArgumentNullException(nameof(localization));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _toggleLocale = _session.ToggleLocale;
        }

        public override string PanelId => "Game.Sample";

        protected override void OnCreate()
        {
            var panel = new GameObject("Panel", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup));
            panel.transform.SetParent(Transform, false);
            var panelRect = (RectTransform)panel.transform;
            panelRect.anchorMin = new Vector2(0.5f, 0.5f);
            panelRect.anchorMax = new Vector2(0.5f, 0.5f);
            panelRect.sizeDelta = new Vector2(620f, 610f);
            panel.GetComponent<Image>().color = new Color(0.07f, 0.09f, 0.13f, 0.96f);
            var panelLayout = panel.GetComponent<VerticalLayoutGroup>();
            panelLayout.padding = new RectOffset(28, 28, 26, 26);
            panelLayout.spacing = 12;
            panelLayout.childControlWidth = true;
            panelLayout.childControlHeight = true;
            panelLayout.childForceExpandWidth = true;
            panelLayout.childForceExpandHeight = false;

            var header = new GameObject("Header", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            header.transform.SetParent(panel.transform, false);
            var headerLayout = header.GetComponent<VerticalLayoutGroup>();
            headerLayout.spacing = 8;
            headerLayout.childControlWidth = true;
            headerLayout.childControlHeight = true;
            headerLayout.childForceExpandWidth = true;
            headerLayout.childForceExpandHeight = false;
            header.GetComponent<LayoutElement>().preferredHeight = 204f;
            CreateText(header.transform, "Title", 38, 54);
            CreateText(header.transform, "Balance", 46, 70);
            CreateText(header.transform, "Status", 24, 76);

            var actions = new GameObject("Actions", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            actions.transform.SetParent(panel.transform, false);
            var actionsLayout = actions.GetComponent<HorizontalLayoutGroup>();
            actionsLayout.spacing = 10;
            actionsLayout.childControlWidth = true;
            actionsLayout.childControlHeight = true;
            actionsLayout.childForceExpandWidth = true;
            actionsLayout.childForceExpandHeight = true;
            actions.GetComponent<LayoutElement>().preferredHeight = 56f;
            CreateButton(actions.transform, "Earn", "ui.earn", Earn);
            CreateButton(actions.transform, "Save", "ui.save", Save);
            CreateButton(actions.transform, "Load", "ui.load", Load);

            _languageButton = CreateButton(panel.transform, "Language", string.Empty, _toggleLocale);
            _languageText = _languageButton.GetComponentInChildren<Text>();
            _hintText = CreateText(panel.transform, "Hint", 20, 58);

            _header = BindComponent<SampleHeaderComponent>("Panel/Header");
            _header.Configure(_session, _localization);
            _actions = BindComponent<SampleActionsComponent>("Panel/Actions");
            _actions.Configure(_session, _localization);
            _localeSubscription = _events.Subscribe<LocaleChanged>(_ => RefreshLocale());
            RefreshLocale();
        }

        protected override void OnDestroy()
        {
            if (_disposed)
                return;
            _disposed = true;
            _localeSubscription?.Dispose();
            if (_languageButton != null)
                _languageButton.onClick.RemoveListener(_toggleLocale);
        }

        private void RefreshLocale()
        {
            if (_disposed || _languageText == null || _hintText == null)
                return;
            _languageText.text = _localization.Get(
                string.Equals(_localization.CurrentLocale, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                    ? "ui.language_to_en"
                    : "ui.language_to_zh");
            _hintText.text = _localization.Get("ui.hint");
        }

        private void Earn()
        {
            try
            {
                _session.Earn();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private async void Save()
        {
            try
            {
                await _session.SaveAsync();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private async void Load()
        {
            try
            {
                await _session.LoadAsync();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        private static Text CreateText(Transform parent, string name, int fontSize, float preferredHeight)
        {
            var textObject = new GameObject(name, typeof(RectTransform), typeof(Text), typeof(LayoutElement));
            textObject.transform.SetParent(parent, false);
            var text = textObject.GetComponent<Text>();
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            text.fontSize = fontSize;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = Color.white;
            text.raycastTarget = false;
            textObject.GetComponent<LayoutElement>().preferredHeight = preferredHeight;
            return text;
        }

        private static Button CreateButton(Transform parent, string name, string localizationKey, UnityAction action)
        {
            var buttonObject = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            buttonObject.transform.SetParent(parent, false);
            var image = buttonObject.GetComponent<Image>();
            image.color = new Color(0.16f, 0.36f, 0.58f, 1f);
            var button = buttonObject.GetComponent<Button>();
            button.targetGraphic = image;
            var colors = button.colors;
            colors.normalColor = Color.white;
            colors.highlightedColor = new Color(1.2f, 1.2f, 1.2f, 1f);
            colors.pressedColor = new Color(0.75f, 0.75f, 0.75f, 1f);
            colors.selectedColor = new Color(1.1f, 1.1f, 1.1f, 1f);
            button.colors = colors;
            buttonObject.GetComponent<LayoutElement>().preferredHeight = 56f;
            var label = CreateText(buttonObject.transform, "Label", 24, 56f);
            label.rectTransform.anchorMin = Vector2.zero;
            label.rectTransform.anchorMax = Vector2.one;
            label.rectTransform.offsetMin = Vector2.zero;
            label.rectTransform.offsetMax = Vector2.zero;
            label.text = string.IsNullOrEmpty(localizationKey) ? string.Empty : localizationKey;
            button.onClick.AddListener(action);
            return button;
        }
    }

    internal sealed class SampleHeaderComponent : UGUIComponent
    {
        private SampleGameSession? _session;
        private ILocalizationService? _localization;
        private Text? _titleText;
        private Text? _balanceText;
        private Text? _statusText;

        internal void Configure(SampleGameSession session, ILocalizationService localization)
        {
            _session = session;
            _localization = localization;
        }

        protected override void OnCreate()
        {
            _titleText = Bind<Text>("Title");
            _balanceText = Bind<Text>("Balance");
            _statusText = Bind<Text>("Status");
        }

        protected override void OnEnable()
        {
            if (_session != null)
                _session.Changed += Refresh;
            Refresh();
        }

        protected override void OnDisable()
        {
            if (_session != null)
                _session.Changed -= Refresh;
        }

        private void Refresh()
        {
            if (_session == null || _localization == null || _titleText == null || _balanceText == null || _statusText == null)
                return;
            _titleText.text = _localization.Get("ui.title");
            _balanceText.text = _localization.GetFormat("ui.balance", _session.Coins);
            _statusText.text = _localization.Get(_session.StatusKey);
        }
    }

    internal sealed class SampleActionsComponent : UGUIComponent
    {
        private SampleGameSession? _session;
        private ILocalizationService? _localization;
        private Text? _earnText;
        private Text? _saveText;
        private Text? _loadText;
        private Button[] _buttons = Array.Empty<Button>();

        internal void Configure(SampleGameSession session, ILocalizationService localization)
        {
            _session = session;
            _localization = localization;
        }

        protected override void OnCreate()
        {
            _earnText = Bind<Text>("Earn/Label");
            _saveText = Bind<Text>("Save/Label");
            _loadText = Bind<Text>("Load/Label");
            _buttons = new[] { Bind<Button>("Earn"), Bind<Button>("Save"), Bind<Button>("Load") };
        }

        protected override void OnEnable()
        {
            if (_session != null)
                _session.Changed += Refresh;
            Refresh();
        }

        protected override void OnDisable()
        {
            if (_session != null)
                _session.Changed -= Refresh;
        }

        private void Refresh()
        {
            if (_session == null || _localization == null || _earnText == null || _saveText == null || _loadText == null)
                return;
            _earnText.text = _localization.Get("ui.earn");
            _saveText.text = _localization.Get("ui.save");
            _loadText.text = _localization.Get("ui.load");
            foreach (var button in _buttons)
                button.interactable = !_session.IsBusy;
        }
    }
}
