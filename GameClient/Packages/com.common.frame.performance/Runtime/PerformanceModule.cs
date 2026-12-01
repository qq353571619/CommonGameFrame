#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine;

namespace Frame.Performance
{
    /// <summary>
    /// 性能模块。注册监控器与报告器，并在编辑器/调试包上挂载性能浮层。
    /// </summary>
    /// <remarks>
    /// <see cref="InitializeOrder"/> 设为 100，晚于渲染与玩法，确保监控启动时其他系统已就绪，
    /// 首几帧的采样不会把模块初始化开销算进业务逻辑。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class PerformanceModule : ModuleBase
    {
        /// <summary>监控器实例。工厂被调用后才有值。</summary>
        private PerformanceMonitor? _monitor;

        /// <summary>性能浮层实例；仅编辑器/调试包存在。</summary>
        private PerformanceOverlay? _overlay;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Performance";

        /// <summary>初始化顺序：放在业务模块之后。</summary>
        public override int InitializeOrder => 100;

        /// <summary>注册监控器与报告器工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 工厂内缓存实例，关闭时可直接 Dispose，无需再走容器。
            services.RegisterFactory<IPerformanceMonitor>(resolver => _monitor = new PerformanceMonitor(resolver.Resolve<TickDispatcher>()));
            services.RegisterFactory<IPerformanceReporter>(() => new JsonPerformanceReporter());

            // 热更报告器复用同一个 IPerformanceReporter 实例；若不支持则直接抛错，避免运行期才发现。
            services.RegisterFactory<IHotUpdatePerformanceReporter>(resolver =>
                resolver.Resolve<IPerformanceReporter>() as IHotUpdatePerformanceReporter
                ?? throw new InvalidOperationException("The configured performance reporter does not support hot update snapshots."));
        }

        /// <summary>初始化：确保监控器已创建，并在调试环境挂载浮层。</summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            services.Resolve<IPerformanceMonitor>();

            // 正式包不挂浮层：IMGUI 每帧绘制会带来可观开销，也不应暴露给玩家。
            if (Application.isEditor || Debug.isDebugBuild)
                _overlay = PerformanceOverlay.Attach(services.Resolve<IPerformanceMonitor>(), services.Resolve<IPerformanceReporter>());
            return Task.CompletedTask;
        }

        /// <summary>关闭：先销毁浮层再释放监控器，避免浮层在监控器释放后仍尝试读数。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 先销毁浮层再释放监控器，避免浮层在监控器释放后仍尝试读数。
            _overlay?.Dispose();
            _monitor?.Dispose();

            // 字段刻意不置空：模块生命周期由内核保证只关闭一次。
            return Task.CompletedTask;
        }
    }
}
