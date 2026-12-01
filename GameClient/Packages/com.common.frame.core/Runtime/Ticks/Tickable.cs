#nullable enable

namespace Frame.Core
{
    /// <summary>
    /// Tick 阶段。对应 Unity 的 PlayerLoop 顺序，框架据此把更新拆成四段可独立调度的时机。
    /// </summary>
    public enum TickPhase
    {
        /// <summary>Update 之前。适合推进时钟、处理输入采样等「本帧一切逻辑的前提」。</summary>
        PreUpdate,

        /// <summary>主更新。绝大部分游戏逻辑应放在这里。</summary>
        Update,

        /// <summary>Update 之后。适合跟随逻辑（相机、UI 布局），此时本帧位置已全部确定。</summary>
        LateUpdate,

        /// <summary>不受 <c>Time.timeScale</c> 影响的更新。暂停时仍要跑的计时、动画、UI 提示放这里。</summary>
        TimeUnscaled
    }

    /// <summary>
    /// 可被 Tick 调度的对象契约。不想继承 <see cref="Tickable"/> 的类可直接实现本接口。
    /// </summary>
    public interface ITickable
    {
        /// <summary>同一阶段内的执行顺序，升序。值越小越先执行。</summary>
        int TickOrder { get; }

        /// <summary>PreUpdate 阶段回调。</summary>
        void OnPreUpdate(float deltaTime);

        /// <summary>Update 阶段回调。</summary>
        void OnUpdate(float deltaTime);

        /// <summary>LateUpdate 阶段回调。</summary>
        void OnLateUpdate(float deltaTime);

        /// <summary>不受时间缩放影响的阶段回调。</summary>
        void OnTimeUnscaled(float unscaledDeltaTime);
    }

    /// <summary>
    /// <see cref="ITickable"/> 的默认基类：所有回调都是空实现，只重写关心的阶段即可。
    /// </summary>
    public abstract class Tickable : ITickable
    {
        /// <summary>默认顺序为 0。</summary>
        public virtual int TickOrder { get; }

        /// <inheritdoc />
        public virtual void OnPreUpdate(float deltaTime) { }

        /// <inheritdoc />
        public virtual void OnUpdate(float deltaTime) { }

        /// <inheritdoc />
        public virtual void OnLateUpdate(float deltaTime) { }

        /// <inheritdoc />
        public virtual void OnTimeUnscaled(float unscaledDeltaTime) { }
    }
}
