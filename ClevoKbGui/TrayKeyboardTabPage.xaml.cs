using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui
{
    /// <summary>
    /// Keyboard tab of the tray flyout (batch item 1): hosts the per-device
    /// blocks, which TrayFlyoutWindow builds into DeviceHost. Every Frame
    /// navigation creates a NEW instance; OnNavigatedTo hands it to the host
    /// (the ExternalPage RegisterTab pattern).
    /// </summary>
    public sealed partial class TrayKeyboardTabPage : Page
    {
        public TrayKeyboardTabPage()
        {
            InitializeComponent();
            // WinUI resolves the entrance transition target from a static list
            // of every element ever marked IsTargetElement and returns the last
            // one even when it is not inside this page (PageShell's ContentHost
            // would otherwise capture this page's transition). Register this
            // page's own body so the flyout tab switch animates the tab content.
            Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(PageScroll, true);
        }

        /// <summary>The flyout host, handed over in OnNavigatedTo.</summary>
        internal TrayFlyoutWindow? Host { get; private set; }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Host = e.Parameter as TrayFlyoutWindow;
            Host?.AttachKeyboardTab(this);
        }
    }
}
