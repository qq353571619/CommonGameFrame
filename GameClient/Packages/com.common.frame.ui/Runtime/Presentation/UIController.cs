#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.UI
{
    /// <summary>
    /// 视图控制器基类：与 <see cref="MVPPresenter{TView}"/> 的机制完全相同，语义定位不同。
    /// </summary>
    /// <remarks>
    /// 两个类的存在不是为了提供两种实现，而是为了给两种分层意图各自一个合适的名字：
    /// <list type="bullet">
    /// <item><see cref="MVPPresenter{TView}"/>：Presenter 主动改写 View，View 保持被动（Passive View）。</item>
    /// <item><see cref="UIController{TView}"/>：Controller 更偏向「分发输入、协调多个模型」，视图本身可以有自己的行为。</item>
    /// </list>
    /// 机械部分（绑定、订阅登记、逆序释放、失败回滚）完全一致，因此实现上保持同一套代码 ——
    /// 两个类各自独立而不是一个继承另一个，是为了让二者的生命周期可以分开演进（比如将来 Controller 增加命令路由），
    /// 而不必担心牵动另一个的语义。
    ///
    /// 管理资源的规则与 Presenter 相同：任何需要解绑的东西都必须通过 <see cref="Track"/> 登记，
    /// 不允许在 <see cref="OnAttach"/> 里直接订阅而不留句柄。
    /// </remarks>
    public abstract class UIController<TView> : IDisposable where TView : UIView
    {
        /// <summary>已登记的可释放订阅，释放时逆序处理。</summary>
        private readonly List<IDisposable> _subscriptions = new();

        /// <summary>是否已释放。</summary>
        private bool _disposed;

        /// <summary>当前绑定的视图。未附加时等于 null，但类型上不可空，由 <see cref="Attach"/> 保证使用前提。</summary>
        protected TView View { get; private set; } = default!;

        /// <summary>
        /// 绑定视图并执行 <see cref="OnAttach"/>。
        /// </summary>
        /// <param name="view">要绑定的视图。</param>
        /// <exception cref="ArgumentNullException"><paramref name="view"/> 为 null。</exception>
        /// <exception cref="ObjectDisposedException">控制器已释放。</exception>
        /// <exception cref="InvalidOperationException">控制器已绑定过视图。</exception>
        /// <remarks>
        /// 失败时先断开 <see cref="View"/> 再释放订阅：订阅的清理逻辑常常会反向读取视图，
        /// 让它们看到「已未附加」的状态，可以避免在回滚过程中操作一个即将作废的绑定。
        /// </remarks>
        public void Attach(TView view)
        {
            if (view == null)
                throw new ArgumentNullException(nameof(view));
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIController<TView>));
            if (!ReferenceEquals(View, null))
                throw new InvalidOperationException("The controller is already attached.");

            View = view;
            try
            {
                OnAttach();
            }
            catch (Exception exception)
            {
                var errors = new List<Exception> { exception };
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
                ThrowErrors(errors, "The controller failed to attach and was rolled back.");
            }
        }

        /// <summary>
        /// 登记一个在控制器释放时一并释放的订阅。
        /// </summary>
        /// <param name="subscription">可释放对象。</param>
        /// <exception cref="ArgumentNullException"><paramref name="subscription"/> 为 null。</exception>
        /// <exception cref="ObjectDisposedException">控制器已释放。</exception>
        /// <remarks>
        /// 不做去重，因此登记的对象必须自身幂等；
        /// 在 Dispose 之后登记会直接抛异常，而不是收下一个永远不会被释放的对象。
        /// </remarks>
        protected void Track(IDisposable subscription)
        {
            if (subscription == null)
                throw new ArgumentNullException(nameof(subscription));
            if (_disposed)
                throw new ObjectDisposedException(nameof(UIController<TView>));
            _subscriptions.Add(subscription);
        }

        /// <summary>
        /// 释放控制器：执行 <see cref="OnDetach"/> 并逆序释放全部订阅。
        /// </summary>
        /// <exception cref="AggregateException">多个清理步骤失败。</exception>
        /// <remarks>
        /// 幂等。先 <c>OnDetach</c> 后释放订阅，理由同 Presenter：子类的收尾动作可能依赖订阅仍然有效。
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
            ThrowErrors(errors, "One or more controller resources failed to dispose.");
        }

        /// <summary>统一抛出收集到的异常：单个原样抛，多个聚合。</summary>
        /// <param name="errors">异常列表。</param>
        /// <param name="message">聚合说明。</param>
        private static void ThrowErrors(List<Exception> errors, string message)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException(message, errors);
        }

        /// <summary>视图已绑定后调用。在这里完成控件绑定与输入分发注册。</summary>
        protected virtual void OnAttach() { }

        /// <summary>释放前调用。在这里停止仍在进行中的动作。</summary>
        protected virtual void OnDetach() { }
    }
}
