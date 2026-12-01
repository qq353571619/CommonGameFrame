#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.XR;

namespace Frame.Input
{
    /// <summary>
    /// 输入服务默认实现。管理 Action Map 的启用状态、识别当前设备，并在释放时还原初始配置。
    /// </summary>
    /// <remarks>
    /// 构造时会对每个 Map 的初始启用状态拍快照，释放时按快照还原 —— 这样框架运行期间
    /// 无论怎么切 Map，退出后资产都回到编辑器中配置的样子，不会把改动带进下一次播放。
    /// <para>
    /// 设备识别采用「本帧是否有更新」而非「设备是否存在」：手柄插着但没动时不应抢走键鼠的提示图标，
    /// 只有真正产生输入的设备才成为当前设备。
    /// </para>
    /// <para>
    /// <see cref="TickOrder"/> 取 -500，使输入在玩法逻辑之前刷新；否则业务读到的是上一帧的按键状态。
    /// </para>
    /// </remarks>
    public sealed class InputService : Tickable, IInputService, IDisposable
    {
        /// <summary>Tick 调度器。</summary>
        private readonly TickDispatcher _ticks;

        /// <summary>事件总线。</summary>
        private readonly IEventBus _events;

        /// <summary>构造时各 Map 的启用状态，用于释放时还原。</summary>
        private readonly Dictionary<string, bool> _initialMapStates = new();

        /// <summary>「禁用输入」期间被关掉、重新启用时需要恢复的 Map 名称集合。</summary>
        private readonly HashSet<string> _restoreOnEnable = new();

        /// <summary>最近一次通过 Activate/Switch 指定的 Map 名称。</summary>
        private string _currentMap = string.Empty;

        /// <summary>当前识别出的设备类别。</summary>
        private InputScheme _scheme;

        /// <summary>最近一次非 None 的设备类别，用于无输入帧的粘滞显示。</summary>
        private InputScheme _lastActiveScheme;

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>创建输入服务并快照初始 Map 状态，然后注册 Tick。</summary>
        /// <param name="actions">Input System 的 Action 资产，不能为 null。</param>
        /// <param name="ticks">Tick 调度器，不能为 null。</param>
        /// <param name="events">事件总线，不能为 null。</param>
        /// <exception cref="ArgumentNullException">任一依赖为 null。</exception>
        public InputService(InputActionAsset? actions, TickDispatcher ticks, IEventBus events)
        {
            Actions = actions ?? throw new ArgumentNullException(nameof(actions));
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));
            _events = events ?? throw new ArgumentNullException(nameof(events));

            // 记录初始状态：既用于 Dispose 还原，也用于判断「哪些 Map 本来就是开着的」。
            foreach (var map in Actions.actionMaps)
            {
                _initialMapStates[map.name] = map.enabled;
                if (map.enabled)
                    _restoreOnEnable.Add(map.name);
            }
            ticks.Register(this);
        }

        /// <summary>底层 Action 资产。</summary>
        public InputActionAsset Actions { get; }

        /// <summary>当前设备类别。</summary>
        public InputScheme CurrentScheme => _scheme;

        /// <summary>输入是否启用。</summary>
        public bool InputEnabled { get; private set; } = true;

        /// <summary>当前指定的 Map 名称。</summary>
        public string CurrentMap => _currentMap;

        /// <summary>Tick 顺序取负值，保证输入在业务逻辑之前采样。</summary>
        public override int TickOrder => -500;

        /// <summary>启用或禁用全部输入。</summary>
        /// <remarks>
        /// 禁用时记录「当时哪些 Map 是开着的」，启用时只恢复这些，
        /// 因此禁用期间被显式关闭的 Map 不会在恢复时被意外打开。
        /// </remarks>
        /// <param name="enabled">true 恢复输入，false 全部禁用。</param>
        public void SetInputEnabled(bool enabled)
        {
            ThrowIfDisposed();

            // 状态未变化，幂等返回。
            if (InputEnabled == enabled)
                return;

            if (!enabled)
            {
                // 重建设置集合：以「当前实际启用」为准，而非上一次的残留记录。
                _restoreOnEnable.Clear();
                foreach (var map in Actions.actionMaps)
                {
                    if (!map.enabled)
                        continue;
                    _restoreOnEnable.Add(map.name);
                    map.Disable();
                }
                InputEnabled = false;
                return;
            }

            // 只恢复禁用前确实处于启用状态的 Map，避免把业务主动关闭的 UI Map 又打开。
            foreach (var map in Actions.actionMaps)
            {
                if (_restoreOnEnable.Contains(map.name))
                    map.Enable();
            }
            InputEnabled = true;
        }

        /// <summary>启用指定 Map，但不影响其他 Map。</summary>
        /// <param name="mapName">Map 名称。</param>
        /// <exception cref="InvalidOperationException">输入已禁用或 Map 不存在。</exception>
        public void ActivateMap(string mapName)
        {
            ThrowIfDisposed();

            // 输入被禁用时不允许单独激活，否则会绕过「全部禁用」的语义。
            ThrowIfDisabled();
            var map = GetMap(mapName);
            map.Enable();
            _currentMap = mapName;
        }

        /// <summary>禁用指定 Map。允许在输入已禁用时调用，用于清理映射状态。</summary>
        /// <param name="mapName">Map 名称。</param>
        public void DeactivateMap(string mapName)
        {
            ThrowIfDisposed();
            var map = GetMap(mapName);
            map.Disable();

            // 禁用期间关闭的 Map 不应在恢复输入时被重新打开。
            if (!InputEnabled)
                _restoreOnEnable.Remove(mapName);

            // 关掉的正是当前 Map，清空记录，避免 CurrentMap 指向一个未启用的映射。
            if (_currentMap == mapName)
                _currentMap = string.Empty;
        }

        /// <summary>切换到指定 Map，并禁用其余所有已启用的 Map。</summary>
        /// <remarks>这是 UI 与玩法输入互斥的关键：切换后旧 Map 不再接收任何输入。</remarks>
        /// <param name="mapName">目标 Map 名称。</param>
        /// <exception cref="InvalidOperationException">输入已禁用或 Map 不存在。</exception>
        public void SwitchMap(string mapName)
        {
            ThrowIfDisposed();
            ThrowIfDisabled();
            var target = GetMap(mapName);

            // 先关闭其他 Map 再启用目标：即便中途异常，也不会出现两个 Map 同时响应。
            foreach (var map in Actions.actionMaps)
            {
                if (map != target && map.enabled)
                    map.Disable();
            }
            target.Enable();
            _currentMap = mapName;
        }

        /// <summary>查找 Action；找不到时抛异常，避免把 null 传播到调用方。</summary>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>找到的 Action。</returns>
        /// <exception cref="InvalidOperationException">Action 不存在。</exception>
        public InputAction FindAction(string actionName)
        {
            ThrowIfDisposed();

            // throwIfNotFound 已保证非 null；这里的 ?? 只是为了让可空分析器满意，同时兜住异常实现。
            return Actions.FindAction(actionName, throwIfNotFound: true)
               ?? throw new InvalidOperationException($"Input action '{actionName}' was not found.");
        }

        /// <summary>读取 Action 当前值。</summary>
        /// <typeparam name="T">值类型。</typeparam>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>当前值；Action 未启用时通常是 default。</returns>
        public T ReadValue<T>(string actionName) where T : struct => FindAction(actionName).ReadValue<T>();

        /// <summary>判断 Action 是否在本帧按下。</summary>
        /// <remarks>
        /// 同时检查 pressed 与 performed 两个信号：带 Hold/Tap 等交互的 Action，
        /// performed 可能在 pressed 边沿之后的某一帧才触发，只查 pressed 会漏掉这类输入。
        /// </remarks>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>本帧是否按下。</returns>
        public bool WasPressedThisFrame(string actionName)
        {
            var action = FindAction(actionName);
            return action.WasPressedThisFrame() || action.WasPerformedThisFrame();
        }

        /// <summary>判断 Action 是否在本帧松开。</summary>
        /// <param name="actionName">Action 名称。</param>
        /// <returns>本帧是否松开。</returns>
        public bool WasReleasedThisFrame(string actionName) => FindAction(actionName).WasReleasedThisFrame();

        /// <summary>每帧识别当前设备类别，并在变化时广播。</summary>
        /// <param name="deltaTime">帧时长；此处不使用。</param>
        public override void OnUpdate(float deltaTime)
        {
            if (_disposed)
                return;

            var scheme = DetectScheme();

            // 本帧没有任何设备更新：沿用最近的有效类别，避免 UI 提示在「无输入帧」反复切回 None。
            if (scheme == InputScheme.None)
                scheme = GetPersistentScheme();

            // 类别未变化则不发事件，减少订阅方的无谓刷新。
            if (scheme == _scheme)
                return;
            _scheme = scheme;

            // 只有非 None 才记住，保证粘滞回退永远指向真正用过的设备。
            if (scheme != InputScheme.None)
                _lastActiveScheme = scheme;
            else
                _lastActiveScheme = InputScheme.None;
            _events.Publish(new InputSchemeChanged(scheme));
        }

        /// <summary>释放服务：解绑 Tick，并把所有 Map 还原到构造时状态。</summary>
        public void Dispose()
        {
            // 幂等释放。
            if (_disposed)
                return;
            _disposed = true;
            _ticks.Unregister(this);

            var errors = new List<Exception>();
            foreach (var map in Actions.actionMaps)
            {
                try
                {
                    if (_initialMapStates.TryGetValue(map.name, out var enabled))
                    {
                        if (enabled)
                            map.Enable();
                        else
                            map.Disable();
                    }
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more input maps failed to restore their initial state.", errors);
        }

        /// <summary>按名称取 Map；不存在时抛异常。</summary>
        /// <param name="mapName">Map 名称。</param>
        /// <returns>找到的 Map。</returns>
        /// <exception cref="InvalidOperationException">Map 不存在。</exception>
        private InputActionMap GetMap(string mapName)
        {
            ThrowIfDisposed();
            return Actions.FindActionMap(mapName, throwIfNotFound: true)
               ?? throw new InvalidOperationException($"Input map '{mapName}' was not found.");
        }

        /// <summary>根据本帧是否有设备更新来识别设备类别。优先级：XR &gt; 手柄 &gt; 触屏 &gt; 键鼠。</summary>
        /// <returns>识别出的类别；本帧无任何设备输入时返回 <see cref="InputScheme.None"/>。</returns>
        private static InputScheme DetectScheme()
        {
            // XR 优先级最高：头显与手柄往往同时更新，避免被误判为普通手柄。
            var xrController = InputSystem.GetDevice<XRController>();
            if (xrController != null && xrController.wasUpdatedThisFrame)
                return InputScheme.XR;
            if (Gamepad.current != null && Gamepad.current.wasUpdatedThisFrame)
                return InputScheme.Gamepad;

            // 触屏先于键鼠：移动端平台可能同时上报鼠标模拟事件，触屏才是真实来源。
            if (Touchscreen.current != null && Touchscreen.current.wasUpdatedThisFrame)
                return InputScheme.Touchscreen;
            if ((Keyboard.current != null && Keyboard.current.wasUpdatedThisFrame) ||
                (Mouse.current != null && Mouse.current.wasUpdatedThisFrame))
                return InputScheme.KeyboardMouse;
            return InputScheme.None;
        }

        /// <summary>在无输入帧给出「粘滞」的设备类别；设备已拔出时自动降级。</summary>
        /// <returns>仍然存在的最近设备类别；退无可退时返回 None。</returns>
        private InputScheme GetPersistentScheme()
        {
            // 每个分支都同时校验「上次是什么」和「设备是否还在」，热插拔后不会保留已拔掉的设备。
            if (_lastActiveScheme == InputScheme.XR && InputSystem.GetDevice<XRController>() != null)
                return InputScheme.XR;
            if (_lastActiveScheme == InputScheme.Gamepad && Gamepad.current != null)
                return InputScheme.Gamepad;
            if (_lastActiveScheme == InputScheme.Touchscreen && Touchscreen.current != null)
                return InputScheme.Touchscreen;
            if (_lastActiveScheme == InputScheme.KeyboardMouse && (Keyboard.current != null || Mouse.current != null))
                return InputScheme.KeyboardMouse;

            // 桌面平台没有手柄时，键鼠是最合理的默认值，即使还没产生输入。
            if (Keyboard.current != null || Mouse.current != null)
                return InputScheme.KeyboardMouse;
            return InputScheme.None;
        }

        /// <summary>输入已被禁用时抛出异常。</summary>
        /// <exception cref="InvalidOperationException">输入已禁用。</exception>
        private void ThrowIfDisabled()
        {
            if (!InputEnabled)
                throw new InvalidOperationException("Input is disabled.");
        }

        /// <summary>服务已释放时抛出异常。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(InputService));
        }
    }
}
