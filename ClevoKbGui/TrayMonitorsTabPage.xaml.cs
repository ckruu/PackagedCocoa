using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui
{
    /// <summary>
    /// Monitors tab of the tray flyout: Link brightness, display Mode tiles
    /// and per-monitor controls, built by TrayFlyoutWindow into MonitorsHost.
    /// Every Frame navigation creates a NEW instance; OnNavigatedTo hands it
    /// to the host.
    /// </summary>
    public sealed partial class TrayMonitorsTabPage : Page
    {
        public TrayMonitorsTabPage()
        {
            InitializeComponent();
            // Register this page's own body as the entrance transition target
            // (see TrayLaptopTabPage for why).
            Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(PageScroll, true);
        }

        /// <summary>The flyout host, handed over in OnNavigatedTo.</summary>
        internal TrayFlyoutWindow? Host { get; private set; }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Host = e.Parameter as TrayFlyoutWindow;
            Host?.AttachMonitorsTab(this);
        }
    }
}
