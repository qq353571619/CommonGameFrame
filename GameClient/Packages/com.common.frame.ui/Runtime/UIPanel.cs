#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Frame.UI
{
    public abstract class UIPanel : UIView
    {
        public virtual string PanelId => GetType().Name;
        public virtual bool CanGoBack => true;

        internal Task OpenAsync() => OnOpenAsync();
        internal Task CloseAsync() => OnCloseAsync();
        internal Task RevealAsync() => OnRevealAsync();

        internal void NotifyFocused() => OnFocusGained();
        internal void NotifyUnfocused() => OnFocusLost();
        internal void NotifyCovered() => OnCover();
        internal bool NotifyBackRequested() => OnBackRequested();

        protected virtual Task OnOpenAsync() => Task.CompletedTask;
        protected virtual Task OnCloseAsync() => Task.CompletedTask;
        protected virtual Task OnRevealAsync() => Task.CompletedTask;
        protected virtual void OnFocusGained() { }
        protected virtual void OnFocusLost() { }
        protected virtual void OnCover() { }
        protected virtual bool OnBackRequested() => false;
    }

    public interface IUIService : IDisposable, IAsyncDisposable
    {
        UIPanel? CurrentPanel { get; }
        IReadOnlyList<UIPanel> PanelStack { get; }
        int SortingOrder { get; set; }
        IUIWidgetService Widgets { get; }

        Task<T> PushAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;
        Task<T> PushModalAsync<T>(string address, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;
        Task<T> PushHostAsync<T>(IUIViewLease lease, UIPanelOptions? options = null, CancellationToken cancellationToken = default) where T : UIPanel;
        Task<bool> PopAsync(CancellationToken cancellationToken = default);
        Task CloseAsync(UIPanel panel, CancellationToken cancellationToken = default);
        Task<bool> BackAsync(CancellationToken cancellationToken = default);
        bool RequestBack();
        void ClearCache();
    }

    public sealed class UIPanelOptions
    {
        public string? Layer;
        public UICachePolicy? CachePolicy;
        public bool IsModal;
        public Func<IUIViewHost, UIPanel>? Factory;
    }

    public readonly struct PanelShown
    {
        public PanelShown(string panelId) => PanelId = panelId;
        public string PanelId { get; }
    }

    public readonly struct PanelHidden
    {
        public PanelHidden(string panelId) => PanelId = panelId;
        public string PanelId { get; }
    }
}
