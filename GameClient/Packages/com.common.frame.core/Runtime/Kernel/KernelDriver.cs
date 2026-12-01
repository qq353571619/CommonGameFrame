#nullable enable

using UnityEngine;

namespace Frame.Core
{
    [DefaultExecutionOrder(-10000)]
    public sealed class KernelDriver : MonoBehaviour
    {
        private static KernelDriver? _instance;
        private CommonKernel? _kernel;
        private bool _isPaused;

        internal static void Attach(CommonKernel kernel)
        {
            MainThread.Initialize();
            if (_instance != null)
            {
                _instance._kernel = kernel;
                return;
            }

            var gameObject = new GameObject("[Frame.Kernel]");
            gameObject.hideFlags = HideFlags.HideAndDontSave;
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(gameObject);
            _instance = gameObject.AddComponent<KernelDriver>();
            _instance._kernel = kernel;
        }

        internal static void Detach(CommonKernel kernel)
        {
            if (_instance == null || !ReferenceEquals(_instance._kernel, kernel))
                return;
            _instance._kernel = null;
            var instance = _instance;
            _instance = null;
            if (Application.isPlaying)
                Object.Destroy(instance.gameObject);
            else
                Object.DestroyImmediate(instance.gameObject);
        }

        private void Update()
        {
            var kernel = _kernel;
            if (kernel == null)
                return;

            var deltaTime = Time.deltaTime;
            var unscaledDeltaTime = Time.unscaledDeltaTime;
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.PreUpdate, deltaTime);
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.Update, deltaTime);
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.LateUpdate, deltaTime);
            if (kernel.State is KernelState.Bootstrapping or KernelState.Running or KernelState.Stopping)
                MainThread.Pump();
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.TimeUnscaled, unscaledDeltaTime);
        }

        private void OnApplicationPause(bool pauseState)
        {
            _isPaused = pauseState;
            _kernel?.PublishApplicationState(_isPaused, Application.isFocused);
        }

        private void OnApplicationFocus(bool hasFocus)
            => _kernel?.PublishApplicationState(_isPaused, hasFocus);

        private void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }
    }
}
