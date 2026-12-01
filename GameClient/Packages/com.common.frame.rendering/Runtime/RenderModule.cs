#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Rendering
{
    /// <summary>
    /// 渲染模块。负责把相机服务与画质服务注册进容器，并在关闭时释放它们。
    /// </summary>
    /// <remarks>
    /// 服务以工厂形式注册而非立即创建：模块图解析阶段只登记「怎么造」，
    /// 真正实例化推迟到首次解析或 <see cref="InitializeAsync"/>，避免启动早期触碰尚未就绪的 Unity 渲染状态。
    /// <see cref="InitializeOrder"/> 设为 90，晚于资源、输入等基础设施，早于业务模块。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class RenderModule : ModuleBase
    {
        /// <summary>相机服务实例。工厂被调用后才有值。</summary>
        private CameraService? _cameras;

        /// <summary>画质服务实例。工厂被调用后才有值。</summary>
        private QualityService? _quality;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Rendering";

        /// <summary>初始化顺序：在基础设施之后、业务模块之前。</summary>
        public override int InitializeOrder => 90;

        /// <summary>注册渲染相关服务的工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 工厂内顺手把实例存到字段，关闭时无需再向容器反查，也避免容器已释放后取不到对象。
            services.RegisterFactory<ICameraService>(resolver => _cameras = new CameraService(
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<TickDispatcher>()));
            services.RegisterFactory<IQualityService>(() => _quality = new QualityService());
        }

        /// <summary>初始化：主动解析一次，确保两个服务在启动阶段就被创建并完成自检。</summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        /// <exception cref="OperationCanceledException">令牌已取消。</exception>
        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // 丢弃返回值是刻意为之：目的是触发工厂、让服务提前构造，而不是在这里使用它们。
            _ = services.Resolve<ICameraService>();
            _ = services.Resolve<IQualityService>();
            return Task.CompletedTask;
        }

        /// <summary>关闭：释放两个服务，收集全部异常后统一抛出。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            var errors = new List<Exception>();
            try
            {
                _cameras?.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            try
            {
                _quality?.Dispose();
            }
            catch (Exception exception)
            {
                errors.Add(exception);
            }

            // 无论释放是否成功都清空字段，防止模块被重复关闭时二次释放。
            _cameras = null;
            _quality = null;
            if (errors.Count == 1)
                throw errors[0];
            if (errors.Count > 1)
                throw new AggregateException("One or more rendering services failed during shutdown.", errors);

            // 最后的取消检查放在清理之后：资源已经还原，取消令牌此时只用于向调用方传递信号。
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
