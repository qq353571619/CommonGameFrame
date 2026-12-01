#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.XR;

namespace Frame.Input
{
    public sealed class InputService : Tickable, IInputService, IDisposable
    {
        private readonly TickDispatcher _ticks;
        private readonly IEventBus _events;
        private readonly Dictionary<string, bool> _initialMapStates = new();
        private readonly HashSet<string> _restoreOnEnable = new();
        private string _currentMap = string.Empty;
        private InputScheme _scheme;
        private InputScheme _lastActiveScheme;
        private bool _disposed;

        public InputService(InputActionAsset? actions, TickDispatcher ticks, IEventBus events)
        {
            Actions = actions ?? throw new ArgumentNullException(nameof(actions));
            _ticks = ticks ?? throw new ArgumentNullException(nameof(ticks));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            foreach (var map in Actions.actionMaps)
            {
                _initialMapStates[map.name] = map.enabled;
                if (map.enabled)
                    _restoreOnEnable.Add(map.name);
            }
            ticks.Register(this);
        }

        public InputActionAsset Actions { get; }
        public InputScheme CurrentScheme => _scheme;
        public bool InputEnabled { get; private set; } = true;
        public string CurrentMap => _currentMap;
        public override int TickOrder => -500;

        public void SetInputEnabled(bool enabled)
        {
            ThrowIfDisposed();
            if (InputEnabled == enabled)
                return;
            if (!enabled)
            {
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

            foreach (var map in Actions.actionMaps)
            {
                if (_restoreOnEnable.Contains(map.name))
                    map.Enable();
            }
            InputEnabled = true;
        }

        public void ActivateMap(string mapName)
        {
            ThrowIfDisposed();
            ThrowIfDisabled();
            var map = GetMap(mapName);
            map.Enable();
            _currentMap = mapName;
        }

        public void DeactivateMap(string mapName)
        {
            ThrowIfDisposed();
            var map = GetMap(mapName);
            map.Disable();
            if (!InputEnabled)
                _restoreOnEnable.Remove(mapName);
            if (_currentMap == mapName)
                _currentMap = string.Empty;
        }

        public void SwitchMap(string mapName)
        {
            ThrowIfDisposed();
            ThrowIfDisabled();
            var target = GetMap(mapName);
            foreach (var map in Actions.actionMaps)
            {
                if (map != target && map.enabled)
                    map.Disable();
            }
            target.Enable();
            _currentMap = mapName;
        }

        public InputAction FindAction(string actionName)
        {
            ThrowIfDisposed();
            return Actions.FindAction(actionName, throwIfNotFound: true)
               ?? throw new InvalidOperationException($"Input action '{actionName}' was not found.");
        }

        public T ReadValue<T>(string actionName) where T : struct => FindAction(actionName).ReadValue<T>();

        public bool WasPressedThisFrame(string actionName)
        {
            var action = FindAction(actionName);
            return action.WasPressedThisFrame() || action.WasPerformedThisFrame();
        }

        public bool WasReleasedThisFrame(string actionName) => FindAction(actionName).WasReleasedThisFrame();

        public override void OnUpdate(float deltaTime)
        {
            if (_disposed)
                return;
            var scheme = DetectScheme();
            if (scheme == InputScheme.None)
                scheme = GetPersistentScheme();
            if (scheme == _scheme)
                return;
            _scheme = scheme;
            if (scheme != InputScheme.None)
                _lastActiveScheme = scheme;
            else
                _lastActiveScheme = InputScheme.None;
            _events.Publish(new InputSchemeChanged(scheme));
        }

        public void Dispose()
        {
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

        private InputActionMap GetMap(string mapName)
        {
            ThrowIfDisposed();
            return Actions.FindActionMap(mapName, throwIfNotFound: true)
               ?? throw new InvalidOperationException($"Input map '{mapName}' was not found.");
        }

        private static InputScheme DetectScheme()
        {
            var xrController = InputSystem.GetDevice<XRController>();
            if (xrController != null && xrController.wasUpdatedThisFrame)
                return InputScheme.XR;
            if (Gamepad.current != null && Gamepad.current.wasUpdatedThisFrame)
                return InputScheme.Gamepad;
            if (Touchscreen.current != null && Touchscreen.current.wasUpdatedThisFrame)
                return InputScheme.Touchscreen;
            if ((Keyboard.current != null && Keyboard.current.wasUpdatedThisFrame) ||
                (Mouse.current != null && Mouse.current.wasUpdatedThisFrame))
                return InputScheme.KeyboardMouse;
            return InputScheme.None;
        }

        private InputScheme GetPersistentScheme()
        {
            if (_lastActiveScheme == InputScheme.XR && InputSystem.GetDevice<XRController>() != null)
                return InputScheme.XR;
            if (_lastActiveScheme == InputScheme.Gamepad && Gamepad.current != null)
                return InputScheme.Gamepad;
            if (_lastActiveScheme == InputScheme.Touchscreen && Touchscreen.current != null)
                return InputScheme.Touchscreen;
            if (_lastActiveScheme == InputScheme.KeyboardMouse && (Keyboard.current != null || Mouse.current != null))
                return InputScheme.KeyboardMouse;
            if (Keyboard.current != null || Mouse.current != null)
                return InputScheme.KeyboardMouse;
            return InputScheme.None;
        }

        private void ThrowIfDisabled()
        {
            if (!InputEnabled)
                throw new InvalidOperationException("Input is disabled.");
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(InputService));
        }
    }
}
