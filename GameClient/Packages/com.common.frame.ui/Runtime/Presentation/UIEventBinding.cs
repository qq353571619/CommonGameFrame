#nullable enable

using System;
using System.Threading;

namespace Frame.UI
{
    /// <summary>
    /// 事件订阅的通用适配器：把「订阅/取消订阅」这一对裸委托包装成可释放对象。
    /// </summary>
    /// <remarks>
    /// 存在的理由很实际：C# 的 <c>event</c> 只给你 <c>+=</c> / <c>-=</c>，
    /// 而 Presenter / Controller 的 <c>Track</c> 机制需要拿到 <see cref="IDisposable"/>。
    /// 若没有一个统一适配，每个业务点都要手写一个小类，或者退化成「记住委托再手动解绑」，后者必然漏解绑。
    ///
    /// 之所以接收 <c>subscribe</c>/<c>unsubscribe</c> 两个委托而不是直接收一个 event，
    /// 是因为 C# 无法把 event 作为参数传递（只能传 <c>add</c>/<c>remove</c> 访问器的语义），
    /// 调用方写成 lambda 反而更直观：<c>Listen(h, x => Source.Changed += x, x => Source.Changed -= x)</c>。
    ///
    /// 关键不变量：<c>unsubscribe</c> 收到的一定是「当初订阅进去的那个委托实例」。
    /// 这也是为什么 <c>handler</c> 被原样捕获并复用 —— 若每次重新构造 lambda，<c>-=</c> 会静默失败，订阅永远留在事件上。
    /// </remarks>
    public static class UIEventBinding
    {
        /// <summary>
        /// 订阅一个事件并返回可释放句柄。
        /// </summary>
        /// <typeparam name="T">事件参数类型。</typeparam>
        /// <param name="handler">事件处理器。</param>
        /// <param name="subscribe">执行订阅的动作，接收处理器并挂到事件上。</param>
        /// <param name="unsubscribe">执行退订的动作，接收同一个处理器并从事件上摘下。</param>
        /// <returns>释放时执行退订的句柄。幂等。</returns>
        /// <exception cref="ArgumentNullException">任一参数为 null。</exception>
        /// <remarks>
        /// 订阅先执行、再构造句柄：若订阅本身抛异常，这里不会返回一个「看起来有效但其实没订上」的句柄，
        /// 避免调用方之后释放它时触发一次莫名其妙的退订。
        /// </remarks>
        public static IDisposable Listen<T>(Action<T> handler, Action<Action<T>> subscribe, Action<Action<T>> unsubscribe)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));
            if (subscribe == null)
                throw new ArgumentNullException(nameof(subscribe));
            if (unsubscribe == null)
                throw new ArgumentNullException(nameof(unsubscribe));

            subscribe(handler);
            return new Subscription(() => unsubscribe(handler));
        }

        /// <summary>
        /// 一次性订阅句柄。
        /// </summary>
        /// <remarks>
        /// 用「把委托字段换成 null」的方式实现幂等，而不是加锁或加布尔标志：
        /// <see cref="Interlocked.Exchange{T}(ref T, T)"/> 保证多线程同时 Dispose 时只有一个能拿到非 null 的原值并执行退订，
        /// 其余线程拿到的都是 null。这样即使句柄被重复释放（Presenter 回滚路径很容易发生），也不会重复退订。
        /// </remarks>
        private sealed class Subscription : IDisposable
        {
            /// <summary>退订动作。执行后置为 null，兼作「已释放」标记。</summary>
            private Action? _dispose;

            /// <summary>创建句柄。</summary>
            /// <param name="dispose">退订动作。</param>
            public Subscription(Action dispose) => _dispose = dispose;

            /// <summary>执行退订。重复调用只有第一次生效。</summary>
            public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
        }
    }
}
