#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Core
{
    /// <summary>
    /// 状态契约。一个状态只管三件事：进入时初始化、退出时清理、每帧推进。
    /// </summary>
    /// <typeparam name="TState">状态标识类型（通常是枚举）。</typeparam>
    /// <typeparam name="TContext">状态机共享的上下文类型，用 <c>in</c> 修饰以允许协变、避免装箱拷贝。</typeparam>
    public interface IState<TState, in TContext> where TState : notnull
    {
        /// <summary>状态标识，与状态机中的注册键一致。</summary>
        TState Id { get; }

        /// <summary>进入该状态时调用，用于播放动画、初始化计时、显示 UI。</summary>
        void Enter(TContext context);

        /// <summary>离开该状态时调用，用于停止计时、清理临时资源。</summary>
        void Exit(TContext context);

        /// <summary>每帧推进。</summary>
        void Update(TContext context, float deltaTime);
    }

    /// <summary>
    /// 轻量有限状态机。只做状态登记与切换，不含自动转换条件——
    /// 何时切换由外部逻辑决定，避免把一套业务规则硬编进状态机里。
    /// </summary>
    /// <typeparam name="TState">状态标识类型。</typeparam>
    /// <typeparam name="TContext">上下文类型。</typeparam>
    public sealed class StateMachine<TState, TContext> where TState : notnull
    {
        /// <summary>状态标识 → 状态实例。</summary>
        private readonly Dictionary<TState, IState<TState, TContext>> _states = new();

        /// <summary>当前状态标识。未进入任何状态时为 <c>default</c>。</summary>
        private TState _currentId = default!;

        /// <summary>当前状态实例。null 表示尚未进入任何状态。</summary>
        private IState<TState, TContext>? _current;

        /// <summary>当前上下文。切换状态时整体替换。</summary>
        private TContext _context = default!;

        /// <summary>当前状态标识。</summary>
        public TState CurrentId => _currentId;

        /// <summary>是否已进入某个状态。</summary>
        public bool HasState => _current != null;

        /// <summary>登记一个状态。同一标识重复登记视为配置错误。</summary>
        public void AddState(IState<TState, TContext> state)
        {
            if (state == null)
                throw new ArgumentNullException(nameof(state));

            // TryAdd 失败说明 Id 冲突，静默覆盖会让调试变得极其困难。
            if (!_states.TryAdd(state.Id, state))
                throw new InvalidOperationException($"State '{state.Id}' is already registered.");
        }

        /// <summary>切换到指定状态。</summary>
        /// <param name="stateId">目标状态标识。</param>
        /// <param name="context">新的上下文，会替换掉旧上下文。</param>
        /// <remarks>
        /// 切换顺序严格为「旧状态 Exit → 更新上下文 → 新状态 Enter」。
        /// Exit 时传入的是旧上下文，因此旧状态能读到它退出前的数据。
        /// </remarks>
        public void SetState(TState stateId, TContext context)
        {
            if (!_states.TryGetValue(stateId, out var next))
                throw new InvalidOperationException($"State '{stateId}' is not registered.");

            // 先退出旧状态，且必须用旧的 _context —— 在改 _context 之前调用。
            _current?.Exit(_context);

            // 再更新上下文与当前状态指针。
            _context = context;
            _currentId = stateId;
            _current = next;

            // 最后进入新状态。
            _current.Enter(_context);
        }

        /// <summary>推进当前状态。未进入状态时安全空转。</summary>
        public void Update(float deltaTime) => _current?.Update(_context, deltaTime);
    }
}
