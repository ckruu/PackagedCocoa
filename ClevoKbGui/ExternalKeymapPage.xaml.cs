using Microsoft.UI.Xaml;

namespace ClevoKbGui
{
    /// <summary>Keymap tab: category pills + keycode tile grid. All logic and
    /// state live on the host ExternalPage.</summary>
    public sealed partial class ExternalKeymapPage : ExternalTabBase
    {
        public ExternalKeymapPage()
        {
            InitializeComponent();
            // WinUI resolves the entrance transition target from a static list
            // of every element ever marked IsTargetElement and returns the last
            // one even when it is not inside this page (PageShell's ContentHost
            // would otherwise capture this page's transition). Register this
            // page's own body so the sub-tab switch animates the tab content.
            Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(KeymapPanel, true);
        }

        protected override void OnTabShown()
        {
            Host.RenderCategories();
        }

        private void CategoryChip_Click(object sender, RoutedEventArgs e) => Host.CategoryChip_Click(sender, e);

        private void KeycodeChip_Click(object sender, RoutedEventArgs e) => Host.KeycodeChip_Click(sender, e);
    }
}
