#nullable enable

using System;
using System.ComponentModel;
using System.Reflection;

namespace Frame.UI
{
    /// <summary>
    /// 单向绑定：把视图模型上的某个属性变化，转成对视图的一次应用动作。
    /// </summary>
    /// <remarks>
    /// 采用「反射 + 委托」而不是表达式树或代码生成，原因是这里追求的是「少写代码」而不是「极限性能」：
    /// 一个界面的绑定数量通常在个位数到几十之间，反射读一次属性的开销远小于它触发的界面刷新本身。
    /// 用反射换来的好处是调用点极简：<c>new UIViewModelBinding&lt;string&gt;(vm, nameof(Vm.Title), t => label.text = t)</c>。
    ///
    /// 生命周期：构造即订阅并立刻应用一次当前值，<see cref="Dispose"/> 退订。
    /// 因此这个对象必须被登记到 Presenter / Controller 的 <c>Track</c> 里，否则视图销毁后仍会继续被回调。
    ///
    /// 线程约束：变更回调在「谁改属性谁触发」的线程上执行，因此与 <see cref="UIViewModel"/> 一样要求主线程。
    /// </remarks>
    public sealed class UIViewModelBinding<T> : IDisposable
    {
        /// <summary>数据源。</summary>
        private readonly UIViewModel _source;

        /// <summary>被绑定的属性元数据。缓存下来避免每次通知都重新查找。</summary>
        private readonly PropertyInfo _property;

        /// <summary>应用动作：把这个属性值写到视图上。</summary>
        private readonly Action<T> _apply;

        /// <summary>
        /// 创建绑定并立即同步一次当前值。
        /// </summary>
        /// <param name="source">数据源视图模型。</param>
        /// <param name="propertyName">要绑定的属性名。</param>
        /// <param name="apply">应用动作。</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> 或 <paramref name="apply"/> 为 null。</exception>
        /// <exception cref="ArgumentException">属性不存在，或类型与 <typeparamref name="T"/> 不完全一致。</exception>
        /// <remarks>
        /// 类型要求「完全一致」而不是「可赋值」：若允许协变，一个 <c>object</c> 泛型实参就能绑上任何属性，
        /// 看似灵活，实际上把类型错误推迟到了 apply 内部（比如强转失败），
        /// 不如在构造时就把「你写的泛型参数错了」直接报出来。
        ///
        /// 先订阅、再应用初始值：这两步的顺序保证「构造返回时，视图一定已经反映了模型的当前状态」，
        /// 调用方不需要额外调用一次刷新。但若初始应用失败，必须把订阅回滚，
        /// 否则会留下一个「没人持有、却仍然挂在事件上」的泄漏对象。
        /// </remarks>
        public UIViewModelBinding(UIViewModel source, string propertyName, Action<T> apply)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _property = source.GetType().GetProperty(propertyName)
                ?? throw new ArgumentException($"Property '{propertyName}' was not found.", nameof(propertyName));
            if (_property.PropertyType != typeof(T))
                throw new ArgumentException($"Property '{propertyName}' must have type {typeof(T).Name}.", nameof(propertyName));
            _apply = apply ?? throw new ArgumentNullException(nameof(apply));

            _source.PropertyChanged += OnPropertyChanged;
            try
            {
                // 用 ! 断言：属性类型已校验，且这里假定它是一个正常的可读属性（只写属性会在 GetValue 时抛异常，由 catch 处理）。
                _apply((T)_property.GetValue(source)!);
            }
            catch
            {
                // 构造失败的对象调用方拿不到，订阅必须在这里自己摘掉，否则就是永久泄漏。
                _source.PropertyChanged -= OnPropertyChanged;
                throw;
            }
        }

        /// <summary>
        /// 退订。
        /// </summary>
        /// <remarks>
        /// 不置位「已释放」标记：C# 的 <c>-=</c> 对不存在的委托是无害的空操作，
        /// 因此重复 Dispose 天然幂等，不需要额外状态（少一个状态就少一处可能写错的地方）。
        /// 代价是 Dispose 之后再收到通知也不会被拦住 —— 但退订之后本就不会再收到通知。
        /// </remarks>
        public void Dispose() => _source.PropertyChanged -= OnPropertyChanged;

        /// <summary>
        /// 属性变更回调：名字匹配（或未提供名字）时重新应用。
        /// </summary>
        /// <param name="sender">事件源。</param>
        /// <param name="eventArgs">变更参数。</param>
        /// <remarks>
        /// <c>PropertyName == null</c> 表示「所有属性都可能变了」（<c>INotifyPropertyChanged</c> 的约定，
        /// 也常见于 <c>string.Empty</c> 之外的某些实现），此时必须无条件刷新，否则会漏更新。
        /// 名字比较用 <c>==</c> 而非 <see cref="string.Equals(string, string)"/>：
        /// 属性名由 <see cref="System.Runtime.CompilerServices.CallerMemberNameAttribute"/> 生成，
        /// 与 <see cref="PropertyInfo.Name"/> 都是同一份内部化字符串，引用相等即可命中，省一次逐字符比较。
        /// </remarks>
        private void OnPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
        {
            if (eventArgs.PropertyName == null || eventArgs.PropertyName == _property.Name)
                _apply((T)_property.GetValue(_source)!);
        }
    }
}
