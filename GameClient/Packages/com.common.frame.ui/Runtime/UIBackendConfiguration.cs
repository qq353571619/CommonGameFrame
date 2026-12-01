#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.UI
{
    /// <summary>
    /// 可选的 UI 后端种类。
    /// </summary>
    /// <remarks>
    /// 枚举值参与「工厂发现」的匹配，新增后端必须同时提供带 <see cref="UIBackendFactoryAttribute"/> 的工厂，
    /// 否则运行时会因为找不到匹配项而抛异常 —— 这是刻意的：配置写错应该在启动时就暴露，而不是默默退化成无 UI。
    /// </remarks>
    public enum UIBackendKind
    {
        /// <summary>Unity 原生 UGUI。</summary>
        UGUI,

        /// <summary>FairyGUI，需要安装 SDK 并定义 FAIRYGUI_SDK 宏。</summary>
        FGUI
    }

    /// <summary>
    /// 层级的渲染模式。
    /// </summary>
    public enum UILayerRenderMode
    {
        /// <summary>屏幕空间覆盖，直接画在最上层，不参与 3D 深度排序。</summary>
        ScreenOverlay,

        /// <summary>世界空间，会与场景物体一起被相机渲染，适合「贴在 3D 物体上的血条」。</summary>
        WorldSpace
    }

    /// <summary>
    /// 单个图层的定义。
    /// </summary>
    /// <remarks>
    /// 用「层」而不是「排序号」直接配置，是因为调用方关心的是「这个界面属于哪一类」，
    /// 而不是「它该排在 300 还是 400」。层级把排序意图收敛到配置里，业务代码只写层名，
    /// 后续调整叠放顺序不需要改任何业务代码。
    /// </remarks>
    [Serializable]
    public sealed class UILayerDefinition
    {
        /// <summary>层级标识，作为业务代码引用图层的键，必须全局唯一。</summary>
        public string Id = "Default";

        /// <summary>该层相对基础排序号的偏移量。数值越大越靠前。</summary>
        public int SortingOrder;

        /// <summary>该层的渲染模式。</summary>
        public UILayerRenderMode RenderMode;
    }

    /// <summary>
    /// UI 后端的全部配置项。可以直接在代码里构造，也可以由 <see cref="UIBackendConfiguration"/> 资产提供。
    /// </summary>
    /// <remarks>
    /// 默认层级表按「底 → 顶」给出了一套常用分层：Default → World → HUD → Popup → Modal → Toast。
    /// 排序号之间刻意留出 50~100 的空隙，方便项目在不改动现有序号的前提下插入新层。
    /// </remarks>
    [Serializable]
    public sealed class UIBackendSettings
    {
        /// <summary>使用哪种后端。</summary>
        public UIBackendKind Backend = UIBackendKind.UGUI;

        /// <summary>所有层级排序号的公共基准，最终排序号 = 基准 + 层偏移 + 层内序位。</summary>
        public int BaseSortingOrder;

        /// <summary>CanvasScaler 的参考分辨率，决定 UI 的缩放基准。</summary>
        public Vector2 ReferenceResolution = new(1920f, 1080f);

        /// <summary>CanvasScaler 的宽高匹配权重，0 表示完全按宽度适配，1 表示完全按高度适配。</summary>
        public float MatchWidthOrHeight = 0.5f;

        /// <summary>世界空间层使用的相机。为 null 时回退到 <c>Camera.main</c>。</summary>
        public Camera? WorldCamera;

        /// <summary>默认面板层 Id，必须存在于 <see cref="Layers"/> 中。</summary>
        public string DefaultPanelLayer = "Default";

        /// <summary>默认控件层 Id，必须存在于 <see cref="Layers"/> 中。</summary>
        public string DefaultWidgetLayer = "HUD";

        /// <summary>全部图层定义，至少一项，且 Id 不得重复。</summary>
        public UILayerDefinition[] Layers =
        {
            new() { Id = "Default", SortingOrder = 0 },
            new() { Id = "World", SortingOrder = 50, RenderMode = UILayerRenderMode.WorldSpace },
            new() { Id = "HUD", SortingOrder = 100 },
            new() { Id = "Popup", SortingOrder = 200 },
            new() { Id = "Modal", SortingOrder = 300 },
            new() { Id = "Toast", SortingOrder = 400 }
        };

        /// <summary>
        /// 校验配置的自洽性。
        /// </summary>
        /// <exception cref="ArgumentException">层级表为空、存在空 Id、Id 重复，或默认层指向了未定义的层。</exception>
        /// <remarks>
        /// 在这里集中校验而不是在各个后端里各查一遍：配置错误属于「同一份错误」，两个后端应该给出一致的报错。
        /// 尤其要校验「默认层必须存在」—— 否则默认层写错会在第一次 Push 时才炸，那时候已经很难定位是配置问题。
        /// </remarks>
        public void Validate()
        {
            if (Layers == null || Layers.Length == 0)
                throw new ArgumentException("At least one UI layer is required.", nameof(Layers));

            // 用 Ordinal 比较：层名是程序内标识符，不该受区域设置影响（否则某些语言下两个不同名字会被判为相等）。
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

        /// <summary>
        /// 校验某个「默认层」字段是否指向已定义的层。
        /// </summary>
        /// <param name="layerId">默认层 Id。</param>
        /// <param name="propertyName">字段名，仅用于异常信息定位。</param>
        /// <param name="ids">已收集的全部合法层 Id。</param>
        /// <exception cref="ArgumentException">为空或未在层级表中定义。</exception>
        private static void ValidateDefaultLayer(string? layerId, string propertyName, HashSet<string> ids)
        {
            if (string.IsNullOrWhiteSpace(layerId))
                throw new ArgumentException("The default UI layer identifier cannot be empty.", propertyName);
            if (!ids.Contains(layerId!))
                throw new ArgumentException($"The default UI layer '{layerId}' is not configured.", propertyName);
        }
    }

    /// <summary>
    /// UI 后端配置资产。放在 Resources 目录下即可被自动加载，无需任何启动代码。
    /// </summary>
    /// <remarks>
    /// 走 Resources 而不是 Addressables，是为了让「UI 后端选择」这件极早期的事不依赖资源系统初始化 ——
    /// 后端本身就是创建资源系统的使用者，反过来依赖它会形成先有鸡还是先有蛋的死结。
    /// 资产缺失时 <see cref="LoadOrDefault"/> 会返回内置默认值，保证空项目也能直接跑起来。
    /// </remarks>
    [CreateAssetMenu(menuName = "Common Frame/UI Backend Config", fileName = "UIBackendConfiguration")]
    public sealed class UIBackendConfiguration : ScriptableObject
    {
        /// <summary>Resources 下的资产名（不含扩展名）。</summary>
        public const string ResourcePath = "UIBackendConfiguration";

        /// <summary>实际的配置内容。用字段而非属性，便于在 Inspector 里直接编辑。</summary>
        public UIBackendSettings Settings = new();

        /// <summary>
        /// 加载配置；资产不存在时返回内置默认配置。
        /// </summary>
        /// <returns>已通过校验的配置实例。</returns>
        /// <exception cref="ArgumentException">配置内容不合法（层级重复、默认层不存在等）。</exception>
        /// <remarks>
        /// 刻意不让「缺资产」落到异常分支：绝大多数项目并不需要自定义后端，
        /// 让默认配置直接可用可以省掉一堆样板资产。但一旦资产存在而内容有错，就必须抛异常，
        /// 因为那说明配置者的意图被静默忽略了。
        /// </remarks>
        public static UIBackendSettings LoadOrDefault()
        {
            var settings = UnityEngine.Resources.Load<UIBackendConfiguration>(ResourcePath)?.Settings ?? new UIBackendSettings();
            settings.Validate();
            return settings;
        }
    }
}
