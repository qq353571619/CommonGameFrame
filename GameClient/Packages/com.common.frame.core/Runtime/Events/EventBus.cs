#nullable enable

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using UnityEngine;

namespace Frame.Core
{
    /// <summary>
    /// 进程内事件总线。用于模块之间「一方广播、多方关心」的解耦通信，
    /// 避免为了一个通知就让两个模块互相持有引用。
    /// </summary>
    /// <remarks>
    /// 约束：事件类型必须是 <c>struct</c>。结构体按值传递，不会因为发布方后续修改而影响订阅方，
    /// 也不产生额外堆分配，适合每帧都可能触发的高频事件。
    /// </remarks>
    public interface IEventBus
    {
        /// <summary>订阅事件。返回的 <see cref="IDisposable"/> 被释放时自动退订。</summary>
        /// <typeparam name="T">事件数据类型，必须是结构体。</typeparam>
        /// <param name="handler">事件处理回调。</param>
        IDisposable Subscribe<T>(Action<T> handler) where T : struct;

        /// <summary>同步发布事件，按订阅顺序依次调用所有处理器。处理器内部抛出的异常会被捕获记录，不影响其余订阅者。</summary>
        /// <param name="eventData">事件内容，按值拷贝给每个订阅者。</param>
        void Publish<T>(T eventData) where T : struct;
    }

    /// <summary>
    /// 基于写时复制（copy-on-write）的线程安全事件总线实现。
    /// 订阅时整体替换处理器数组，发布时直接遍历快照，因此发布过程无需加锁。
    /// </summary>
    public sealed class EventBus : IEventBus, IDisposable
    {
        /// <summary>事件类型 → 处理器数组。数组本身不可变，变更靠整体替换。</summary>
        private readonly ConcurrentDictionary<Type, HandlerEntry[]> _handlers = new();

        /// <summary>订阅事件，返回可用于退订的句柄。</summary>
        public IDisposable Subscribe<T>(Action<T> handler) where T : struct
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            // 用 object 装箱的委托包一层，让不同泛型事件能存进同一张以 Type 为键的表。
            // 装箱只发生在发布时（结构体入参转 object），换取的是类型擦除后的统一存储。
            var entry = new HandlerEntry(value => handler((T)value));
            var eventType = typeof(T);

            // 写时复制：取出旧数组，追加后整体写回。ConcurrentDictionary 的重试机制保证并发安全。
            _handlers.AddOrUpdate(eventType, new[] { entry }, (_, current) => current.Append(entry).ToArray());

            // 退订句柄：本身也是线程安全的，重复 Dispose 不会出问题（见 Subscription 实现）。
            return new Subscription(() =>
            {
                while (true)
                {
                    if (!_handlers.TryGetValue(eventType, out var current))
                        return;

                    // 生成去掉目标处理器的新数组。
                    var updated = current.Where(value => !ReferenceEquals(value, entry)).ToArray();

                    // 乐观更新：若这期间别人改了数组，TryUpdate 失败则重来一轮。
                    if (_handlers.TryUpdate(eventType, updated, current))
                        return;
                }
            });
        }

        /// <summary>发布事件，同步调用所有订阅者。</summary>
        public void Publish<T>(T eventData) where T : struct
        {
            // 采样点：事件风暴往往是卡顿源头，单独标记便于在 Profiler 中定位。
            using var marker = PerformanceMarkers.EventPublish.Auto();

            // 没人订阅时直接返回，这是最常见的情况，省掉后续开销。
            if (!_handlers.TryGetValue(typeof(T), out var handlers))
                return;

            // 直接遍历数组快照：即便处理过程中有人订阅/退订，也不会破坏本次遍历。
            foreach (var handler in handlers)
            {
                try
                {
                    handler.Invoke(eventData);
                }
                catch (Exception exception)
                {
                    // 单个订阅者出错不得中断整条广播链，否则一个 UI 面板的 bug 会连带业务事件全部失效。
                    Debug.LogException(exception);
                }
            }
        }

        /// <summary>清空所有订阅。通常在框架整体销毁时调用。</summary>
        public void Dispose() => _handlers.Clear();

        /// <summary>类型擦除后的处理器包装，把 <c>Action&lt;T&gt;</c> 统一成 <c>Action&lt;object&gt;</c>。</summary>
        private sealed class HandlerEntry
        {
            private readonly Action<object> _invoke;
            public HandlerEntry(Action<object> invoke) => _invoke = invoke;
            public void Invoke(object value) => _invoke(value);
        }

        /// <summary>
        /// 退订句柄。用 Interlocked 交换把回调置空，保证多线程下重复 Dispose 只真正执行一次。
        /// </summary>
        private sealed class Subscription : IDisposable
        {
            private Action? _dispose;
            public Subscription(Action dispose) => _dispose = dispose;
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
