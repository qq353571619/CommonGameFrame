#nullable enable

using System;

namespace Frame.UI
{
    public sealed class UIComponentFactory
    {
        public T Bind<T>(UIView parent, IUIViewHost host, Func<T>? create = null) where T : UIComponent
        {
            if (parent == null)
                throw new ArgumentNullException(nameof(parent));
            if (host == null)
                throw new ArgumentNullException(nameof(host));

            var component = create?.Invoke() ?? Activator.CreateInstance<T>();
            component.ComponentFactory = this;
            try
            {
                component.Attach(host);
                parent.AddChild(component);
                return component;
            }
            catch (Exception exception)
            {
                try
                {
                    component.DestroyView();
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("The UI component failed to initialize and release.", exception, cleanupException);
                }

                throw;
            }
        }

        public T Bind<T>(UIView parent, string childPath, Func<T>? create = null) where T : UIComponent
        {
            var host = parent.Host.FindChild(childPath)
                ?? throw new InvalidOperationException($"Child UI host '{childPath}' was not found on '{parent.Host.Name}'.");
            return Bind(parent, host, create);
        }
    }
}
