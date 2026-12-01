#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Frame.Core
{
    /// <summary>
    /// 轻量服务容器。同时实现注册表与解析器两个角色：模块在 ConfigureServices 阶段拿到注册表视图，
    /// 在 InitializeAsync 阶段拿到解析器视图，用接口拆分来约束「什么时候能做什么」。
    /// </summary>
    /// <remarks>
    /// 设计取舍：按类型唯一注册、不做多实现解析、不做构造函数自动注入。
    /// 框架要的是启动顺序可预测，而不是容器功能大而全。
    /// </remarks>
    public sealed class ServiceContainer : IServiceRegistry, IServiceResolver, IDisposable
    {
        /// <summary>注册与状态位的同步锁。容器会被主线程与后台加载线程同时访问。</summary>
        private readonly object _gate = new();

        /// <summary>类型 → 注册信息。</summary>
        private readonly Dictionary<Type, ServiceRegistration> _registrations = new();

        /// <summary>注册顺序。销毁时按此列表逆序执行，保证「后注册者先释放」，符合依赖方向。</summary>
        private readonly List<Type> _disposalOrder = new();

        /// <summary>是否已销毁。销毁后所有操作都抛 <see cref="ObjectDisposedException"/>。</summary>
        private bool _disposed;

        /// <summary>注册外部传入的现成实例，容器接管其释放责任。</summary>
        /// <typeparam name="T">以该类型为键进行注册。</typeparam>
        /// <param name="instance">要注册的实例。</param>
        public void RegisterInstance<T>(T instance) where T : class
            => Register(new ServiceRegistration(typeof(T), () => instance, owned: true, instance));

        /// <summary>
        /// 注册共享实例：容器不负责释放。用于注册「所有权不在容器手里」的对象
        /// （例如 Unity 场景对象、内核自身），避免容器销毁时误杀外部资源。
        /// </summary>
        internal void RegisterSharedInstance<T>(T instance) where T : class
            => Register(new ServiceRegistration(typeof(T), () => instance, owned: false, instance));

        /// <summary>注册无参工厂。首次解析时创建实例，之后复用，等价于单例。</summary>
        public void RegisterFactory<T>(Func<T> factory) where T : class
        {
            if (factory == null)
                throw new ArgumentNullException(nameof(factory));
            Register(new ServiceRegistration(typeof(T), factory, owned: true));
        }

        /// <summary>
        /// 注册带解析上下文的工厂，用于「服务 A 的创建依赖服务 B」这种组装场景。
        /// 注意：工厂在首次解析时才执行，届时容器应已完成全部注册。
        /// </summary>
        public void RegisterFactory<T>(Func<IServiceResolver, T> factory) where T : class
        {
            if (factory == null)
                throw new ArgumentNullException(nameof(factory));

            // 把 this 作为解析上下文传入，让工厂内部可以继续 Resolve。
            Register(new ServiceRegistration(typeof(T), () => factory(this), owned: true));
        }

        /// <summary>注册一个可无参构造的类型，最常用的简写形式。</summary>
        public void RegisterLazy<T>() where T : class, new()
            => RegisterFactory(() => new T());

        /// <summary>注册的统一入口：加锁、查重、登记销毁顺序。</summary>
        private void Register(ServiceRegistration registration)
        {
            ThrowIfDisposed();
            lock (_gate)
            {
                // 双重检查：可能在等锁期间被其他线程销毁。
                ThrowIfDisposed();

                // 按类型唯一注册，重复注册视为配置错误而不是覆盖，避免静默顶掉别人的服务。
                if (!_registrations.TryAdd(registration.ServiceType, registration))
                    throw new InvalidOperationException($"Service '{registration.ServiceType.FullName}' is already registered.");
                _disposalOrder.Add(registration.ServiceType);
            }
        }

        /// <summary>解析服务，未注册直接抛异常。用于「必须有」的强依赖。</summary>
        /// <exception cref="InvalidOperationException">服务未注册。</exception>
        public T Resolve<T>() where T : class
        {
            if (!TryResolve<T>(out var service))
                throw new InvalidOperationException($"Service '{typeof(T).FullName}' is not registered.");
            return service;
        }

        /// <summary>尝试解析服务，未注册返回 false。用于可选依赖。</summary>
        public bool TryResolve<T>(out T service) where T : class
        {
            ThrowIfDisposed();

            // 只在锁内取注册信息，实际的实例创建放在锁外，
            // 否则工厂内部再次 Resolve 会造成同一把锁的重入（Monitor 可重入但会拉长临界区）。
            ServiceRegistration registration;
            lock (_gate)
                registration = _registrations.TryGetValue(typeof(T), out var found) ? found : null!;

            if (registration == null)
            {
                service = null!;
                return false;
            }

            // Lazy 保证多线程只创建一次实例（ExecutionAndPublication 模式）。
            object instance = registration.Lazy.Value;

            // 类型不匹配说明注册时用的键和实际对象不一致，属于配置错误。
            service = instance as T ?? throw new InvalidOperationException($"Registered service does not implement '{typeof(T).FullName}'.");
            return true;
        }

        /// <summary>
        /// 销毁容器：按注册逆序释放实现了 <see cref="IDisposable"/> 的服务。
        /// 单个服务释放失败不会中断后续释放，全部跑完后聚合成 <see cref="AggregateException"/> 抛出。
        /// </summary>
        public void Dispose()
        {
            List<ServiceRegistration> registrations;

            // 先在锁内定下「要释放哪些、按什么顺序」，再在锁外执行释放，
            // 避免用户代码（Dispose 内部）回调容器时死锁。
            lock (_gate)
            {
                if (_disposed)
                    return;

                // 先置位，防止重入 Dispose 造成重复释放。
                _disposed = true;
                registrations = _disposalOrder
                    .Select(serviceType => _registrations[serviceType])
                    .Reverse()
                    .ToList();
            }

            var errors = new List<Exception>();
            foreach (var registration in registrations)
            {
                try
                {
                    // 直接注册的实例优先用 Instance；工厂注册的只在「已被创建过」时才需要释放，
                    // 没解析过就说明没分配资源，不需要也没法释放。
                    var service = registration.Instance ??
                        (registration.Lazy.IsValueCreated ? registration.Lazy.Value : null);

                    // 共享实例（Owned == false）所有权在外部，容器不碰。
                    if (registration.Owned && service is IDisposable disposable)
                        disposable.Dispose();
                }
                catch (Exception exception)
                {
                    // 记录但不中断：一个服务释放失败不应连累其他服务的清理。
                    errors.Add(exception);
                }
            }

            if (errors.Count > 0)
                throw new AggregateException("One or more services failed during disposal.", errors);
        }

        /// <summary>销毁后拒绝一切操作，给出明确异常而不是返回空值。</summary>
        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ServiceContainer));
        }

        /// <summary>单条注册记录：类型、所有权、实例（或懒创建工厂）。</summary>
        private sealed class ServiceRegistration
        {
            /// <summary>注册使用的键类型。</summary>
            public Type ServiceType { get; }

            /// <summary>容器是否拥有该实例的释放责任。false 表示所有权在外部。</summary>
            public bool Owned { get; }

            /// <summary>直接注册的现成实例；工厂注册时为 null。</summary>
            public object? Instance { get; }

            /// <summary>懒创建包装，保证线程安全地只创建一次。</summary>
            public Lazy<object> Lazy { get; }

            public ServiceRegistration(Type serviceType, Func<object> factory, bool owned, object? instance = null)
            {
                ServiceType = serviceType;
                Owned = owned;
                Instance = instance;

                // ExecutionAndPublication：多线程同时解析时只执行一次工厂，其余线程等待结果。
                Lazy = new Lazy<object>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
            }
        }
    }
}
