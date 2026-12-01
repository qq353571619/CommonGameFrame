#nullable enable

using System;
using System.Collections.Generic;
using Frame.Core;
using UnityEngine;

namespace Frame.Rendering
{
    /// <summary>
    /// 相机注册表的默认实现：维护 Id → 相机的映射，并保证任意时刻至多一个相机处于启用状态。
    /// </summary>
    /// <remarks>
    /// 采用「注册表 + 单活动位」而非相机栈：活动相机被注销或销毁时，按注册序号回退到最早注册的存活相机。
    /// 这样主相机即便晚于临时相机注册，也能在临时相机退出后自然复位，不需要业务层记录层级。
    /// <para>
    /// 生命周期：随模块创建、随模块关闭释放。释放时会把每个相机的 <c>enabled</c> 还原为注册前的值，
    /// 避免框架卸载后场景里留下一个被强制禁用的相机。
    /// </para>
    /// <para>
    /// 易踩的坑：相机可能在外部被 <c>Destroy</c>，Unity 的伪空引用会让字段非 null 但对象已失效。
    /// 因此每次对外操作前都会先 <see cref="PruneDestroyedCameras"/>，再基于清理后的表做判断。
    /// </para>
    /// </remarks>
    public sealed class CameraService : Tickable, ICameraService, IDisposable
    {
        /// <summary>事件总线。活动相机变化时向外广播。</summary>
        private readonly IEventBus _events;

        /// <summary>Tick 调度器；可为 null，表示不参与每帧清理。</summary>
        private readonly TickDispatcher? _ticks;

        /// <summary>Id → 注册信息。用 Ordinal 比较，避免不同区域设置把不同字符串判为相等。</summary>
        private readonly Dictionary<string, CameraRegistration> _cameras = new(StringComparer.Ordinal);

        /// <summary>当前活动相机的 Id；空字符串表示没有活动相机。</summary>
        private string _activeId = string.Empty;

        /// <summary>单调递增的注册序号，用于在回退时找出最早注册的相机。</summary>
        private int _nextRegistrationOrder;

        /// <summary>是否已释放。释放后所有公开操作都应拒绝服务。</summary>
        private bool _disposed;

        /// <summary>不挂 Tick 的构造重载，便于测试或由外部手动驱动清理。</summary>
        /// <param name="events">事件总线。</param>
        public CameraService(IEventBus events)
            : this(events, null)
        {
        }

        /// <summary>创建相机服务，并在提供调度器时把自己挂上去做每帧清理。</summary>
        /// <param name="events">事件总线，不能为 null。</param>
        /// <param name="ticks">Tick 调度器；为 null 时不自动清理已销毁的相机。</param>
        /// <exception cref="ArgumentNullException"><paramref name="events"/> 为 null。</exception>
        public CameraService(IEventBus events, TickDispatcher? ticks)
        {
            // 构造后就会读写 Camera.enabled，先确认处于 Unity 主线程。
            EnsureMainThread();
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _ticks = ticks;

            // 注册后由 LateUpdate 兜底清理；放在晚更新阶段，避免误删本帧刚创建的相机。
            _ticks?.Register(this);
        }

        /// <summary>当前活动相机。服务已释放或无活动相机时返回 null。</summary>
        public Camera? MainCamera
        {
            get
            {
                // 释放后不再暴露任何 Unity 对象，防止调用方继续持有已失效引用。
                if (_disposed)
                    return null;
                return _activeId.Length == 0 ? null : Get(_activeId);
            }
        }

        /// <summary>当前活动相机的 Id；无活动相机时为空字符串。</summary>
        public string ActiveCameraId => _activeId;

        /// <summary>当前仍存活的已注册相机数量。</summary>
        /// <remarks>统计前会先清理被外部销毁的相机，返回的是「可用」数量而非「登记」数量。</remarks>
        public int RegisteredCameraCount
        {
            get
            {
                // 已释放时表已被清空，直接返回 0，避免触发 EnsureMainThread。
                if (_disposed)
                    return 0;
                PruneDestroyedCameras();
                return _cameras.Count;
            }
        }

        /// <summary>Tick 顺序。设得较晚，让相机切换发生在输入与玩法逻辑之后、渲染之前。</summary>
        public override int TickOrder => 1000;

        /// <summary>晚更新阶段执行清理，确保外部 Destroy 的相机能在下一帧前被移出注册表。</summary>
        /// <param name="deltaTime">本帧的真实时长；此处不使用。</param>
        public override void OnLateUpdate(float deltaTime)
        {
            if (!_disposed)
                PruneDestroyedCameras();
        }

        /// <summary>注册相机。Id 已存在时按「替换」语义处理；首个注册的相机会自动成为活动相机。</summary>
        /// <param name="id">唯一标识，不能为空白。</param>
        /// <param name="camera">要纳管的相机，不能为 null。</param>
        /// <exception cref="ArgumentException"><paramref name="id"/> 为空白。</exception>
        /// <exception cref="ArgumentNullException"><paramref name="camera"/> 为 null。</exception>
        /// <exception cref="InvalidOperationException">同一相机已用另一个 Id 注册过。</exception>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void Register(string id, Camera camera)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            if (camera == null)
                throw new ArgumentNullException(nameof(camera));

            PruneDestroyedCameras();

            // ---- 分支一：该 Id 已有登记，走替换流程 ----
            if (_cameras.TryGetValue(id, out var existing))
            {
                // 完全是同一个相机：只校准 enabled，避免重复替换破坏注册序号。
                if (ReferenceEquals(existing.Camera, camera))
                {
                    camera.enabled = _activeId == id;
                    return;
                }

                // 替换前先确认新相机没有以别的 Id 混进来，否则一个相机会有两条登记，启停会互相打架。
                EnsureCameraIsNotRegistered(camera, id);
                var wasActive = _activeId == id;
                var order = existing.Order;

                // 先把旧登记摘掉，保证后面 Add 不会因键重复而抛异常。
                _cameras.Remove(id);
                if (wasActive)
                {
                    // 旧相机正在渲染：先禁用，并把活动位临时清空，由后续 SetActive 统一接管。
                    existing.Camera.enabled = false;
                    _activeId = string.Empty;
                }
                else
                {
                    // 非活动相机：还原它注册前的开关状态，避免框架替调用方「保管」了不该保管的状态。
                    existing.Camera.enabled = existing.OriginalEnabled;
                }

                // 沿用旧序号，保证替换不会改变它在回退队列中的位置。
                var replacement = new CameraRegistration(camera, camera.enabled, order);
                _cameras.Add(id, replacement);
                if (wasActive)
                    SetActive(id);
                else
                    camera.enabled = false;
                return;
            }

            // ---- 分支二：全新登记 ----
            EnsureCameraIsNotRegistered(camera, id);
            var registration = new CameraRegistration(camera, camera.enabled, _nextRegistrationOrder++);
            _cameras.Add(id, registration);

            // 第一个相机没有竞争者，直接接管活动位；否则先禁用，等待显式 SetActive。
            if (_activeId.Length == 0)
                SetActive(id);
            else
                camera.enabled = false;
        }

        /// <summary>注销相机并恢复其注册前状态。注销活动相机时自动回退。</summary>
        /// <param name="id">要注销的标识；不存在时静默返回。</param>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public void Unregister(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            PruneDestroyedCameras();
            if (!_cameras.TryGetValue(id, out var registration))
                return;

            _cameras.Remove(id);

            // 注销的不是活动相机：只需还原它自己的开关状态，活动位不受影响。
            if (_activeId != id)
            {
                registration.Camera.enabled = registration.OriginalEnabled;
                return;
            }

            // 注销的是活动相机：找一个最早注册的存活相机顶替，尽量维持「总有画面」。
            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                registration.Camera.enabled = false;
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
                return;
            }

            // 没有可回退的相机：还原旧相机，进入无活动相机状态，并广播「无相机」。
            registration.Camera.enabled = registration.OriginalEnabled;
            _activeId = string.Empty;
            _events.Publish(new ActiveCameraChanged(id, null));
        }

        /// <summary>按 Id 取相机；不存在或已被销毁时返回 null。</summary>
        /// <param name="id">相机标识。</param>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        public Camera? Get(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            if (!_cameras.TryGetValue(id, out var registration))
                return null;

            // Unity 对象被 Destroy 后引用仍在，但 == null 为真，需要显式判空后再返回。
            if (registration.Camera != null)
                return registration.Camera;

            // 命中一条失效登记：顺手清掉，并回退到当前活动相机，保证返回值仍是「可渲染」的相机。
            RemoveDestroyedRegistration(id);
            return _activeId.Length == 0 ? null : _cameras[_activeId].Camera;
        }

        /// <summary>切换活动相机：启用目标、禁用其余，并在真正变化时广播事件。</summary>
        /// <param name="id">目标相机标识，必须已注册。</param>
        /// <exception cref="InvalidOperationException"><paramref name="id"/> 未注册或对应相机已销毁。</exception>
        public void SetActive(string id)
        {
            EnsureMainThread();
            ThrowIfDisposed();
            ValidateId(id);
            PruneDestroyedCameras();
            if (!_cameras.TryGetValue(id, out var registration) || registration.Camera == null)
                throw new InvalidOperationException($"Camera '{id}' is not registered.");

            // 只有 Id 真的改变才发事件：重复 SetActive 同一相机属于幂等调用，不应制造噪音。
            var changed = _activeId != id;
            ActivateCore(id);
            if (changed)
                _events.Publish(new ActiveCameraChanged(id, registration.Camera));
        }

        /// <summary>清理所有已被外部销毁的相机登记；若活动相机也在其中则触发回退。</summary>
        /// <remarks>本方法可从属性 getter 调用，因此不能在无销毁项时产生额外分配。</remarks>
        public void PruneDestroyedCameras()
        {
            EnsureMainThread();
            ThrowIfDisposed();

            // 延迟分配列表：绝大多数帧没有失效相机，避免每帧 new List。
            List<string>? destroyed = null;
            foreach (var pair in _cameras)
            {
                if (pair.Value.Camera != null)
                    continue;
                (destroyed ??= new List<string>()).Add(pair.Key);
            }

            if (destroyed == null)
                return;

            // 先收集再删除：不能在遍历字典的过程中修改它。
            foreach (var id in destroyed)
                _cameras.Remove(id);

            // 活动相机没被清理，或本来就没有活动相机：结束。
            if (_activeId.Length == 0 || !destroyed.Contains(_activeId))
                return;

            var previousId = _activeId;
            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
            }
            else
            {
                _activeId = string.Empty;
                _events.Publish(new ActiveCameraChanged(previousId, null));
            }
        }

        /// <summary>释放服务：还原所有相机的开关状态、清空注册表并解绑 Tick。</summary>
        /// <remarks>释放过程收集全部异常，最后统一抛出，确保不会因为一个相机失败而漏还原其他相机。</remarks>
        public void Dispose()
        {
            EnsureMainThread();

            // 幂等：重复释放直接返回。
            if (_disposed)
                return;
            _disposed = true;

            var errors = new List<Exception>();
            foreach (var registration in _cameras.Values)
            {
                try
                {
                    if (registration.Camera != null)
                        registration.Camera.enabled = registration.OriginalEnabled;
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            var previousId = _activeId;
            _cameras.Clear();
            _activeId = string.Empty;
            try
            {
                _ticks?.Unregister(this);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 只有在确实存在过活动相机时才广播，避免空事件污染订阅方。
            if (previousId.Length > 0)
                _events.Publish(new ActiveCameraChanged(previousId, null));
            ThrowErrors(errors);
        }

        /// <summary>移除一条已失效的登记；若它正是活动相机，则执行回退。</summary>
        /// <param name="id">失效登记的 Id。</param>
        private void RemoveDestroyedRegistration(string id)
        {
            // 不存在或不是活动相机：删掉即可，无需回退。
            if (!_cameras.Remove(id, out _) || _activeId != id)
                return;

            var previousId = _activeId;
            if (TryGetFallback(out var fallbackId, out var fallback))
            {
                ActivateCore(fallbackId);
                _events.Publish(new ActiveCameraChanged(fallbackId, fallback.Camera));
            }
            else
            {
                _activeId = string.Empty;
                _events.Publish(new ActiveCameraChanged(previousId, null));
            }
        }

        /// <summary>挑选回退相机：注册序号最小且仍存活的相机。</summary>
        /// <param name="id">回退相机的 Id；没有候选时为空字符串。</param>
        /// <param name="registration">回退相机的注册信息；没有候选时为 null。</param>
        /// <returns>是否找到可用的回退相机。</returns>
        private bool TryGetFallback(out string id, out CameraRegistration registration)
        {
            id = string.Empty;
            registration = null!;
            var order = int.MaxValue;
            foreach (var pair in _cameras)
            {
                // 跳过已销毁的，以及序号不比当前候选更早的。
                if (pair.Value.Camera == null || pair.Value.Order >= order)
                    continue;
                order = pair.Value.Order;
                id = pair.Key;
                registration = pair.Value;
            }
            return id.Length > 0;
        }

        /// <summary>把指定 Id 设为活动相机：仅启用它，禁用其余所有存活相机。</summary>
        /// <param name="id">目标相机 Id。</param>
        private void ActivateCore(string id)
        {
            foreach (var pair in _cameras)
            {
                if (pair.Value.Camera != null)
                    pair.Value.Camera.enabled = pair.Key == id;
            }
            _activeId = id;
        }

        /// <summary>确保同一相机没有被登记在另一个 Id 下。</summary>
        /// <param name="camera">待检查的相机。</param>
        /// <param name="id">它即将使用的 Id；与自身 Id 相同的旧登记会被忽略。</param>
        /// <exception cref="InvalidOperationException">相机已被另一个 Id 占用。</exception>
        private void EnsureCameraIsNotRegistered(Camera camera, string id)
        {
            foreach (var pair in _cameras)
            {
                if (pair.Key != id && ReferenceEquals(pair.Value.Camera, camera))
                    throw new InvalidOperationException($"Camera is already registered as '{pair.Key}'.");
            }
        }

        /// <summary>校验相机 Id 非空白。</summary>
        /// <param name="id">待校验的 Id。</param>
        /// <exception cref="ArgumentException"><paramref name="id"/> 为 null、空或纯空白。</exception>
        private static void ValidateId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentException("Camera identifier cannot be empty.", nameof(id));
        }

        /// <summary>已释放时抛出异常，统一服务关闭后的行为。</summary>
        /// <exception cref="ObjectDisposedException">服务已释放。</exception>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(CameraService));
        }

        /// <summary>断言当前位于 Unity 主线程。</summary>
        /// <exception cref="InvalidOperationException">不在主线程。</exception>
        private static void EnsureMainThread()
        {
            if (!MainThread.IsMainThread)
                throw new InvalidOperationException("CameraService must be used on the Unity main thread.");
        }

        /// <summary>把释放阶段收集的异常按数量抛出：单个原样抛，多个聚合成 <see cref="AggregateException"/>。</summary>
        /// <param name="errors">收集到的异常列表。</param>
        private static void ThrowErrors(List<Exception> errors)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more cameras failed to restore during disposal.", errors);
        }

        /// <summary>一条相机登记：保存相机引用、注册前的开关状态与注册序号。</summary>
        private sealed class CameraRegistration
        {
            /// <summary>创建登记项。</summary>
            /// <param name="camera">被纳管的相机。</param>
            /// <param name="originalEnabled">注册前的 <c>enabled</c> 值，用于注销与释放时还原。</param>
            /// <param name="order">注册序号，越小越优先被选为回退相机。</param>
            public CameraRegistration(Camera camera, bool originalEnabled, int order)
            {
                Camera = camera;
                OriginalEnabled = originalEnabled;
                Order = order;
            }

            /// <summary>被纳管的相机。可能在外部被销毁，读取时需判空。</summary>
            public Camera Camera { get; }

            /// <summary>注册前的开关状态。</summary>
            public bool OriginalEnabled { get; }

            /// <summary>注册序号。</summary>
            public int Order { get; }
        }
    }
}
