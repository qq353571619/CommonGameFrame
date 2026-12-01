#nullable enable

namespace Frame.Core
{
    public enum TickPhase
    {
        PreUpdate,
        Update,
        LateUpdate,
        TimeUnscaled
    }

    public interface ITickable
    {
        int TickOrder { get; }
        void OnPreUpdate(float deltaTime);
        void OnUpdate(float deltaTime);
        void OnLateUpdate(float deltaTime);
        void OnTimeUnscaled(float unscaledDeltaTime);
    }

    public abstract class Tickable : ITickable
    {
        public virtual int TickOrder { get; }
        public virtual void OnPreUpdate(float deltaTime) { }
        public virtual void OnUpdate(float deltaTime) { }
        public virtual void OnLateUpdate(float deltaTime) { }
        public virtual void OnTimeUnscaled(float unscaledDeltaTime) { }
    }
}
