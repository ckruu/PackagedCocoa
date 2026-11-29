using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui
{
    /// <summary>
    /// Base for the VIA keyboard page's tab pages (Keymap / Macros / Lightning).
    /// The tab pages are thin views: all state and logic live on the shell
    /// <see cref="ExternalPage"/> (which also owns the device card, the preview
    /// and the SelectorBar), passed here as the navigation parameter. Fresh page
    /// instances arrive on every tab switch (the host Frame runs with
    /// IsNavigationStackEnabled="False", per the WinUI Gallery SelectorBar
    /// pattern), so OnTabShown re-renders from the host's state each time.
    /// </summary>
    public abstract class ExternalTabBase : Microsoft.UI.Xaml.Controls.Page
    {
        protected ExternalPage Host = null!;

        protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Host = e.Parameter as ExternalPage
                ?? throw new InvalidOperationException("External tab navigated without a host");
            Host.RegisterTab(this);
            OnTabShown();
        }

        protected override void OnNavigatedFrom(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
        {
            Host.UnregisterTab(this);
            base.OnNavigatedFrom(e);
        }

        /// <summary>Called after the host is wired; re-renders from host state.</summary>
        protected abstract void OnTabShown();
    }
}
