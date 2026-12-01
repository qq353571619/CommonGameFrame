#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Core
{
    public sealed class TickDispatcher : ITickable
    {
        private readonly object _gate = new();
        private readonly List<ITickable> _tickables = new();
        private readonly List<ITickable> _snapshot = new();
        private readonly List<PendingChange> _pending = new();
        private bool _dispatching;

        public void Register(ITickable tickable)
        {
            if (tickable == null)
                throw new ArgumentNullException(nameof(tickable));

            lock (_gate)
            {
                if (_dispatching)
                {
                    _pending.Add(new PendingChange(tickable, add: true));
                    return;
                }
                if (!_tickables.Contains(tickable))
                {
                    _tickables.Add(tickable);
                    _tickables.Sort(static (left, right) => left.TickOrder.CompareTo(right.TickOrder));
                }
            }
        }

        public void Unregister(ITickable tickable)
        {
            lock (_gate)
            {
                if (_dispatching)
                {
                    _pending.Add(new PendingChange(tickable, add: false));
                    return;
                }
                _tickables.Remove(tickable);
            }
        }

        public void Dispatch(TickPhase phase, float deltaTime)
        {
            lock (_gate)
            {
                _snapshot.Clear();
                _snapshot.AddRange(_tickables);
                _dispatching = true;
            }

            try
            {
                foreach (var tickable in _snapshot)
                {
                    try
                    {
                        switch (phase)
                        {
                            case TickPhase.PreUpdate: tickable.OnPreUpdate(deltaTime); break;
                            case TickPhase.Update: tickable.OnUpdate(deltaTime); break;
                            case TickPhase.LateUpdate: tickable.OnLateUpdate(deltaTime); break;
                            case TickPhase.TimeUnscaled: tickable.OnTimeUnscaled(deltaTime); break;
                        }
                    }
                    catch (Exception exception)
                    {
                        Debug.LogException(exception);
                    }
                }
            }
            finally
            {
                lock (_gate)
                {
                    _dispatching = false;
                    foreach (var change in _pending)
                    {
                        if (change.Add)
                        {
                            if (!_tickables.Contains(change.Tickable))
                                _tickables.Add(change.Tickable);
                        }
                        else
                        {
                            _tickables.Remove(change.Tickable);
                        }
                    }
                    _pending.Clear();
                    _tickables.Sort(static (left, right) => left.TickOrder.CompareTo(right.TickOrder));
                }
            }
        }

        public int TickOrder => int.MinValue;
        public void OnPreUpdate(float deltaTime) { }
        public void OnUpdate(float deltaTime) { }
        public void OnLateUpdate(float deltaTime) { }
        public void OnTimeUnscaled(float unscaledDeltaTime) { }

        private readonly struct PendingChange
        {
            public PendingChange(ITickable tickable, bool add)
            {
                Tickable = tickable;
                Add = add;
            }

            public ITickable Tickable { get; }
            public bool Add { get; }
        }
    }
}
