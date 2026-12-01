#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Data
{
    /// <summary>
    /// 存档服务模块。把 <see cref="ISaveService"/> 与 <see cref="IJsonSerializer"/> 注册进内核服务容器，
    /// 并在模块关闭时确保存档服务完成收尾。
    /// </summary>
    /// <remarks>
    /// 模块是框架里「服务注册 + 生命周期」的载体。存档属于几乎所有游戏都需要的通用能力，
    /// 因此独立成模块而不是塞进内核：不需要存档的游戏可以不加这个模块，
    /// 内核不必为一个可选能力承担依赖。
    /// <para>
    /// 初始化顺序 50 是有意为之：存档依赖文件系统与 JSON 序列化，但不依赖 UI 或网络，
    /// 排在中间偏前的位置，能让需要读存档的模块（如玩家数据、设置）在初始化时直接解析到服务。
    /// 顺序越小越早初始化，因此 50 意味着「基础设施已就绪、业务模块尚未开始」。
    /// </para>
    /// <para>
    /// 标注 <see cref="UnityEngine.Scripting.Preserve"/> 是因为模块通过反射按类型名实例化，
    /// IL2CPP 的托管代码裁剪看不到任何静态引用，会把整个类剪掉。
    /// 缺少该特性时构建（尤其 IL2CPP 发布包）会表现为「模块找不到」，且只在真机复现。
    /// </para>
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class DataModule : ModuleBase
    {
        /// <summary>
        /// 本模块创建的存档服务实例。仅用于关闭时释放，不对外暴露。
        /// </summary>
        /// <remarks>
        /// 这里持有引用而不是在关闭时去容器里解析，原因有两个：
        /// 一是关闭阶段容器的解析顺序已不可控；二是服务可能因容器重建而不再是同一个实例，
        /// 抓错对象就会漏释放真正的那个（它持有 CancellationTokenSource 与信号量）。
        /// </remarks>
        private SaveService? _service;

        /// <summary>模块唯一标识。与 <c>ModuleDescriptor.Id</c> 一致，供依赖声明引用。</summary>
        public override string Id => "Frame.Data";

        /// <summary>初始化顺序。50 表示排在基础设施之后、业务模块之前。</summary>
        public override int InitializeOrder => 50;

        /// <summary>
        /// 向容器注册序列化器与存档服务。
        /// </summary>
        /// <param name="services">内核的服务注册表。</param>
        /// <remarks>
        /// 两个服务都用工厂注册而不用单例实例：
        /// <list type="bullet">
        /// <item><see cref="IJsonSerializer"/> 无状态，每次新建成本极低，用工厂可避免持有全局可变对象。</item>
        /// <item><see cref="ISaveService"/> 的构造需要解析其它服务，只能在工厂里做（此时容器尚在构建中）。</item>
        /// </list>
        /// <para>
        /// 加密适配器采用「优先认证加密、回退旧接口」的解析策略。
        /// 这是刻意的兼容设计：认证加密（AES-CBC + HMAC）能同时保证机密性与完整性，
        /// 而旧版 <see cref="ISaveCrypto"/> 只能保证机密性，密文被篡改时无法察觉。
        /// 优先取新接口，只有在工程未提供新实现时才退回旧接口，让老项目无需改造即可升级框架。
        /// </para>
        /// <para>
        /// 注意工厂委托里对 <c>_service</c> 的赋值：服务可能在模块关闭后仍被容器请求，
        /// 因此只在真正创建时记录一次引用。若容器被重建导致工厂被调用两次，
        /// <c>_service</c> 会指向最后一次创建的实例——这也是关闭时以它为准的原因。
        /// </para>
        /// </remarks>
        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<IJsonSerializer>(() => new JsonUtilitySerializer());
            services.RegisterFactory<ISaveService>(resolver =>
            {
                // 先试认证加密：它是 ISaveCrypto 的子接口，能提供更强的完整性保证。
                // 再退回旧接口，最后允许两者都没有（明文存储，仅适合调试或纯本地小游戏）。
                var crypto = resolver.TryResolve<IAuthenticatedSaveCrypto>(out var authenticated)
                    ? authenticated
                    : resolver.TryResolve<ISaveCrypto>(out var legacy) ? legacy : null;
                _service = new SaveService(json: resolver.Resolve<IJsonSerializer>(), crypto: crypto);
                return _service;
            });
        }

        /// <summary>
        /// 关闭模块：等待存档服务完成收尾。
        /// </summary>
        /// <param name="cancellationToken">关闭取消令牌。</param>
        /// <returns>关闭任务。</returns>
        /// <remarks>
        /// <see cref="SaveService.DisposeAsync"/> 不会立刻返回——它会先取消所有进行中的读写，
        /// 再等待它们真正退出（避免在写文件的中途关闭进程，产生半截存档）。
        /// 这正是必须 <c>await</c> 而不是直接丢弃的原因。
        /// <para>
        /// <c>ConfigureAwait(false)</c>：关闭流程可能在后台线程上继续，
        /// 不需要回到 Unity 主线程，避免主线程被阻塞时形成死锁。
        /// </para>
        /// <para>
        /// 释放放在 <c>try</c> 里、清空引用放在 <c>finally</c> 里：
        /// 即使释放过程抛异常，也必须把 <c>_service</c> 置空，
        /// 否则模块被重启时会拿一个已释放的实例去「再次释放」，掩盖真正的错误。
        /// </para>
        /// <para>
        /// 最后的 <see cref="CancellationToken.ThrowIfCancellationRequested"/> 放在释放之后：
        /// 存档已安全落盘，此时才把「关闭被取消」的事实传给内核，
        /// 让调用方知道需要重试，而不至于丢失已完成的清理工作。
        /// </para>
        /// </remarks>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            try
            {
                // 模块可能从未被解析过（例如没有任何代码请求 ISaveService），此时 _service 为 null。
                if (_service != null)
                    await _service.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _service = null;
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
