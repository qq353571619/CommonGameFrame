#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using UnityEngine.InputSystem;

namespace Frame.Input
{
    /// <summary>
    /// 输入模块。把 Input System 的全局 Action 资产接入容器，并在关闭时释放输入服务。
    /// </summary>
    /// <remarks>
    /// 使用 <c>InputSystem.actions</c>（项目级共享资产）而非在代码里 new，
    /// 这样按键绑定可以直接在 Input Actions 窗口编辑，不需要重新编译。
    /// <see cref="InitializeOrder"/> 为 40：晚于资源与数据，早于玩法与渲染，因为后者可能在初始化期读取输入映射。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class InputModule : ModuleBase
    {
        /// <summary>输入服务实例。工厂被调用后才有值。</summary>
        private InputService? _service;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Input";

        /// <summary>初始化顺序。</summary>
        public override int InitializeOrder => 40;

        /// <summary>注册输入服务工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 资产可能尚未加载（首次进入播放模式时），因此放在工厂里取，确保解析时项目已完成初始化。
            services.RegisterFactory<IInputService>(resolver =>
            {
                _service = new InputService(InputSystem.actions, resolver.Resolve<TickDispatcher>(), resolver.Resolve<IEventBus>());
                return _service;
            });
        }

        /// <summary>初始化：主动解析一次，让输入服务在启动阶段完成 Map 状态快照。</summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            services.Resolve<IInputService>();
            return Task.CompletedTask;
        }

        /// <summary>关闭：释放输入服务，恢复初始 Map 状态。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>已完成的任务。</returns>
        public override Task ShutdownAsync(CancellationToken cancellationToken)
        {
            _service?.Dispose();
            return Task.CompletedTask;
        }
    }
}
