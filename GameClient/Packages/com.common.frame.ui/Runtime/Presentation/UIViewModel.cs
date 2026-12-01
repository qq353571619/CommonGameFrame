#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Frame.UI
{
    /// <summary>
    /// 视图模型基类：一个只承载「可绑定状态」的普通对象，通过 <see cref="INotifyPropertyChanged"/> 通知变化。
    /// </summary>
    /// <remarks>
    /// 用 <see cref="INotifyPropertyChanged"/> 而不是自定义的变更事件体系，是为了让视图模型保持「零框架依赖」：
    /// 它不引用任何 UI 类型，因此可以在纯逻辑层单测里直接实例化，也可以被别的绑定技术复用。
    ///
    /// 这里刻意不做线程调度：变更通知是在调用 <see cref="SetProperty{T}"/> 的线程上同步发出的。
    /// 若业务在后台线程改属性，订阅方就会在后台线程被回调 —— 而 UI 更新必须在主线程。
    /// 因此约定：视图模型只允许在主线程修改。跨线程更新请先切回主线程，而不是在这里加锁或加调度队列，
    /// 那会把「什么时候刷新界面」这个决定权从业务手里拿走。
    /// </remarks>
    public abstract class UIViewModel : INotifyPropertyChanged
    {
        /// <summary>属性变更通知。订阅方通常是 <see cref="UIViewModelBinding{T}"/>。</summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// 设置字段并在值确实变化时发出通知。
        /// </summary>
        /// <typeparam name="T">属性类型。</typeparam>
        /// <param name="field">字段引用，直接写入。</param>
        /// <param name="value">新值。</param>
        /// <param name="propertyName">属性名，由编译器自动填入调用方的成员名。</param>
        /// <returns>值发生变化并已发出通知时返回 true；值相同返回 false。</returns>
        /// <remarks>
        /// 用 <see cref="EqualityComparer{T}.Default"/> 而不是 <c>Equals</c> 直调：
        /// 它对值类型走泛型特化、对 <c>IEquatable&lt;T&gt;</c> 走特化路径，避免装箱；
        /// 同时也是 <c>null</c> 安全的标准做法（<c>field.Equals(value)</c> 在 field 为 null 时会崩）。
        ///
        /// 「值相同不发通知」很重要：UI 绑定的 apply 动作往往不便宜（重算布局、重建文本），
        /// 若相等也通知，一个每帧写同值的属性就能把界面拖垮。
        ///
        /// <see cref="CallerMemberName"/> 让调用点只需写 <c>SetProperty(ref _x, value)</c>，
        /// 避免手写属性名导致的拼写错误 —— 拼错了不会报错，只会表现为「绑定永远不刷新」。
        /// </remarks>
        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
