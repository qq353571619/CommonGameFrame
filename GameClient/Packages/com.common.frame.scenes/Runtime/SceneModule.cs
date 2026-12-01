#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.Scenes
{
    /// <summary>
    /// 场景模块。向容器注册场景服务，并把资源服务作为强制依赖。
    /// </summary>
    /// <remarks>
    /// 依赖 <c>Frame.Resources</c> 是硬约束：场景必须通过资源层的句柄来加载与释放，
    /// 这样引用计数、分包与热更才能统一管理。模块图会据此保证资源模块先初始化。
    /// <see cref="InitializeOrder"/> 仅 10，属于最早一批 —— 启动流程往往第一步就是切登录/主场景。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class SceneModule : ModuleBase
    {
        /// <summary>场景服务实例。工厂被调用后才有值。</summary>
        private SceneService? _service;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Scenes";

        /// <summary>强依赖：资源服务。</summary>
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };

        /// <summary>初始化顺序：早于几乎所有业务模块。</summary>
        public override int InitializeOrder => 10;

        /// <summary>注册场景服务工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 缓存实例，关闭时直接 DisposeAsync，无需再次解析容器。
            services.RegisterFactory<ISceneService>(resolver => _service = new SceneService(resolver.Resolve<IResourceService>()));
        }

        /// <summary>关闭：异步释放所有由本服务加载的场景。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>释放完成的任务。</returns>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 服务可能从未被解析过（例如启动在注册后立刻失败），此时无需释放。
            if (_service != null)
                await _service.DisposeAsync();
        }
    }
}
