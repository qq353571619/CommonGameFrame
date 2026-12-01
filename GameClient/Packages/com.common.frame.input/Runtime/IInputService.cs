#nullable enable

using System.Threading;
using System.Threading.Tasks;
using UnityEngine.InputSystem;

namespace Frame.Input
{
    /// <summary>
    /// 当前活跃的输入设备类别。用于给 UI 切换按键提示图标（键鼠/手柄/触屏）。
    /// </summary>
    public enum InputScheme
    {
        /// <summary>未识别到设备，或本帧无任何设备输入。</summary>
        None,

        /// <summary>键盘与鼠标。</summary>
        KeyboardMouse,

        /// <summary>手柄。</summary>
        Gamepad,

        /// <summary>触摸屏。</summary>
        Touchscreen,

        /// <summary>XR 控制器。</summary>
        XR
    }

    /// <summary>
    /// 输入服务。封装 Input System 的 Action Map 切换、设备识别，以及「临时禁用全部输入」的开关。
    /// </summary>
    /// <remarks>
    /// Action Map 的互斥是核心约定：同一时刻只应有一个玩法相关的 Map 处于启用状态。
    /// <see cref="SwitchMap"/> 会禁用其余 Map，避免「UI 的确认键」与「玩法攻击键」同时响应。
    /// <para>
    /// 设备识别按帧更新，结果通过 <see cref="InputSchemeChanged"/> 广播；
    /// 拔出设备后若当帧无输入，会回退到最近一次有效的设备类别，避免提示图标来回闪烁。
    /// </para>
    /// </remarks>
    public interface IInputService
    {
        /// <summary>当前输入设备类别。</summary>
        InputScheme CurrentScheme { get; }

        /// <summary>输入是否启用。为 false 时所有 Map 被禁用，且切换操作会抛异常。</summary>
        bool InputEnabled { get; }

        /// <summary>底层 Action 资产。</summary>
        InputActionAsset Actions { get; }

        /// <summary>当前由本服务启用的 Map 名称；空字符串表示未指定。</summary>
        string CurrentMap { get; }

        /// <summary>启用或禁用全部输入，并记录需要恢复的 Map 集合。</summary>
        /// <param name="enabled">true 恢复此前启用的 Map，false 全部禁用。</param>
        void SetInputEnabled(bool enabled);

        /// <summary>启用指定 Map（不关闭其他 Map）。</summary>
        /// <param name="mapName">Map 名称。</param>
        void ActivateMap(string mapName);

        /// <summary>禁用指定 Map。</summary>
        /// <param name="mapName">Map 名称。</param>
        void DeactivateMap(string mapName);

        /// <summary>切换到指定 Map，并禁用其余所有已启用的 Map。</summary>
        /// <param name="mapName">Map 名称。</param>
        void SwitchMap(string mapName);

        /// <summary>查找 Action；不存在时抛异常而不是返回 null。</summary>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>找到的 Action。</returns>
        InputAction FindAction(string actionName);

        /// <summary>读取 Action 的当前值。</summary>
        /// <typeparam name="T">值类型，如 <c>Vector2</c>、<c>float</c>。</typeparam>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>当前值。</returns>
        T ReadValue<T>(string actionName) where T : struct;

        /// <summary>判断 Action 是否在本帧按下（含带交互的 performed 事件）。</summary>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>本帧是否触发。</returns>
        bool WasPressedThisFrame(string actionName);

        /// <summary>判断 Action 是否在本帧松开。</summary>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>本帧是否松开。</returns>
        bool WasReleasedThisFrame(string actionName);
    }

    /// <summary>输入设备类别变更事件。</summary>
    public readonly struct InputSchemeChanged
    {
        /// <summary>构造事件。</summary>
        /// <param name="scheme">新的设备类别。</param>
        public InputSchemeChanged(InputScheme scheme) => Scheme = scheme;

        /// <summary>新的设备类别。</summary>
        public InputScheme Scheme { get; }
    }
}
