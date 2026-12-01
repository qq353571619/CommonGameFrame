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
    [UnityEngine.Scripting.Preserve]
    public sealed class SampleGameModule : ModuleBase
    {
        private static readonly string[] ModuleDependencies = { "Frame.Data", "Frame.Gameplay", "Frame.Input", "Frame.Localization", "Frame.UI" };
        private readonly List<LocalizationCatalog> _catalogs = new();
        private SampleGameSession? _session;
        private SampleGameView? _view;
        private IUIService? _ui;

        public override string Id => "Game.Sample";
        public override IReadOnlyList<string> Dependencies => ModuleDependencies;
        public override int InitializeOrder => 1000;

        public override void ConfigureServices(IServiceRegistry services)
        {
            services.RegisterFactory<SampleGameSession>(resolver => new SampleGameSession(
                resolver.Resolve<TickDispatcher>(),
                resolver.Resolve<ISaveService>(),
                resolver.Resolve<IEconomyService>(),
                resolver.Resolve<IInputService>(),
                resolver.Resolve<ILocalizationService>()));
        }

        public override async Task InitializeAsync(IServiceResolver services, CancellationToken cancellationToken)
        {
            var localization = services.Resolve<ILocalizationService>();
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
            _catalogs.Add(english);
            _catalogs.Add(chinese);
            localization.AddCatalog(english);
            localization.AddCatalog(chinese);
            localization.SetFallbackChain("en", "zh-Hans");
            var preferredLocale = Application.systemLanguage is SystemLanguage.ChineseSimplified or SystemLanguage.ChineseTraditional
                ? "zh-Hans"
                : "en";
            localization.SetLocale(preferredLocale);

            _session = services.Resolve<SampleGameSession>();
            var flow = services.Resolve<IGameFlowService>();
            flow.Enter(GameFlowState.Loading);
            flow.StartSession(GameMode.SinglePlayer, "local-player", "sample-session");
            services.Resolve<IInputService>().SwitchMap("UI");
            try
            {
                await _session.LoadAsync();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }

            cancellationToken.ThrowIfCancellationRequested();
            _ui = services.Resolve<IUIService>();
            var backend = services.Resolve<IUIBackend>();
            var host = backend.CreateHost("Game.Sample", backend.DefaultPanelLayer);
            _view = await _ui.PushHostAsync<SampleGameView>(host, new UIPanelOptions
            {
                Factory = _ => new SampleGameView(_session, localization, services.Resolve<IEventBus>())
            }, cancellationToken);
        }

        public override async Task ShutdownAsync(CancellationToken cancellationToken)
        {
            var session = _session;
            _session = null;
            try
            {
                if (_ui != null && _view != null)
                    await _ui.CloseAsync(_view, cancellationToken);
            }
            catch (Exception exception)
            {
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
                    await session.WaitForPendingOperationAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (session.HasValidSaveState && session.HasUnsavedChanges)
                        await session.SaveAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
            finally
            {
                session?.Dispose();
                foreach (var catalog in _catalogs)
                    Object.Destroy(catalog);
                _catalogs.Clear();
            }
        }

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
