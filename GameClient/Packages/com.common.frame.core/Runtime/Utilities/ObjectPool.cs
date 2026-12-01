#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Core
{
    /// <summary>
    /// 泛型对象池。用于高频创建/销毁的小对象（消息体、列表包装、临时上下文）以压低 GC 压力。
    /// </summary>
    /// <remarks>
    /// 只做「取出-归还」的栈式复用，不限制容量、不做超时回收，也<b>不自动调用 Reset</b>。
    /// 状态清理交给构造时传入的 <c>onReturn</c> 回调，避免反射带来的开销。
    /// 注意：池不校验重复归还，同一个实例归还两次会拿到两个引用，需要调用方自行保证。
    /// </remarks>
    /// <typeparam name="T">被池化的引用类型，需具备无参构造作为兜底工厂。</typeparam>
    public sealed class ObjectPool<T> where T : class, new()
    {
        /// <summary>创建新实例的工厂。未显式传入时使用无参构造。</summary>
        private readonly Func<T> _factory;

        /// <summary>归还时的清理回调，用于重置字段、清空集合等。</summary>
        private readonly Action<T>? _onReturn;

        /// <summary>空闲实例栈。用栈而非队列，让最近归还的对象优先复用，缓存局部性更好。</summary>
        private readonly Stack<T> _available;

        /// <summary>当前空闲实例数量。调试与容量观测用。</summary>
        public int Count => _available.Count;

        /// <param name="factory">自定义工厂，可返回池化类型之外的派生实现；为 null 时用 <c>new T()</c>。</param>
        /// <param name="onReturn">归还时执行的状态重置回调，建议清空所有可变字段。</param>
        /// <param name="capacity">栈的初始容量，避免池预热阶段反复扩容。</param>
        public ObjectPool(Func<T>? factory = null, Action<T>? onReturn = null, int capacity = 16)
        {
            // 兜底工厂：调用方没提供就退回无参构造。
            _factory = factory ?? (() => new T());
            _onReturn = onReturn;
            _available = new Stack<T>(capacity);
        }

        /// <summary>取出一个实例：池中有空闲就复用，否则新建。</summary>
        public T Rent()
            => _available.Count > 0 ? _available.Pop() : _factory();

        /// <summary>归还实例。会先执行清理回调再入池。</summary>
        /// <param name="instance">要归还的实例；传入 null 会被忽略，便于在 finally 里安全调用。</param>
        public void Return(T instance)
        {
            // null 直接忽略：调用方常在 finally 中归还可能未成功创建的实例。
            if (instance == null)
                return;

            // 先重置状态再入池，保证下次 Rent 拿到的对象是干净的。
            _onReturn?.Invoke(instance);
            _available.Push(instance);
        }

        /// <summary>清空池。仅丢弃引用，不主动释放对象，常用于场景切换后释放内存。</summary>
        public void Clear() => _available.Clear();
    }
}
