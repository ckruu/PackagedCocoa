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
        }

        protected override void OnTabShown()
        {
            Host.RenderCategories();
        }

        private void CategoryChip_Click(object sender, RoutedEventArgs e) => Host.CategoryChip_Click(sender, e);

        private void KeycodeChip_Click(object sender, RoutedEventArgs e) => Host.KeycodeChip_Click(sender, e);
    }
}
