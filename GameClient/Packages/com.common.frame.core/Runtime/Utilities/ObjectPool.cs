#nullable enable

using System;
using System.Collections.Generic;

namespace Frame.Core
{
    public sealed class ObjectPool<T> where T : class, new()
    {
        private readonly Func<T> _factory;
        private readonly Action<T>? _onReturn;
        private readonly Stack<T> _available;

        public int Count => _available.Count;

        public ObjectPool(Func<T>? factory = null, Action<T>? onReturn = null, int capacity = 16)
        {
            _factory = factory ?? (() => new T());
            _onReturn = onReturn;
            _available = new Stack<T>(capacity);
        }

        public T Rent()
            => _available.Count > 0 ? _available.Pop() : _factory();

        public void Return(T instance)
        {
            if (instance == null)
                return;
            _onReturn?.Invoke(instance);
            _available.Push(instance);
        }

        public void Clear() => _available.Clear();
    }
}
