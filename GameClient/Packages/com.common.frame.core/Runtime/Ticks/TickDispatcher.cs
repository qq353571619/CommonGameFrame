#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// Tick 调度器。集中持有所有 <see cref="ITickable"/>，按 <see cref="ITickable.TickOrder"/> 升序分发四个阶段。
    /// 用单一调度器取代散落各处的 Unity <c>Update</c>，让执行顺序可控、可观测、可暂停。
    /// </summary>
    /// <remarks>
    /// 关键设计：分发期间对 <see cref="Register"/> / <see cref="Unregister"/> 采取「延迟到本帧分发结束」策略。
    /// 否则回调里增删自身会导致遍历集合被修改、抛 <see cref="InvalidOperationException"/>，
    /// 这也是 Unity 里「在 Update 中销毁对象」最容易踩的坑。
    /// </remarks>
    public sealed class TickDispatcher : ITickable
    {
        /// <summary>保护三个列表的同步锁。分发过程中后台线程可能来注册。</summary>
        private readonly object _gate = new();

        /// <summary>已注册对象，按 TickOrder 保持有序。</summary>
        private readonly List<ITickable> _tickables = new();

        /// <summary>分发用的快照，复用同一个 List 避免每帧分配。</summary>
        private readonly List<ITickable> _snapshot = new();

        /// <summary>分发期间被推迟的增删操作，分发结束后统一应用。</summary>
        private readonly List<PendingChange> _pending = new();

        /// <summary>是否正在分发。为 true 时注册/注销只入队，不动主列表。</summary>
        private bool _dispatching;

        /// <summary>注册一个可 Tick 对象。重复注册会被忽略。</summary>
        public void Register(ITickable tickable)
        {
            if (tickable == null)
                throw new ArgumentNullException(nameof(tickable));

            lock (_gate)
            {
                // 正在分发中，改动主列表会破坏 foreach 遍历，先记下来。
                if (_dispatching)
                {
                    _pending.Add(new PendingChange(tickable, add: true));
                    return;
                }

                // Contains 走引用比较，同一个实例重复注册会被过滤。
                if (!_tickables.Contains(tickable))
                {
                    _tickables.Add(tickable);

                    // 每次插入后重排，保证 TickOrder 始终有序。
                    _tickables.Sort(static (left, right) => left.TickOrder.CompareTo(right.TickOrder));
                }
            }
        }

        /// <summary>注销一个可 Tick 对象。</summary>
        public void Unregister(ITickable tickable)
        {
            lock (_gate)
            {
                // 同样推迟到分发结束后处理。
                if (_dispatching)
                {
                    _pending.Add(new PendingChange(tickable, add: false));
                    return;
                }
                _tickables.Remove(tickable);
            }
        }

        /// <summary>分发一个 Tick 阶段。</summary>
        /// <param name="phase">要分发的阶段。</param>
        /// <param name="deltaTime">该阶段的时长（不受缩放阶段传真实时长）。</param>
        public void Dispatch(TickPhase phase, float deltaTime)
        {
            // 锁内只做一件事：把主列表拷进快照并置分发标记。拷贝完之后主列表可以自由修改，遍历的是快照。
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
                        // 按阶段分发。用 switch 而非多态，是因为每个 Tickable 四个回调都走同一条路径，
                        // 这里集中判断比让每个对象自己想办法过滤阶段更清楚。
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
                        // 单个对象报错不能中断整帧，否则一个 bug 会让所有系统停摆。
                        Debug.LogException(exception);
                    }
                }
            }
            finally
            {
                // 无论是否异常，都必须清掉分发标记并应用挂起的增删，否则调度器会永久卡在「分发中」状态。
                lock (_gate)
                {
                    _dispatching = false;

                    // 按登记顺序应用：先增后删，与调用顺序一致。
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

                    // 一次性重排，避免逐个插入时反复排序。
                    _tickables.Sort(static (left, right) => left.TickOrder.CompareTo(right.TickOrder));
                }
            }
        }

        /// <summary>
        /// 极小值，保证调度器自身若被注册到外层循环时最先执行。
        /// 四个回调均为空实现：调度器只负责分发，不参与实际逻辑。
        /// </summary>
        public int TickOrder => int.MinValue;
        public void OnPreUpdate(float deltaTime) { }
        public void OnUpdate(float deltaTime) { }
        public void OnLateUpdate(float deltaTime) { }
        public void OnTimeUnscaled(float unscaledDeltaTime) { }

        /// <summary>被推迟的一次增删操作。</summary>
        private readonly struct PendingChange
        {
            public PendingChange(ITickable tickable, bool add)
            {
                Tickable = tickable;
                Add = add;
            }

            /// <summary>目标对象。</summary>
            public ITickable Tickable { get; }

            /// <summary>true 注册，false 注销。</summary>
            public bool Add { get; }
        }
    }
}
