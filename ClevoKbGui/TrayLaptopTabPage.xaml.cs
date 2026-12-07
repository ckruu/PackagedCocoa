using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui
{
    /// <summary>
    /// Laptop tab of the tray flyout: profile, fan, built-in keyboard,
    /// FlexiCharge and OSD sections, built by TrayFlyoutWindow into
    /// LaptopHost. Every Frame navigation creates a NEW instance;
    /// OnNavigatedTo hands it to the host.
    /// </summary>
    public sealed partial class TrayLaptopTabPage : Page
    {
        public TrayLaptopTabPage()
        {
            InitializeComponent();
        }

        /// <summary>The flyout host, handed over in OnNavigatedTo.</summary>
        internal TrayFlyoutWindow? Host { get; private set; }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            Host = e.Parameter as TrayFlyoutWindow;
            Host?.AttachLaptopTab(this);
        }
    }
}
