#nullable enable

using System;
using System.ComponentModel;
using System.Reflection;

namespace Frame.UI
{
    public sealed class UIViewModelBinding<T> : IDisposable
    {
        private readonly UIViewModel _source;
        private readonly PropertyInfo _property;
        private readonly Action<T> _apply;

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
                _apply((T)_property.GetValue(source)!);
            }
            catch
            {
                _source.PropertyChanged -= OnPropertyChanged;
                throw;
            }
        }

        public void Dispose() => _source.PropertyChanged -= OnPropertyChanged;

        private void OnPropertyChanged(object? sender, PropertyChangedEventArgs eventArgs)
        {
            if (eventArgs.PropertyName == null || eventArgs.PropertyName == _property.Name)
                _apply((T)_property.GetValue(_source)!);
        }
    }
}
