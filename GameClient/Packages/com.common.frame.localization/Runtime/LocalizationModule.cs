#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Frame.Core;

namespace Frame.Localization
{
    /// <summary>
    /// 本地化模块。注册本地化服务，供 UI 与玩法读取文本。
    /// </summary>
    /// <remarks>
    /// <see cref="InitializeOrder"/> 为 70：晚于输入与场景，早于玩法 ——
    /// 这样流程状态进入对局前，界面已经能取到文案。
    /// 模块本身不加载任何词条资产：具体语言包由业务在启动时通过 <c>AddCatalog</c> 注入，
    /// 以支持按需分包与热更。
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class LocalizationModule : ModuleBase
    {
        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Localization";

        /// <summary>初始化顺序。</summary>
        public override int InitializeOrder => 70;

        /// <summary>注册本地化服务工厂。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            // 只依赖事件总线；语言变更与缺失告警都通过事件对外广播。
            services.RegisterFactory<ILocalizationService>(resolver => new LocalizationService(resolver.Resolve<IEventBus>()));
        }
    }
}
