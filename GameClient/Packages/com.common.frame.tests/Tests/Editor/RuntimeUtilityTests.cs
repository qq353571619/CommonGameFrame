#nullable enable

using System;
using Frame.Core;
using NUnit.Framework;

namespace Frame.Tests
{
    public sealed class RuntimeUtilityTests
    {
        private readonly struct ValueChanged
        {
            public ValueChanged(int value) => Value = value;
            public int Value { get; }
        }

        [Test]
        public void EventBusSupportsTypedUnsubscribe()
        {
            using var events = new EventBus();
            var received = 0;
            var subscription = events.Subscribe<ValueChanged>(_ => received++);
            events.Publish(new ValueChanged(1));
            subscription.Dispose();
            subscription.Dispose();
            events.Publish(new ValueChanged(2));

            Assert.AreEqual(1, received);
        }

        [Test]
        public void ObjectPoolReusesReturnedObjects()
        {
            var pool = new ObjectPool<object>();
            var first = pool.Rent();
            pool.Return(first);

            Assert.AreSame(first, pool.Rent());
        }

        [Test]
        public void TickRegistrationChangesApplyAfterCurrentDispatch()
        {
            var dispatcher = new TickDispatcher();
            var second = new Counter(1);
            var first = new Counter(0, () => dispatcher.Register(second));
            dispatcher.Register(first);

            dispatcher.Dispatch(TickPhase.Update, 0.016f);
            Assert.AreEqual(0, second.Updates);
            dispatcher.Dispatch(TickPhase.Update, 0.016f);
            Assert.AreEqual(1, second.Updates);
        }

        [Test]
        public void TickRemovalDuringDispatchTakesEffectNextDispatch()
        {
            var dispatcher = new TickDispatcher();
            var second = new Counter(1);
            var first = new Counter(0, () => dispatcher.Unregister(second));
            dispatcher.Register(first);
            dispatcher.Register(second);

            dispatcher.Dispatch(TickPhase.Update, 0.016f);
            Assert.AreEqual(1, second.Updates);
            dispatcher.Dispatch(TickPhase.Update, 0.016f);
            Assert.AreEqual(1, second.Updates);
        }

        [Test]
        public void GameClockSeparatesScaledAndUnscaledTime()
        {
            var clock = new GameClock();
            clock.OnPreUpdate(0.016f);
            clock.OnTimeUnscaled(0.016f);
            clock.SetPaused(true);
            try
            {
                clock.OnPreUpdate(0f);
                clock.OnTimeUnscaled(0.032f);
                Assert.AreEqual(0.016f, clock.TotalTime, 0.0001f);
                Assert.AreEqual(0.048f, clock.UnscaledTime, 0.0001f);
            }
            finally
            {
                clock.SetPaused(false);
            }
        }

        private sealed class Counter : Tickable
        {
            public int Updates { get; private set; }
            public override int TickOrder { get; }
            public Action? OnUpdateAction { get; }
            public Counter(int tickOrder = 0, Action? onUpdateAction = null)
            {
                TickOrder = tickOrder;
                OnUpdateAction = onUpdateAction;
            }
            public override void OnUpdate(float deltaTime)
            {
                Updates++;
                OnUpdateAction?.Invoke();
            }
        }
    }
}
