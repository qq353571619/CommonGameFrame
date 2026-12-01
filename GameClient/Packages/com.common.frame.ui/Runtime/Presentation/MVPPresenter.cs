#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.UI
{
    /// <summary>
    /// MVP 的 Presenter 基类：把「视图」与「业务逻辑」之间的连接收拢到一个可完整释放的对象里。
    /// </summary>
    /// <remarks>
    /// 为什么需要这个基类，而不是让面板直接写业务：
    /// 面板是会被缓存复用的，一旦它自己订阅了事件总线或消息通道，就必须在正确时机解绑；
    /// 漏解绑会导致「旧面板仍然响应事件」，而这时它可能已经在池子里、甚至绑着另一个界面。
    /// Presenter 把「订阅」变成 <see cref="Track"/> 记录的受管资源，把「解绑」变成一次
    /// <see cref="Dispose"/> 的全量回收，从机制上消灭这类泄漏。
    ///
    /// 生命周期约束：
    /// <list type="bullet">
    /// <item>一个实例只能 <see cref="Attach"/> 一次。Presenter 绑定的是一份具体视图，换视图等于换实例。</item>
    /// <item>Attach 失败会回滚到「未附加」状态并释放已登记的订阅，因此可以安全重试。</item>
    /// <item>Dispose 之后 <see cref="View"/> 置空，再次访问会抛异常 —— 这是有意的，避免在销毁后继续操作视图。</item>
    /// </list>
    /// </remarks>
    public abstract class MVPPresenter<TView> : IDisposable where TView : UIView
    {
        /// <summary>已登记的可释放订阅。按登记顺序保存，释放时逆序处理。</summary>
        private readonly List<IDisposable> _subscriptions = new();

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>当前绑定的视图。</summary>
        /// <remarks>
        /// 用 <c>default!</c> 表示「尚未附加」：引用类型下等于 null，但类型系统上不是可空，
        /// 让子类里可以写成 <c>View.Foo</c> 而不必到处判空 —— 因为「已附加」是使用前提，由 Attach 保证。
        /// </remarks>
        protected TView View { get; private set; } = default!;

        /// <summary>
        /// 绑定视图并执行 <see cref="OnAttach"/>。
        /// </summary>
        /// <param name="view">要绑定的视图。</param>
        /// <exception cref="ArgumentNullException"><paramref name="view"/> 为 null。</exception>
        /// <exception cref="ObjectDisposedException">Presenter 已释放。</exception>
        /// <exception cref="InvalidOperationException">Presenter 已绑定过视图。</exception>
        /// <remarks>
        /// 失败回滚的设计要点：<see cref="View"/> 先被置为 null 再释放订阅，
        /// 因为订阅的释放逻辑（通常是委托回 Presenter 的某个方法）可能会读取 <see cref="View"/>，
        /// 若此时视图仍然有效，回滚过程中就会对「一个即将作废的绑定」做操作。
        ///
        /// 订阅逆序释放：与创建顺序相反，符合「后建立的依赖先解除」的一般规律，
        /// 例如先订阅数据源、再订阅数据源的过滤器，解除时自然应先解除过滤器。
        /// </remarks>
        public void Attach(TView view)
        {
            if (view == null)
                throw new ArgumentNullException(nameof(view));
            if (_disposed)
                throw new ObjectDisposedException(nameof(MVPPresenter<TView>));
            if (!ReferenceEquals(View, null))
                throw new InvalidOperationException("The presenter is already attached.");

            View = view;
            try
            {
                OnAttach();
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };

                // 先断开视图引用，让后续清理逻辑看到「未附加」的一致状态。
                View = default!;
                for (var index = _subscriptions.Count - 1; index >= 0; index--)
                {
                    try
                    {
                        _subscriptions[index].Dispose();
                    }
                    catch (Exception cleanupException)
                    {
                        errors.Add(cleanupException);
                    }
                }
                _subscriptions.Clear();
                ThrowErrors(errors, "The presenter failed to attach and was rolled back.");
            }
        }

        /// <summary>
        /// 登记一个需要在 Presenter 释放时一起释放的订阅。
        /// </summary>
        /// <param name="subscription">可释放对象，通常是事件订阅返回的句柄。</param>
        /// <exception cref="ArgumentNullException"><paramref name="subscription"/> 为 null。</exception>
        /// <exception cref="ObjectDisposedException">Presenter 已释放。</exception>
        /// <remarks>
        /// 必须在 <see cref="OnAttach"/> 期间调用。若在 Dispose 之后调用，说明业务逻辑持有的是已作废的 Presenter，
        /// 此时立刻抛异常比静默接受（那样永远不会被释放）更容易定位问题。
        /// 这里不做去重：重复登记同一个对象会在释放时被 Dispose 两次，
        /// 因此登记进来的订阅实现必须自身幂等（<see cref="UIEventBinding"/> 返回的订阅即满足这一点）。
        /// </remarks>
        protected void Track(IDisposable subscription)
        {
            if (subscription == null)
                throw new ArgumentNullException(nameof(subscription));
            if (_disposed)
                throw new ObjectDisposedException(nameof(MVPPresenter<TView>));
            _subscriptions.Add(subscription);
        }

        /// <summary>
        /// 释放 Presenter：执行 <see cref="OnDetach"/> 并释放全部登记的订阅。
        /// </summary>
        /// <exception cref="AggregateException">多个清理步骤失败。</exception>
        /// <remarks>
        /// 幂等：重复调用直接返回。先 <c>OnDetach</c> 再释放订阅，顺序不能反 ——
        /// 子类的 OnDetach 往往需要主动取消订阅之外的一些绑定（例如从数据源上摘掉监听），
        /// 若订阅已先行释放，那些操作可能作用在已经失效的源上。
        /// </remarks>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            var errors = new List<Exception>();
            try
            {
                OnDetach();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            for (var index = _subscriptions.Count - 1; index >= 0; index--)
            {
                try
                {
                    _subscriptions[index].Dispose();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }
            _subscriptions.Clear();
            View = default!;
            ThrowErrors(errors, "One or more presenter resources failed to dispose.");
        }

        /// <summary>统一抛出收集到的异常：单个原样抛（保留具体类型），多个聚合。</summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">聚合说明。</param>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>视图已绑定后调用。在这里完成控件绑定与全部事件订阅。</summary>
        protected virtual void OnAttach() { }

        /// <summary>释放前调用。在这里主动停止仍在进行中的异步操作。</summary>
        protected virtual void OnDetach() { }
    }
}
