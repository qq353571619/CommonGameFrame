#nullable enable

using Frame.Core;

namespace Frame.Gameplay
{
    /// <summary>
    /// 游戏流程状态机的默认实现。维护当前状态与暂停快照，并在变更时广播事件、联动游戏时钟。
    /// </summary>
    /// <remarks>
    /// 状态机本身（<see cref="StateMachine{TState,TContext}"/>）只负责记录与回调，
    /// 所有跳转规则集中在本类里，避免「状态自己决定能去哪」导致规则散落。
    /// <para>
    /// 暂停不是独立分支，而是「记住来源状态后进入 Paused」：这样恢复时能精确回到对局、主菜单或结算，
    /// 而不需要调用方自己保存上一个状态。
    /// </para>
    /// <para>
    /// 时钟联动：暂停时 <c>Clock.SetPaused(true)</c>，任何离开暂停态的进入操作都会先解除暂停，
    /// 保证不会出现「状态已恢复但时间仍冻结」的死锁。
    /// </para>
    /// </remarks>
    public sealed class GameFlowService : IGameFlowService
    {
        /// <summary>事件总线。</summary>
        private readonly IEventBus _events;

        /// <summary>底层状态机。状态对象本身无逻辑，仅用于承载当前状态。</summary>
        private readonly StateMachine<GameFlowState, GameFlowContext> _machine = new();

        /// <summary>当前状态。与状态机内部状态保持同步，便于高频读取时避免走状态机。</summary>
        private GameFlowState _state = GameFlowState.Boot;

        /// <summary>进入暂停前的状态，供 <see cref="Resume"/> 还原。</summary>
        private GameFlowState _stateBeforePause = GameFlowState.Gameplay;

        /// <summary>创建流程服务，并为每个枚举状态登记一个占位状态对象。</summary>
        /// <param name="events">事件总线。</param>
        public GameFlowService(IEventBus events)
        {
            _events = events;

            // 状态机要求先注册所有状态；这里用枚举全量注册，避免漏配导致 SetState 失败。
            foreach (var state in (GameFlowState[])System.Enum.GetValues(typeof(GameFlowState)))
                _machine.AddState(new FlowState(state));
        }

        /// <summary>当前流程状态。</summary>
        public GameFlowState State => _state;

        /// <summary>对局上下文。实例在服务生命周期内保持不变，内容可变。</summary>
        public GameFlowContext Context { get; } = new();

        /// <summary>进入指定状态。暂停态会转交给 <see cref="Pause"/> 处理。</summary>
        /// <param name="state">目标状态。</param>
        public void Enter(GameFlowState state)
        {
            // 统一入口：把「进入暂停」收敛到 Pause，保证 _stateBeforePause 一定被正确记录。
            if (state == GameFlowState.Paused)
            {
                Pause();
                return;
            }

            var previous = _state;

            // 同状态重复进入直接忽略，避免重复广播与重复触发订阅方逻辑。
            if (previous == state)
                return;

            // 任何离开暂停的跳转都要先恢复时钟，否则新状态会带着冻结的时间启动。
            if (previous == GameFlowState.Paused)
                CommonKernel.Instance.Clock.SetPaused(false);

            _machine.SetState(state, Context);
            _state = state;
            _events.Publish(new GameFlowChanged(previous, state));
        }

        /// <summary>暂停当前流程，记住来源状态并冻结游戏时钟。</summary>
        public void Pause()
        {
            // 已暂停则幂等返回，防止 _stateBeforePause 被覆盖成 Paused。
            if (State == GameFlowState.Paused)
                return;

            var previous = _state;
            _stateBeforePause = previous;
            _machine.SetState(GameFlowState.Paused, Context);
            _state = GameFlowState.Paused;

            // 先发事件再冻结时钟：订阅方在回调里仍能拿到正常的 deltaTime 来播放暂停动效。
            _events.Publish(new GameFlowChanged(previous, GameFlowState.Paused));
            CommonKernel.Instance.Clock.SetPaused(true);
        }

        /// <summary>从暂停恢复到暂停前的状态。</summary>
        public void Resume()
        {
            // 非暂停态调用无意义，直接忽略。
            if (State != GameFlowState.Paused)
                return;

            // 复用 Enter：它会负责解除时钟暂停并发出状态变更事件。
            Enter(_stateBeforePause);
        }

        /// <summary>填充对局上下文并进入对局状态。</summary>
        /// <param name="mode">对局模式。</param>
        /// <param name="playerId">玩家标识，不能为空白。</param>
        /// <param name="sessionId">会话标识；null 视为空字符串。</param>
        /// <exception cref="System.ArgumentException"><paramref name="playerId"/> 为空白。</exception>
        public void StartSession(GameMode mode, string playerId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(playerId))
                throw new System.ArgumentException("PlayerId is required.", nameof(playerId));

            // 先写上下文再切状态：状态事件订阅方读取 Context 时才能拿到本局的新值。
            Context.Mode = mode;
            Context.PlayerId = playerId;
            Context.SessionId = sessionId ?? string.Empty;
            Enter(GameFlowState.Gameplay);
        }

        /// <summary>
        /// 占位状态对象。四个回调均为空：流程副作用统一在 <see cref="GameFlowService"/> 里处理，
        /// 状态机只承担「当前处于哪个状态」的记录职责。
        /// </summary>
        private sealed class FlowState : IState<GameFlowState, GameFlowContext>
        {
            /// <summary>创建状态对象。</summary>
            /// <param name="id">对应的枚举值。</param>
            public FlowState(GameFlowState id) => Id = id;

            /// <summary>状态标识。</summary>
            public GameFlowState Id { get; }

            /// <summary>进入回调，无额外逻辑。</summary>
            /// <param name="context">对局上下文。</param>
            public void Enter(GameFlowContext context) { }

            /// <summary>离开回调，无额外逻辑。</summary>
            /// <param name="context">对局上下文。</param>
            public void Exit(GameFlowContext context) { }

            /// <summary>每帧更新回调，无额外逻辑。</summary>
            /// <param name="context">对局上下文。</param>
            /// <param name="deltaTime">帧时长。</param>
            public void Update(GameFlowContext context, float deltaTime) { }
        }
    }
}
