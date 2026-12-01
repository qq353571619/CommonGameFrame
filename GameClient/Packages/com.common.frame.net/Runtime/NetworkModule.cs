#nullable enable

using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Net
{
    /// <summary>
    /// 网络模块。只做一件事：把网络相关的服务装配进内核的服务容器，不持有任何运行期状态。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 模块刻意保持「极薄」：连接的建立、重连、心跳全部由 <see cref="NetworkSession"/> 负责，
    /// 模块本身只描述「网络包需要哪些依赖、按什么顺序初始化」。
    /// 这样网络能力的生命周期与内核一致，而具体连接的生命周期仍由业务层按需触发。
    /// </para>
    /// <para>
    /// 默认注册的是 <see cref="LoopbackTransportFactory"/>，即开箱即用时所有 Session 都是本地回环，
    /// 不产生任何真实网络流量。这对编辑器里跑纯逻辑、写单元测试都很方便；
    /// 正式环境需要业务侧在启动后覆盖 <see cref="INetworkTransportFactory"/> 的注册。
    /// </para>
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class NetworkModule : ModuleBase
    {
        /// <summary>模块唯一标识。日志与依赖图都用它做键。</summary>
        public override string Id => "Frame.Net";

        /// <summary>
        /// 初始化顺序 60。取中间值，保证排在基础设施（日志、事件）之后、玩法模块之前，
        /// 这样业务模块初始化时就能安全地解析到 <see cref="NetworkSession"/>。
        /// </summary>
        public override int InitializeOrder => 60;

        /// <summary>注册网络相关的全部服务。</summary>
        /// <param name="services">内核服务容器。</param>
        /// <remarks>
        /// 这里只做注册，不建立任何连接：注册阶段可能被多次调用，且此时容器尚未完全就绪，
        /// 一旦在这里发起网络 IO，失败路径会与内核启动流程纠缠在一起，很难回滚。
        /// </remarks>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 默认给一个回环 Transport 工厂兜底，避免业务方忘记注册时直接抛「服务未找到」。
            // 注意这是「可被后续注册覆盖」的占位实现，而不是最终方案。
            services.RegisterInstance<INetworkTransportFactory>(new LoopbackTransportFactory());

            // 选项以实例形式注册，业务方可以在启动前解析出来改字段（协议版本、心跳间隔、重连次数等）。
            services.RegisterInstance(new NetworkSessionOptions());

            // Session 用工厂方式注册：它的构造依赖工厂、事件总线与选项三者，
            // 必须等容器解析阶段才拿得到，所以不能像上面两项那样直接注册现成实例。
            services.RegisterFactory<NetworkSession>(resolver => new NetworkSession(
                resolver.Resolve<INetworkTransportFactory>(),
                resolver.Resolve<IEventBus>(),
                resolver.Resolve<NetworkSessionOptions>()));
        }
    }
}
