#nullable enable

namespace Frame.UI
{
    /// <summary>
    /// 最小可视化单元基类。相对 <see cref="UIView"/> 只多了一层语义：它必须有一个稳定的业务标识，
    /// 用于日志、埋点与「按 Id 定位是哪个控件出了问题」。
    /// </summary>
    /// <remarks>
    /// 之所以把 <see cref="UIComponent"/> 与 <see cref="UIPanel"/> 拆成两支，是因为二者的生命周期驱动者不同：
    /// Panel 由 <see cref="UIService"/> 的栈驱动，Component 由 <see cref="UIWidgetService"/> 或某个 Panel 的
    /// <c>BindComponent</c> 驱动。共用 UIView 的机械生命周期，但语义与所有权分开，避免「面板被当成控件反复挂载」。
    /// </remarks>
    public abstract class UIComponent : UIView
    {
        /// <summary>控件标识，默认取类型名。子类可覆盖为资源名或配置 Id，便于日志与埋点对齐。</summary>
        public virtual string ComponentId => GetType().Name;
    }
}
