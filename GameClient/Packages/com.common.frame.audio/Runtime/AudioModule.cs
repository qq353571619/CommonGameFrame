#nullable enable

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;

namespace Frame.Audio
{
    /// <summary>
    /// 音频模块的装配入口：向服务容器注册 <see cref="IAudioService"/>，并在关停阶段释放服务。
    /// </summary>
    /// <remarks>
    /// 用「工厂注册」而不是「实例注册」，是因为 <see cref="AudioService"/> 的构造依赖
    /// <see cref="IResourceService"/> 与 <see cref="TickDispatcher"/>，这两个要到解析时才能确定
    /// （测试里也能替换成假实现）。<see cref="UnityEngine.Scripting.Preserve"/> 用于防止
    /// IL2CPP 裁剪把仅被容器与反射引用的类型删掉。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class AudioModule : ModuleBase
    {
        /// <summary>模块持有的服务实例。由工厂回调写入；关停时清空，避免模块对象长期吊住已释放的服务。</summary>
        private AudioService? _service;

        /// <summary>默认配置。模块级静态共享，<see cref="AudioService"/> 构造时会深拷贝，因此运行期改动只影响之后新建的实例。</summary>
        public static AudioServiceOptions DefaultOptions { get; } = new();

        /// <summary>模块唯一标识，与 <see cref="Dependencies"/> 中的字符串对应。</summary>
        public override string Id => "Frame.Audio";

        /// <summary>依赖资源模块：音频的一切加载都走 <see cref="IResourceService"/>，必须先于本模块就绪。</summary>
        public override IReadOnlyList<string> Dependencies => new[] { "Frame.Resources" };

        /// <summary>初始化次序。排在资源模块之后、玩法与 UI 模块之前，保证业务初始化时音频已可用。</summary>
        public override int InitializeOrder => 30;

        /// <summary>注册音频服务工厂。真正创建实例发生在第一次解析 <see cref="IAudioService"/> 时。</summary>
        /// <param name="services">框架的服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IAudioService>(resolver => _service = new AudioService(
                resolver.Resolve<IResourceService>(),
                resolver.Resolve<TickDispatcher>(),
                DefaultOptions));
        }

        /// <summary>关停模块：先释放音频服务，再决定是否把取消传播给调用方。</summary>
        /// <param name="cancellationToken">关停取消令牌。</param>
        /// <returns>关停完成的任务。</returns>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 即使 token 已取消，也必须完成音频资源清理后再报告取消。
            try
            {
                if (_service != null)
                    await _service.DisposeAsync();
            }
            finally
            {
                _service = null;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
