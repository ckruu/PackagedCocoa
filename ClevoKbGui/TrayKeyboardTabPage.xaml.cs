using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui
{
    /// <summary>
    /// Keyboard tab of the tray flyout (batch item 1): hosts everything the
    /// flyout showed before the Laptop/Keyboard split — the global sync row
    /// and the per-device blocks, which TrayFlyoutWindow builds into
    /// DeviceHost. Every Frame navigation creates a NEW instance; OnNavigatedTo
    /// hands it to the host (the ExternalPage RegisterTab pattern).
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

        /// <summary>Pass-through (the toggle logic lives on the host, which
        /// owns the shared state — same pattern as the External tab pages).</summary>
        internal void SyncToggle_Toggled(object sender, RoutedEventArgs e) =>
            Host?.SyncToggle_Toggled(sender, e);
    }
}
