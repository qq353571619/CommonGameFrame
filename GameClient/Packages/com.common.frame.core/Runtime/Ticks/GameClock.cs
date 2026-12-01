#nullable enable

using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 游戏时钟。作为 Tick 链路中最早执行的一环（<see cref="TickOrder"/> = -1000），
    /// 先把本帧时间快照算好，后面的逻辑再读它，避免各自去取 <c>Time.deltaTime</c> 出现不一致。
    /// </summary>
    /// <remarks>
    /// 同时封装了暂停与时间缩放：<c>Time.timeScale</c> 是全局状态，
    /// 谁都能改就会互相覆盖，统一收口到这里后，多次暂停/恢复也能还原到正确倍速。
    /// </remarks>
    public sealed class GameClock : Tickable
    {
        /// <summary>本帧受缩放影响的时长。暂停期间恒为 0。</summary>
        public float DeltaTime { get; private set; }

        /// <summary>本帧不受缩放影响的真实时长，暂停期间依然有值。</summary>
        public float UnscaledDeltaTime { get; private set; }

        /// <summary>累计游戏时间（秒），暂停期间不增长。用于玩法计时、冷却、Buff 时长。</summary>
        public double TotalTime { get; private set; }

        /// <summary>累计真实时间（秒），暂停期间照常增长。用于登录时长、埋点统计。</summary>
        public double UnscaledTime { get; private set; }

        /// <summary>当前是否处于暂停状态。</summary>
        public bool IsPaused { get; private set; }

        /// <summary>
        /// 暂停前的 timeScale。恢复时用它还原，避免把玩家设置的自定义倍速冲掉。
        /// </summary>
        private float _timeScaleBeforePause = 1f;

        /// <summary>最早执行，保证同一帧内其他 Tickable 读到的都是已更新过的时间。</summary>
        public override int TickOrder => -1000;

        /// <summary>推进游戏时间。暂停时 <see cref="DeltaTime"/> 归零，累计时间冻结。</summary>
        public override void OnPreUpdate(float deltaTime)
        {
            // 暂停时不推进：下游拿到 0 自然就静止了，无需每个系统各自判断暂停。
            DeltaTime = IsPaused ? 0f : deltaTime;
            if (!IsPaused)
                TotalTime += deltaTime;
        }

        /// <summary>推进真实时间。不受暂停影响。</summary>
        public override void OnTimeUnscaled(float unscaledDeltaTime)
        {
            UnscaledDeltaTime = unscaledDeltaTime;
            UnscaledTime += unscaledDeltaTime;
        }

        /// <summary>暂停或恢复游戏。</summary>
        /// <param name="paused">true 暂停，false 恢复。</param>
        public void SetPaused(bool paused)
        {
            // 状态未变化直接返回，避免把当前 timeScale 误存成「暂停前倍速」。
            if (IsPaused == paused)
                return;

            if (paused)
            {
                // 先把当前倍速记下来，再置 0。顺序不能反，否则存下来的就是 0。
                _timeScaleBeforePause = Time.timeScale;
                IsPaused = true;
                Time.timeScale = 0f;
            }
            else
            {
                IsPaused = false;
                Time.timeScale = _timeScaleBeforePause;
            }
        }

        /// <summary>设置时间缩放倍速。</summary>
        /// <param name="timeScale">倍速，必须 ≥ 0。</param>
        public void SetTimeScale(float timeScale)
        {
            // 负数会让 Unity 时间倒流，逻辑会全面崩坏，直接拒绝。
            if (timeScale < 0f)
                throw new System.ArgumentOutOfRangeException(nameof(timeScale));

            // 无论如何都记录下来，暂停结束后能还原成调用方设定的倍速。
            _timeScaleBeforePause = timeScale;

            // 暂停期间不写 Time.timeScale，否则会把 0 改掉导致「假暂停」。
            if (!IsPaused)
                Time.timeScale = timeScale;
        }
    }
}
