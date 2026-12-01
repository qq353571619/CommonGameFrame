#nullable enable

using Frame.Core;

namespace Frame.Gameplay
{
    public sealed class GameFlowService : IGameFlowService
    {
        private readonly IEventBus _events;
        private readonly StateMachine<GameFlowState, GameFlowContext> _machine = new();
        private GameFlowState _state = GameFlowState.Boot;
        private GameFlowState _stateBeforePause = GameFlowState.Gameplay;

        public GameFlowService(IEventBus events)
        {
            _events = events;
            foreach (var state in (GameFlowState[])System.Enum.GetValues(typeof(GameFlowState)))
                _machine.AddState(new FlowState(state));
        }

        public GameFlowState State => _state;
        public GameFlowContext Context { get; } = new();

        public void Enter(GameFlowState state)
        {
            if (state == GameFlowState.Paused)
            {
                Pause();
                return;
            }
            var previous = _state;
            if (previous == state)
                return;
            if (previous == GameFlowState.Paused)
                CommonKernel.Instance.Clock.SetPaused(false);
            _machine.SetState(state, Context);
            _state = state;
            _events.Publish(new GameFlowChanged(previous, state));
        }

        public void Pause()
        {
            if (State == GameFlowState.Paused)
                return;
            var previous = _state;
            _stateBeforePause = previous;
            _machine.SetState(GameFlowState.Paused, Context);
            _state = GameFlowState.Paused;
            _events.Publish(new GameFlowChanged(previous, GameFlowState.Paused));
            CommonKernel.Instance.Clock.SetPaused(true);
        }

        public void Resume()
        {
            if (State != GameFlowState.Paused)
                return;
            Enter(_stateBeforePause);
        }

        public void StartSession(GameMode mode, string playerId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(playerId))
                throw new System.ArgumentException("PlayerId is required.", nameof(playerId));
            Context.Mode = mode;
            Context.PlayerId = playerId;
            Context.SessionId = sessionId ?? string.Empty;
            Enter(GameFlowState.Gameplay);
        }

        private sealed class FlowState : IState<GameFlowState, GameFlowContext>
        {
            public FlowState(GameFlowState id) => Id = id;
            public GameFlowState Id { get; }
            public void Enter(GameFlowContext context) { }
            public void Exit(GameFlowContext context) { }
            public void Update(GameFlowContext context, float deltaTime) { }
        }
    }
}
