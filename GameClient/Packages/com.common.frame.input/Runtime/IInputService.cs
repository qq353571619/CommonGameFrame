#nullable enable

using System.Threading;
using System.Threading.Tasks;
using UnityEngine.InputSystem;

namespace Frame.Input
{
    public enum InputScheme
    {
        None,
        KeyboardMouse,
        Gamepad,
        Touchscreen,
        XR
    }

    public interface IInputService
    {
        InputScheme CurrentScheme { get; }
        bool InputEnabled { get; }
        InputActionAsset Actions { get; }
        string CurrentMap { get; }
        void SetInputEnabled(bool enabled);
        void ActivateMap(string mapName);
        void DeactivateMap(string mapName);
        void SwitchMap(string mapName);
        InputAction FindAction(string actionName);
        T ReadValue<T>(string actionName) where T : struct;
        bool WasPressedThisFrame(string actionName);
        bool WasReleasedThisFrame(string actionName);
    }

    public readonly struct InputSchemeChanged
    {
        public InputSchemeChanged(InputScheme scheme) => Scheme = scheme;
        public InputScheme Scheme { get; }
    }
}
