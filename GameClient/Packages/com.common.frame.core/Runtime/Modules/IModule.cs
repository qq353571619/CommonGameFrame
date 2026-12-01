#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.Core
{
    /// <summary>
    /// 框架模块契约。一个模块 = 一块可独立启停的功能域（资源、UI、音频、网络……），
    /// 每个模块在自己的程序集内实现本接口，再由 <see cref="ModuleGraph"/> 按依赖拓扑排序后统一调度。
    /// </summary>
    /// <remarks>
    /// 生命周期固定为三步，且严格按模块拓扑顺序串行执行：
    /// <list type="number">
    /// <item><see cref="ConfigureServices"/>：把本模块对外暴露的服务注册进容器（此时不能解析别的服务）。</item>
    /// <item><see cref="InitializeAsync"/>：所有模块的 ConfigureServices 都跑完之后才执行，此时可以安全解析任意已注册服务。</item>
    /// <item><see cref="ShutdownAsync"/>：逆序调用，用于释放句柄、停止线程、回写存档。</item>
    /// </list>
    /// </remarks>
    public interface IModule
    {
        /// <summary>模块唯一标识，用于依赖声明与日志定位。全目录内不可重复。</summary>
        string Id { get; }

        /// <summary>依赖的模块 Id 列表。内核会保证这些模块先于本模块初始化，并后于本模块销毁。</summary>
        IReadOnlyList<string> Dependencies { get; }

        /// <summary>
        /// 同层排序权重。当多个模块互不依赖时，按该值升序初始化，值相同则退回按 <see cref="Id"/> 字典序，
        /// 保证每次启动顺序完全一致，便于复现问题。
        /// </summary>
        int InitializeOrder { get; }

        /// <summary>注册本模块提供的服务。此阶段只允许注册，不允许解析其他服务。</summary>
        /// <param name="services">内核传入的服务注册表。</param>
        void ConfigureServices(IServiceRegistry services);

        /// <summary>初始化模块。可在此加载配置、建立连接、预分配缓冲。</summary>
        /// <param name="services">服务解析器，此时全部模块的服务均已可解析。</param>
        /// <param name="cancellationToken">内核取消令牌，用于中断耗时加载。</param>
        Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken);

        /// <summary>关闭模块。按初始化逆序调用，必须幂等：重复调用不应抛异常。</summary>
        /// <param name="cancellationToken">关闭过程的取消令牌。</param>
        Task ShutdownAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// <see cref="IModule"/> 的默认实现基类，把可选成员都给了安全默认值，
    /// 让具体模块只重写真正需要的方法，避免每个模块重复写空实现。
    /// </summary>
    public abstract class ModuleBase : IModule
    {
        /// <inheritdoc />
        public abstract string Id { get; }

        /// <summary>默认不依赖任何模块。</summary>
        public virtual IReadOnlyList<string> Dependencies => Array.Empty<string>();

        /// <summary>默认排序权重为 0，即按 Id 字典序排。</summary>
        public virtual int InitializeOrder => 0;

        /// <inheritdoc />
        public abstract void ConfigureServices(IServiceRegistry services);

        /// <summary>默认初始化为空操作，纯注册型模块（只提供服务不做事）无需重写。</summary>
        public virtual Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
            => Task.CompletedTask;

        /// <summary>默认关闭为空操作。</summary>
        public virtual Task ShutdownAsync(CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
