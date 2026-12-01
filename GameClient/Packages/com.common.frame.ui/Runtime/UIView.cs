#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Frame.UI
{
    public abstract class UIView : IDisposable
    {
        private readonly List<UIView> _children = new();
        private IReadOnlyList<UIView>? _childrenView;
        private IUIViewHost? _host;
        private UIView? _parent;
        private bool _created;
        private bool _destroyed;
        private bool _active;
        private bool _selfActive = true;
        private bool _recycled;

        internal UIComponentFactory? ComponentFactory { get; set; }

        public IUIViewHost Host => _host ?? throw new InvalidOperationException("The view has not been attached to a host.");
        public IReadOnlyList<UIView> Children => _childrenView ??= _children.AsReadOnly();
        public bool IsCreated => _created;
        public bool IsActive => _active;
        public bool IsDestroyed => _destroyed;
        public bool IsRecycled => _recycled;
        public virtual UICachePolicy CachePolicy => UICachePolicies.Resolve(GetType());

        internal void Attach(IUIViewHost host)
        {
            if (_created)
                throw new InvalidOperationException("A view instance can only be created once.");
            if (_destroyed)
                throw new ObjectDisposedException(GetType().Name);

            _host = host ?? throw new ArgumentNullException(nameof(host));
            _created = true;
            OnCreate();
        }

        public void SetActive(bool active)
        {
            ThrowIfDestroyed();
            if (!_created)
                throw new InvalidOperationException("The view must be created before it can be activated.");

            _selfActive = active;
            var errors = new List<Exception>();
            UpdateActiveState(parentActive: _parent?.IsActive ?? true, errors);
            ThrowLifecycleErrors(errors);
        }

        internal void Activate()
        {
            ThrowIfDestroyed();
            _selfActive = true;
            PrepareActivation();
            var errors = new List<Exception>();
            UpdateActiveState(parentActive: true, errors);
            ThrowLifecycleErrors(errors);
        }

        internal void Deactivate()
        {
            if (!_created || _destroyed)
                return;

            var errors = new List<Exception>();
            UpdateActiveState(parentActive: false, errors);
            ThrowLifecycleErrors(errors);
        }

        internal void Recycle()
        {
            if (!_created || _destroyed || _recycled)
                return;

            var errors = new List<Exception>();
            try
            {
                UpdateActiveState(parentActive: false, errors);
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            foreach (var child in _children)
            {
                try
                {
                    child.Recycle();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                OnRecycle();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            _recycled = true;
            ThrowLifecycleErrors(errors);
        }

        public void Dispose() => DestroyView();

        internal void DestroyView()
        {
            if (_destroyed)
                return;
            if (!_created)
            {
                _destroyed = true;
                return;
            }

            var errors = new List<Exception>();
            UpdateActiveState(parentActive: false, errors);
            foreach (var child in _children)
            {
                try
                {
                    child.DestroyView();
                }
                catch (Exception exception)
                {
                    errors.Add(exception);
                }
            }

            try
            {
                OnDestroy();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            _destroyed = true;
            ThrowLifecycleErrors(errors);
        }

        internal void AddChild(UIView child)
        {
            if (child == null)
                throw new ArgumentNullException(nameof(child));
            if (!_created || _destroyed)
                throw new InvalidOperationException("Children can only be added to a live view.");
            if (!child._created || child._destroyed)
                throw new InvalidOperationException("Children must be created and live before they are attached.");
            if (_children.Contains(child))
                throw new InvalidOperationException("The child view is already attached.");
            if (child._parent != null)
                throw new InvalidOperationException("The child view already has a parent.");

            child._parent = this;
            _children.Add(child);
            var errors = new List<Exception>();
            child.UpdateActiveState(_active, errors);
            if (errors.Count == 0)
                return;

            _children.Remove(child);
            child._parent = null;
            var restoreErrors = new List<Exception>();
            child.UpdateActiveState(parentActive: true, restoreErrors);
            errors.AddRange(restoreErrors);
            ThrowLifecycleErrors(errors);
        }

        private void PrepareActivation()
        {
            _recycled = false;
            foreach (var child in _children)
                child.PrepareActivation();
        }

        private void UpdateActiveState(bool parentActive, List<Exception> errors)
        {
            var nextActive = parentActive && _selfActive;
            if (_active != nextActive)
            {
                if (nextActive)
                {
                    _active = true;
                    _recycled = false;
                    try
                    {
                        _host!.SetActive(true);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    try
                    {
                        OnEnable();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }
                }
                else
                {
                    foreach (var child in _children)
                        child.UpdateActiveState(parentActive: false, errors);
                    try
                    {
                        _host!.SetActive(false);
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    _active = false;
                    try
                    {
                        OnDisable();
                    }
                    catch (Exception exception)
                    {
                        errors.Add(exception);
                    }

                    return;
                }
            }

            foreach (var child in _children)
                child.UpdateActiveState(nextActive, errors);
        }

        protected T BindComponent<T>(string childPath, Func<T>? create = null) where T : UIComponent
        {
            var factory = ComponentFactory ?? throw new InvalidOperationException("The component factory is not configured.");
            return factory.Bind(this, childPath, create);
        }

        protected virtual void OnCreate() { }
        protected virtual void OnEnable() { }
        protected virtual void OnDisable() { }
        protected virtual void OnRecycle() { }
        protected virtual void OnDestroy() { }

        private void ThrowIfDestroyed()
        {
            if (_destroyed)
                throw new ObjectDisposedException(GetType().Name);
        }

        private static void ThrowLifecycleErrors(List<Exception> errors)
        {
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more UI lifecycle callbacks failed.", errors);
        }
    }
}
