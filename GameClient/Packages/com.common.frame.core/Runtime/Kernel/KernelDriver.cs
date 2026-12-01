#nullable enable

using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 内核驱动器：内核与 Unity 帧循环之间唯一的桥。
    /// 用运行期动态创建的隐藏 GameObject 承载，因此不依赖任何场景配置——哪怕玩家直接运行随机场景也能工作。
    /// </summary>
    /// <remarks>
    /// <see cref="DefaultExecutionOrder"/> 设为 -10000，保证它先于场景内所有 MonoBehaviour 执行，
    /// 这样业务脚本在 <c>Start</c>/<c>Update</c> 里读到的时钟数据就已经是本帧的最新值。
    /// </remarks>
    [DefaultExecutionOrder(-10000)]
    public sealed class KernelDriver : MonoBehaviour
    {
        /// <summary>单例引用。用于避免重复创建驱动器。</summary>
        private static KernelDriver? _instance;

        /// <summary>被驱动的内核。Detach 后会置空，此时 Update 直接空转。</summary>
        private CommonKernel? _kernel;

        /// <summary>
        /// 当前是否处于应用暂停态。Unity 的暂停与焦点是两个独立回调，
        /// 需要自己缓存暂停位，才能在焦点回调里报出完整状态。
        /// </summary>
        private bool _isPaused;

        /// <summary>挂载驱动器到内核。已存在则只切换绑定目标。</summary>
        internal static void Attach(CommonKernel kernel)
        {
            // 挂载必然发生在主线程，顺手完成主线程注册，给后续 Post 提供身份基准。
            MainThread.Initialize();

            // 已有实例（例如内核重启）：直接改绑，不重建 GameObject。
            if (_instance != null)
            {
                _instance._kernel = kernel;
                return;
            }

            var gameObject = new GameObject("[Frame.Kernel]");

            // 不显示在 Hierarchy、不参与场景保存：纯粹是运行时载体。
            gameObject.hideFlags = HideFlags.HideAndDontSave;

            // 只在运行时做跨场景保留；编辑模式下 DontDestroyOnLoad 会报错。
            if (Application.isPlaying)
                Object.DontDestroyOnLoad(gameObject);

            _instance = gameObject.AddComponent<KernelDriver>();
            _instance._kernel = kernel;
        }

        /// <summary>卸载驱动器。只有当前绑定的内核才有权卸载，防止旧内核误杀新驱动器。</summary>
        internal static void Detach(CommonKernel kernel)
        {
            // 引用比对：内核已重启并改绑时，旧内核的 Detach 应当被忽略。
            if (_instance == null || !ReferenceEquals(_instance._kernel, kernel))
                return;

            _instance._kernel = null;

            // 先取本地引用再清静态字段，避免销毁过程中回调再次进入。
            var instance = _instance;
            _instance = null;

            // 运行时用 Destroy（延迟到帧末），编辑模式必须用 DestroyImmediate，
            // 否则对象会一直留在编辑器里造成「幽灵驱动器」。
            if (Application.isPlaying)
                Object.Destroy(instance.gameObject);
            else
                Object.DestroyImmediate(instance.gameObject);
        }

        /// <summary>
        /// 每帧驱动 Tick 与主线程队列。四个阶段的顺序严格对应 Unity 的
        /// Update → LateUpdate → 渲染前 → 输出，其中主线程队列在渲染前泵一次。
        /// </summary>
        private void Update()
        {
            // 本地拷贝：分发过程中若发生 Detach，本次回调仍能安全走完。
            var kernel = _kernel;
            if (kernel == null)
                return;

            // 本帧时间只取一次，后续所有阶段共用同一组值，避免 Time 在同一帧内被改写导致不一致。
            var deltaTime = Time.deltaTime;
            var unscaledDeltaTime = Time.unscaledDeltaTime;

            // 每个阶段分发后都重新检查 IsRunning：某个阶段里可能触发了关闭流程。
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.PreUpdate, deltaTime);
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.Update, deltaTime);
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.LateUpdate, deltaTime);

            // 主线程队列在启动中也要泵：InitializeAsync 阶段就有 Post 过来的委托需要执行。
            if (kernel.State is KernelState.Bootstrapping or KernelState.Running or KernelState.Stopping)
                MainThread.Pump();

            // 不受缩放阶段放在最后，且只传真实时长——暂停时业务逻辑已停，但 UI 与计时仍需推进。
            if (kernel.IsRunning)
                kernel.Ticks.Dispatch(TickPhase.TimeUnscaled, unscaledDeltaTime);
        }

        /// <summary>应用切入/切出后台。缓存暂停位后连同焦点一起广播。</summary>
        private void OnApplicationPause(bool pauseState)
        {
            _isPaused = pauseState;
            _kernel?.PublishApplicationState(_isPaused, Application.isFocused);
        }

        /// <summary>窗口焦点变化。暂停位用缓存值，焦点用本次回调参数。</summary>
        private void OnApplicationFocus(bool hasFocus)
            => _kernel?.PublishApplicationState(_isPaused, hasFocus);

        /// <summary>对象销毁时清理静态引用，防止持有已销毁的 MonoBehaviour。</summary>
        private void OnDestroy()
        {
            // 只有自己仍是当前实例时才清空，避免把新实例的引用误清。
            if (_instance == this)
                _instance = null;
        }
    }
}
