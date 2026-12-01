#nullable enable

using System;

namespace Frame.Core
{
    /// <summary>
    /// 服务注册表。只在模块的 <see cref="IModule.ConfigureServices"/> 阶段使用，
    /// 刻意不提供解析能力，从类型上防止「注册阶段就去解析别的服务」导致的初始化顺序踩坑。
    /// </summary>
    public interface IServiceRegistry
    {
        /// <summary>注册一个已经创建好的实例。容器接管其释放责任（若实现了 <see cref="IDisposable"/>）。</summary>
        void RegisterInstance<T>(T instance) where T : class;

        /// <summary>注册工厂，首次解析时才创建实例（懒加载），之后复用同一实例。</summary>
        void RegisterFactory<T>(Func<T> factory) where T : class;

        /// <summary>注册带解析上下文的工厂，便于在工厂内部继续解析其他服务做组装。</summary>
        void RegisterFactory<T>(Func<IServiceResolver, T> factory) where T : class;

        /// <summary>注册无参构造类型，等价于 <c>RegisterFactory(() => new T())</c>。</summary>
        void RegisterLazy<T>() where T : class, new();
    }

    /// <summary>
    /// 服务解析器。初始化与运行期使用，按类型取出已注册的服务实例。
    /// </summary>
    public interface IServiceResolver
    {
        /// <summary>解析服务；未注册时抛 <see cref="InvalidOperationException"/>。</summary>
        T Resolve<T>() where T : class;

        /// <summary>尝试解析服务，未注册返回 false 而不抛异常，适合可选依赖场景。</summary>
        bool TryResolve<T>(out T service) where T : class;
    }
}
