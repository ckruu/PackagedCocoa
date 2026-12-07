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
