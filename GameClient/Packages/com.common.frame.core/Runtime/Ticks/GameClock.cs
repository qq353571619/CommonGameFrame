#nullable enable

using UnityEngine;

namespace Frame.Core
{
    public sealed class GameClock : Tickable
    {
        public float DeltaTime { get; private set; }
        public float UnscaledDeltaTime { get; private set; }
        public double TotalTime { get; private set; }
        public double UnscaledTime { get; private set; }
        public bool IsPaused { get; private set; }

        private float _timeScaleBeforePause = 1f;

        public override int TickOrder => -1000;

        public override void OnPreUpdate(float deltaTime)
        {
            DeltaTime = IsPaused ? 0f : deltaTime;
            if (!IsPaused)
                TotalTime += deltaTime;
        }

        public override void OnTimeUnscaled(float unscaledDeltaTime)
        {
            UnscaledDeltaTime = unscaledDeltaTime;
            UnscaledTime += unscaledDeltaTime;
        }

        public void SetPaused(bool paused)
        {
            if (IsPaused == paused)
                return;
            if (paused)
            {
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

        public void SetTimeScale(float timeScale)
        {
            if (timeScale < 0f)
                throw new System.ArgumentOutOfRangeException(nameof(timeScale));
            _timeScaleBeforePause = timeScale;
            if (!IsPaused)
                Time.timeScale = timeScale;
        }
    }
}
