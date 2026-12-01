#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Core
{
    public interface IState<TState, in TContext> where TState : notnull
    {
        TState Id { get; }
        void Enter(TContext context);
        void Exit(TContext context);
        void Update(TContext context, float deltaTime);
    }

    public sealed class StateMachine<TState, TContext> where TState : notnull
    {
        private readonly Dictionary<TState, IState<TState, TContext>> _states = new();
        private TState _currentId = default!;
        private IState<TState, TContext>? _current;
        private TContext _context = default!;

        public TState CurrentId => _currentId;
        public bool HasState => _current != null;

        public void AddState(IState<TState, TContext> state)
        {
            if (state == null)
                throw new ArgumentNullException(nameof(state));
            if (!_states.TryAdd(state.Id, state))
                throw new InvalidOperationException($"State '{state.Id}' is already registered.");
        }

        public void SetState(TState stateId, TContext context)
        {
            if (!_states.TryGetValue(stateId, out var next))
                throw new InvalidOperationException($"State '{stateId}' is not registered.");

            _current?.Exit(_context);
            _context = context;
            _currentId = stateId;
            _current = next;
            _current.Enter(_context);
        }

        public void Update(float deltaTime) => _current?.Update(_context, deltaTime);
    }
}
