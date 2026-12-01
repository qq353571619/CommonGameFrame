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
    /// <summary>
    /// 示例界面。演示如何继承 <see cref="UGUIPanel"/>、用代码搭建 UGUI 层级，
    /// 再用 <see cref="UGUIComponent"/> 把「数据刷新」从「控件查找」中拆出来。
    /// </summary>
    /// <remarks>
    /// 所有控件都在 <see cref="OnCreate"/> 里用代码创建，而不是依赖预制体：
    /// 示例工程因此不需要额外资源，读者也能在一个文件里看全布局参数。
    /// <para>
    /// 绑定时机很关键：<c>BindComponent</c> 按路径查找节点，必须先建好层级再绑定，
    /// 否则会拿到 null。绑定完成后才调用各组件的 <c>Configure</c> 注入依赖。
    /// </para>
    /// <para>
    /// 事件订阅的对称性：语言变更订阅在 <see cref="OnDestroy"/> 释放，按钮监听在同一个位置移除，
    /// 保证面板销毁后不会留下悬空回调。
    /// </para>
    /// </remarks>
    public sealed class SampleGameView : UGUIPanel
    {
        /// <summary>示例会话，界面数据的来源。</summary>
        private readonly SampleGameSession _session;

        /// <summary>本地化服务。</summary>
        private readonly ILocalizationService _localization;

        /// <summary>事件总线，用于订阅语言变更。</summary>
        private readonly IEventBus _events;

        /// <summary>缓存的方法组委托。AddListener 与 RemoveListener 必须传同一实例才能正确解绑。</summary>
        private readonly UnityAction _toggleLocale;

        /// <summary>顶部信息区组件。</summary>
        private SampleHeaderComponent? _header;

        /// <summary>操作按钮区组件。</summary>
        private SampleActionsComponent? _actions;

        /// <summary>语言变更订阅句柄。</summary>
        private IDisposable? _localeSubscription;

        /// <summary>语言切换按钮。</summary>
        private Button? _languageButton;

        /// <summary>语言切换按钮上的文字。</summary>
        private Text? _languageText;

        /// <summary>底部提示文字。</summary>
        private Text? _hintText;

        /// <summary>是否已销毁，保证清理只执行一次。</summary>
        private bool _disposed;

        /// <summary>创建界面并注入依赖。此时尚未创建任何控件。</summary>
        /// <param name="session">示例会话。</param>
        /// <param name="localization">本地化服务。</param>
        /// <param name="events">事件总线。</param>
        /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
        public SampleGameView(SampleGameSession session, ILocalizationService localization, IEventBus events)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _localization = localization ?? throw new ArgumentNullException(nameof(localization));
            _events = events ?? throw new ArgumentNullException(nameof(events));

            // 缓存委托，OnDestroy 移除监听时才能命中同一个目标。
            _toggleLocale = _session.ToggleLocale;
        }

        /// <summary>面板唯一标识。</summary>
        public override string PanelId => "Game.Sample";

        /// <summary>创建控件层级。框架在面板实例化后调用一次。</summary>
        protected override void OnCreate()
        {
            // 根面板：固定尺寸居中，带半透明深色背景与纵向布局。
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

            // 顶部区域：标题、余额、状态三行文本纵向排列，固定高度避免被下方按钮挤压。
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

            // 操作区：三个等宽按钮横向排列，占用固定高度。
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

            // 语言按钮与提示文本直接挂在根面板下，不参与上面的横向/纵向分组。
            _languageButton = CreateButton(panel.transform, "Language", string.Empty, _toggleLocale);
            _languageText = _languageButton.GetComponentInChildren<Text>();
            _hintText = CreateText(panel.transform, "Hint", 20, 58);

            // 层级建好之后再绑定组件：BindComponent 依赖路径查找，顺序不能反。
            _header = BindComponent<SampleHeaderComponent>("Panel/Header");
            _header.Configure(_session, _localization);
            _actions = BindComponent<SampleActionsComponent>("Panel/Actions");
            _actions.Configure(_session, _localization);

            // 语言变更时只刷新本视图直接持有的两段文本；子组件自行订阅会话变更刷新其余内容。
            _localeSubscription = _events.Subscribe<LocaleChanged>(_ => RefreshLocale());
            RefreshLocale();
        }

        /// <summary>销毁时解除订阅与按钮监听。</summary>
        protected override void OnDestroy()
        {
            // 幂等：框架可能在某些路径重复触发销毁回调。
            if (_disposed)
                return;
            _disposed = true;

            _localeSubscription?.Dispose();
            if (_languageButton != null)
                _languageButton.onClick.RemoveListener(_toggleLocale);
        }

        /// <summary>刷新语言按钮与提示文案。</summary>
        private void RefreshLocale()
        {
            // 销毁后或控件尚未创建时直接返回，避免空引用。
            if (_disposed || _languageText == null || _hintText == null)
                return;

            // 按钮显示「可以切换到的目标语言」，因此当前是中文时显示 English，反之亦然。
            _languageText.text = _localization.Get(
                string.Equals(_localization.CurrentLocale, "zh-Hans", StringComparison.OrdinalIgnoreCase)
                    ? "ui.language_to_en"
                    : "ui.language_to_zh");
            _hintText.text = _localization.Get("ui.hint");
        }

        /// <summary>按钮回调：赚取金币。溢出属于预期内的业务失败，记录即可。</summary>
        private void Earn()
        {
            try
            {
                _session.Earn();
            }
            catch (Exception exception)
            {
                // 会话已把状态文案改为失败提示，这里只需留下诊断日志。
                Debug.LogException(exception);
            }
        }

        /// <summary>按钮回调：保存。UGUI 事件不支持 await，采用 async void + 全捕获。</summary>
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

        /// <summary>按钮回调：读档。同上，async void 必须自行兜住所有异常。</summary>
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

        /// <summary>创建一行居中文本。</summary>
        /// <param name="parent">父节点。</param>
        /// <param name="name">节点名，同时也是绑定路径的一部分。</param>
        /// <param name="fontSize">字号。</param>
        /// <param name="preferredHeight">布局首选高度。</param>
        /// <returns>创建出的文本组件。</returns>
        private static Text CreateText(Transform parent, string name, int fontSize, float preferredHeight)
        {
            var textObject = new GameObject(name, typeof(RectTransform), typeof(Text), typeof(LayoutElement));
            textObject.transform.SetParent(parent, false);
            var text = textObject.GetComponent<Text>();
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            text.fontSize = fontSize;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = Color.white;

            // 文本不参与射线检测：否则会挡住按钮点击。
            text.raycastTarget = false;
            textObject.GetComponent<LayoutElement>().preferredHeight = preferredHeight;
            return text;
        }

        /// <summary>创建按钮：背景图 + 按钮组件 + 居中标签。</summary>
        /// <param name="parent">父节点。</param>
        /// <param name="name">节点名。</param>
        /// <param name="localizationKey">初始标签文本；为空表示由调用方稍后填充。</param>
        /// <param name="action">点击回调。</param>
        /// <returns>创建出的按钮。</returns>
        private static Button CreateButton(Transform parent, string name, string localizationKey, UnityAction action)
        {
            var buttonObject = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            buttonObject.transform.SetParent(parent, false);
            var image = buttonObject.GetComponent<Image>();
            image.color = new Color(0.16f, 0.36f, 0.58f, 1f);
            var button = buttonObject.GetComponent<Button>();

            // targetGraphic 必须指向背景图，颜色过渡才会作用在它上面。
            button.targetGraphic = image;
            var colors = button.colors;
            colors.normalColor = Color.white;

            // 高亮略高于 1，利用 Color 的 HDR 余量做轻微提亮；部分管线会截断，效果仍可接受。
            colors.highlightedColor = new Color(1.2f, 1.2f, 1.2f, 1f);
            colors.pressedColor = new Color(0.75f, 0.75f, 0.75f, 1f);
            colors.selectedColor = new Color(1.1f, 1.1f, 1.1f, 1f);
            button.colors = colors;
            buttonObject.GetComponent<LayoutElement>().preferredHeight = 56f;

            // 标签铺满按钮，保证文字始终居中且随按钮尺寸自适应。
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

    /// <summary>
    /// 顶部信息区组件。演示 <see cref="UGUIComponent"/> 的「声明式绑定 + 生命周期订阅」写法。
    /// </summary>
    /// <remarks>
    /// 依赖通过 <c>Configure</c> 注入而不是构造注入：组件由框架实例化，无法控制构造参数。
    /// <c>OnEnable</c> 订阅会话变更、<c>OnDisable</c> 退订，保证面板隐藏期间不做无谓刷新。
    /// </remarks>
    internal sealed class SampleHeaderComponent : UGUIComponent
    {
        /// <summary>数据来源。</summary>
        private SampleGameSession? _session;

        /// <summary>本地化服务。</summary>
        private ILocalizationService? _localization;

        /// <summary>标题文本。</summary>
        private Text? _titleText;

        /// <summary>余额文本。</summary>
        private Text? _balanceText;

        /// <summary>状态文本。</summary>
        private Text? _statusText;

        /// <summary>注入依赖。仅保存引用，实际刷新发生在 OnEnable 或会话变更时。</summary>
        /// <param name="session">示例会话。</param>
        /// <param name="localization">本地化服务。</param>
        internal void Configure(SampleGameSession session, ILocalizationService localization)
        {
            _session = session;
            _localization = localization;
        }

        /// <summary>绑定子控件。路径相对于本组件所在节点。</summary>
        protected override void OnCreate()
        {
            _titleText = Bind<Text>("Title");
            _balanceText = Bind<Text>("Balance");
            _statusText = Bind<Text>("Status");
        }

        /// <summary>启用时订阅会话变更并立即刷新一次，避免显示上一次的残留数据。</summary>
        protected override void OnEnable()
        {
            if (_session != null)
                _session.Changed += Refresh;
            Refresh();
        }

        /// <summary>禁用时退订，防止隐藏面板继续被回调。</summary>
        protected override void OnDisable()
        {
            if (_session != null)
                _session.Changed -= Refresh;
        }

        /// <summary>从会话与本地化服务拉取最新文本。</summary>
        private void Refresh()
        {
            // 依赖或控件任一缺失就跳过：Configure 与 OnCreate 的调用顺序由框架决定，不能假设都已就绪。
            if (_session == null || _localization == null || _titleText == null || _balanceText == null || _statusText == null)
                return;
            _titleText.text = _localization.Get("ui.title");
            _balanceText.text = _localization.GetFormat("ui.balance", _session.Coins);
            _statusText.text = _localization.Get(_session.StatusKey);
        }
    }

    /// <summary>
    /// 操作区组件。演示「业务忙碌时禁用按钮」的界面反馈方式。
    /// </summary>
    internal sealed class SampleActionsComponent : UGUIComponent
    {
        /// <summary>数据来源。</summary>
        private SampleGameSession? _session;

        /// <summary>本地化服务。</summary>
        private ILocalizationService? _localization;

        /// <summary>赚取按钮标签。</summary>
        private Text? _earnText;

        /// <summary>保存按钮标签。</summary>
        private Text? _saveText;

        /// <summary>读取按钮标签。</summary>
        private Text? _loadText;

        /// <summary>按钮集合，用于统一设置可交互状态。</summary>
        private Button[] _buttons = Array.Empty<Button>();

        /// <summary>注入依赖。</summary>
        /// <param name="session">示例会话。</param>
        /// <param name="localization">本地化服务。</param>
        internal void Configure(SampleGameSession session, ILocalizationService localization)
        {
            _session = session;
            _localization = localization;
        }

        /// <summary>绑定标签与按钮。</summary>
        protected override void OnCreate()
        {
            _earnText = Bind<Text>("Earn/Label");
            _saveText = Bind<Text>("Save/Label");
            _loadText = Bind<Text>("Load/Label");

            // 一次性缓存按钮数组，刷新时无需重复查找。
            _buttons = new[] { Bind<Button>("Earn"), Bind<Button>("Save"), Bind<Button>("Load") };
        }

        /// <summary>启用时订阅变更并刷新。</summary>
        protected override void OnEnable()
        {
            if (_session != null)
                _session.Changed += Refresh;
            Refresh();
        }

        /// <summary>禁用时退订。</summary>
        protected override void OnDisable()
        {
            if (_session != null)
                _session.Changed -= Refresh;
        }

        /// <summary>刷新按钮文案与可用性。</summary>
        private void Refresh()
        {
            if (_session == null || _localization == null || _earnText == null || _saveText == null || _loadText == null)
                return;
            _earnText.text = _localization.Get("ui.earn");
            _saveText.text = _localization.Get("ui.save");
            _loadText.text = _localization.Get("ui.load");

            // 存档/读档进行中禁用全部操作，从源头避免并发请求与状态竞争。
            foreach (var button in _buttons)
                button.interactable = !_session.IsBusy;
        }
    }
}
