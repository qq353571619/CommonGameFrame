#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Frame.Core;
using Frame.Data;
using Frame.Gameplay;
using Frame.Input;
using Frame.Localization;
using Frame.UI;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Game.Client
{
    /// <summary>
    /// 示例业务模块。演示一个真实业务如何把框架的存档、经济、输入、本地化与 UI 串成一条可运行的启动链路。
    /// </summary>
    /// <remarks>
    /// 这是「示例脚本」而非框架包：它刻意把所有依赖都写死在模块里，
    /// 让读者能在一个文件内看清「模块注册 → 服务解析 → 初始化装配 → 关闭清理」的完整流程。
    /// <para>
    /// <see cref="InitializeOrder"/> 设为 1000，保证它在所有框架模块之后初始化：
    /// 此时存档、流程、输入、本地化、UI 都已经可用，示例可以直接使用而不必处理「服务还没准备好」。
    /// </para>
    /// </remarks>
    [UnityEngine.Scripting.Preserve]
    public sealed class SampleGameModule : ModuleBase
    {
        /// <summary>本模块依赖的框架模块 Id 列表。模块图会据此保证它们先初始化。</summary>
        private static readonly string[] ModuleDependencies = { "Frame.Data", "Frame.Gameplay", "Frame.Input", "Frame.Localization", "Frame.UI" };

        /// <summary>运行时创建的语言资产。持有引用是为了关闭时销毁，避免 ScriptableObject 泄漏。</summary>
        private readonly List<LocalizationCatalog> _catalogs = new();

        /// <summary>示例会话。承载金币、存档与异步操作串行化。</summary>
        private SampleGameSession? _session;

        /// <summary>示例界面。</summary>
        private SampleGameView? _view;

        /// <summary>UI 服务。关闭时用于关闭面板。</summary>
        private IUIService? _ui;

        /// <summary>模块唯一标识。</summary>
        public override string Id => "Game.Sample";

        /// <summary>依赖列表。</summary>
        public override IReadOnlyList<string> Dependencies => ModuleDependencies;

        /// <summary>初始化顺序：最后一批，确保所有框架服务已就绪。</summary>
        public override int InitializeOrder => 1000;

        /// <summary>注册示例会话的工厂，依赖 Tick、存档、经济、输入与本地化五个服务。</summary>
        /// <param name="services">服务注册表。</param>
        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<SampleGameSession>(resolver => new SampleGameSession(
                resolver.Resolve<TickDispatcher>(),
                resolver.Resolve<ISaveService>(),
                resolver.Resolve<IEconomyService>(),
                resolver.Resolve<IInputService>(),
                resolver.Resolve<ILocalizationService>()));
        }

        /// <summary>初始化示例：装配语言包、启动流程、加载存档并推入界面。</summary>
        /// <param name="services">服务解析器。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>初始化完成的任务。</returns>
        public override async Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            var localization = services.Resolve<ILocalizationService>();

            // 示例用代码内联构造词条，省去示例工程必须附带 .asset 文件的麻烦；
            // 真实项目应改为加载 LocalizationCatalog 资产。
            var english = CreateCatalog("en",
                ("ui.title", "Common Game Frame"),
                ("ui.balance", "Coins: {0}"),
                ("ui.earn", "Earn +10"),
                ("ui.save", "Save"),
                ("ui.load", "Load"),
                ("ui.language_to_zh", "中文"),
                ("ui.language_to_en", "English"),
                ("ui.hint", "Click the buttons or use Enter. Esc switches language."),
                ("status.new_game", "No save found. Starting a new local profile."),
                ("status.loaded", "Profile loaded."),
                ("status.earned", "Earned 10 coins."),
                ("status.saved", "Profile saved."),
                ("status.save_failed", "Save failed. Check the console for details."),
                ("status.load_failed", "Load failed. The existing save was not overwritten."),
                ("status.earn_failed", "The coin balance reached its limit."),
                ("status.locale_changed", "Language switched."));
            var chinese = CreateCatalog("zh-Hans",
                ("ui.title", "通用游戏框架"),
                ("ui.balance", "金币：{0}"),
                ("ui.earn", "赚取 +10"),
                ("ui.save", "保存"),
                ("ui.load", "读取"),
                ("ui.language_to_zh", "中文"),
                ("ui.language_to_en", "English"),
                ("ui.hint", "点击按钮或按回车操作，Esc 切换语言。"),
                ("status.new_game", "未找到存档，已开始新的本地档案。"),
                ("status.loaded", "档案读取成功。"),
                ("status.earned", "获得 10 枚金币。"),
                ("status.saved", "档案保存成功。"),
                ("status.save_failed", "保存失败，请查看控制台。"),
                ("status.load_failed", "读取失败，现有存档未被覆盖。"),
                ("status.earn_failed", "金币数量已达到上限。"),
                ("status.locale_changed", "语言已切换。"));

            // 先登记到列表再注入服务：无论后续哪一步失败，关闭流程都能把资产销毁掉。
            _catalogs.Add(english);
            _catalogs.Add(chinese);
            localization.AddCatalog(english);
            localization.AddCatalog(chinese);

            // 回退链 en → zh-Hans：任一语言缺词时都有另一份可用，示例界面不会出现占位符。
            localization.SetFallbackChain("en", "zh-Hans");

            // 跟随系统语言做首次选择；繁体中文也归一到简体，示例只提供一套中文。
            var preferredLocale = Application.systemLanguage is SystemLanguage.ChineseSimplified or SystemLanguage.ChineseTraditional
                ? "zh-Hans"
                : "en";
            localization.SetLocale(preferredLocale);

            _session = services.Resolve<SampleGameSession>();

            // 先进入 Loading 再 StartSession：演示流程状态机「先加载、后开局」的典型顺序。
            var flow = services.Resolve<IGameFlowService>();
            flow.Enter(GameFlowState.Loading);
            flow.StartSession(GameMode.SinglePlayer, "local-player", "sample-session");

            // 界面建立前先切到 UI Map，避免加载期间误触玩法输入。
            services.Resolve<IInputService>().SwitchMap("UI");
            try
            {
                await _session.LoadAsync();
            }
            catch (OperationCanceledException)
            {
                // 取消属于控制流信号，必须原样上抛，让内核的启动回滚逻辑接管。
                throw;
            }
            catch (Exception exception)
            {
                // 存档损坏或读取失败不应阻止进入游戏：记录后继续，用户仍可看到新档界面。
                Debug.LogException(exception);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 通过 UI 服务的 Host 机制推入面板；Factory 里注入会话、本地化与事件总线。
            _ui = services.Resolve<IUIService>();
            var backend = services.Resolve<IUIBackend>();
            var host = backend.CreateHost("Game.Sample", backend.DefaultPanelLayer);
            _view = await _ui.PushHostAsync<SampleGameView>(host, new UIPanelOptions
            {
                Factory = _ => new SampleGameView(_session, localization, services.Resolve<IEventBus>())
            }, cancellationToken);
        }

        /// <summary>关闭示例：关界面、冲刷在途操作、必要时补存档，最后销毁会话与语言资产。</summary>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>关闭完成的任务。</returns>
        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            // 先摘下会话引用并置空字段，避免关闭过程中被其他路径重复使用。
            var session = _session;
            _session = null;
            try
            {
                if (_ui != null && _view != null)
                    await _ui.CloseAsync(_view, cancellationToken);
            }
            catch (Exception exception)
            {
                // 界面关闭失败不应阻断后续的存档与资源释放。
                Debug.LogException(exception);
            }
            finally
            {
                _view = null;
                _ui = null;
            }

            try
            {
                if (session != null)
                {
                    // 等待在途的保存/读取结束，避免「正在写文件时进程退出」留下半截存档。
                    await session.WaitForPendingOperationAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();

                    // 只有存档状态有效且确有未保存变更时才写盘，避免无谓 IO 覆盖旧档。
                    if (session.HasValidSaveState && session.HasUnsavedChanges)
                        await session.SaveAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 仅当取消来自本次令牌时才上抛；在途操作自身的取消不应被误判为关闭被取消。
                throw;
            }
            catch (Exception exception)
            {
                // 关闭阶段的存档失败只能记录：此时已无调用方可以处理异常。
                Debug.LogException(exception);
            }
            finally
            {
                session?.Dispose();

                // 运行时创建的 ScriptableObject 不受场景卸载管理，必须显式 Destroy。
                foreach (var catalog in _catalogs)
                    Object.Destroy(catalog);
                _catalogs.Clear();
            }
        }

        /// <summary>用代码构造一份语言资产，演示词条的最小结构。</summary>
        /// <param name="locale">语言标识。</param>
        /// <param name="entries">键值对列表。</param>
        /// <returns>创建出的资产实例。</returns>
        private static LocalizationCatalog CreateCatalog(string locale, params (string Key, string Value)[] entries)
        {
            var catalog = ScriptableObject.CreateInstance<LocalizationCatalog>();
            catalog.name = $"SampleLocalization-{locale}";
            catalog.Locale = locale;
            catalog.Entries = new List<LocalizationCatalog.Entry>(entries.Length);
            foreach (var entry in entries)
                catalog.Entries.Add(new LocalizationCatalog.Entry { Key = entry.Key, Value = entry.Value });
            return catalog;
        }
    }
}
