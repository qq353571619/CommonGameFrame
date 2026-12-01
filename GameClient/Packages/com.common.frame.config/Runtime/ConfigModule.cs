#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Resources;
using UnityEngine.Scripting;

namespace Frame.Config
{
    /// <summary>
    /// 配置模块：注册配置服务，并在初始化阶段完成一次加载。
    /// </summary>
    /// <remarks>
    /// 加载放在 <see cref="InitializeAsync"/> 而不是构造函数里，是为了让「配置加载失败」表现为
    /// 模块初始化失败——框架可以据此中止启动并给出明确错误，而不是让游戏带着空配置跑起来。
    /// <see cref="Preserve"/> 防止 IL2CPP 裁剪掉仅被容器引用的模块类型。
    /// </remarks>
    [Preserve]
    public sealed class ConfigModule : ModuleBase
    {
        /// <summary>模块持有的服务实例。由工厂回调或初始化阶段写入，关停时清空。</summary>
        private ConfigService? _service;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Frame.Config";

        /// <summary>依赖模块列表。</summary>
        public override IReadOnlyList<string> Dependencies => ModuleDependencies;

        /// <summary>初始化次序 45：晚于资源模块与音频模块，早于依赖配置的玩法模块。</summary>
        public override int InitializeOrder => 45;

        /// <summary>依赖项数组。单独抽成静态字段，避免每次访问 <see cref="Dependencies"/> 都分配一个新数组。</summary>
        private static readonly string[] ModuleDependencies = { "Frame.Resources" };

        /// <summary>注册配置服务：同时提供具体类型与接口两种解析方式，指向同一个实例。</summary>
        /// <param name="services">框架的服务注册表。</param>
        /// <remarks>
        /// 暴露 <see cref="ConfigService"/> 具体类型是为了让调用方能注册自定义导入器；
        /// 业务侧则应当只依赖 <see cref="IConfigService"/>。
        /// </remarks>
        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<ConfigService>(CreateService);
            services.RegisterFactory<IConfigService>(resolver => resolver.Resolve<ConfigService>());
        }

        /// <summary>模块初始化：解析服务并立即加载配置。</summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">初始化取消令牌。</param>
        /// <returns>加载完成的任务；失败会让模块初始化失败。</returns>
        public override Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            _service = services.Resolve<ConfigService>();
            return _service.LoadAsync(cancellationToken);
        }

        /// <summary>模块关停：释放配置服务。</summary>
        /// <param name="cancellationToken">关停取消令牌。</param>
        /// <returns>关停完成的任务。</returns>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            if (_service == null)
                return;

            try
            {
                await _service.DisposeAsync();
            }
            finally
            {
                _service = null;
            }
        }

        /// <summary>服务工厂：加载清单并创建 <see cref="ConfigService"/>。</summary>
        /// <param name="resolver">服务解析器。</param>
        /// <returns>新建的服务实例。</returns>
        /// <exception cref="InvalidOperationException">Resources 下找不到配置清单时抛出。</exception>
        private ConfigService CreateService(IServiceResolver resolver)
        {
            // 清单必须由编辑器工具生成并放进 Resources；找不到就是构建流程漏了一步，直接给出可操作的提示。
            var catalog = ConfigCatalog.Load();
            if (catalog == null)
                throw new InvalidOperationException("ConfigCatalog was not found in a Resources directory. Create it with Common Frame > Config Catalog.");

            // 默认不注入导入器注册表：ConfigService 会自建一个只含 Luban 的注册表，
            // 需要自定义导入器的项目可以在解析到实例后调用 RegisterImporter 补充。
            return _service = new ConfigService(catalog, resolver.Resolve<IResourceService>());
        }
    }
}
