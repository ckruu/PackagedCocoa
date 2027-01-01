using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace ClevoKbGui
{
    /// <summary>Lightning tab: backlight expander, Sync card and the Effects
    /// section (picker + Favorite/Recent/All chip groups). All logic and state
    /// live on the host ExternalPage.</summary>
    public sealed partial class ExternalLightningPage : ExternalTabBase
    {
        public ExternalLightningPage()
        {
            InitializeComponent();
            // WinUI resolves the entrance transition target from a static list
            // of every element ever marked IsTargetElement and returns the last
            // one even when it is not inside this page (PageShell's ContentHost
            // would otherwise capture this page's transition). Register this
            // page's own body so the sub-tab switch animates the tab content.
            Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(LightningPanel, true);
        }

        protected override void OnTabShown()
        {
            Host.RenderState();
        }

        private void BrightnessSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
            => Host.BrightnessSlider_ValueChanged(sender, e);

        private void SpeedSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
            => Host.SpeedSlider_ValueChanged(sender, e);

        private void ColorPick_ColorChanged(object sender, Microsoft.UI.Xaml.Controls.ColorChangedEventArgs args)
            => Host.ColorPick_ColorChanged(sender, args);

        private void BacklightToggle_Toggled(object sender, RoutedEventArgs e) => Host.BacklightToggle_Toggled(sender, e);

        private void Sync_Toggled(object sender, RoutedEventArgs e) => Host.Sync_Toggled(sender, e);

        private void EffectPill_Click(object sender, RoutedEventArgs e) => Host.EffectPill_Click(sender, e);

        private void EffectChip_Click(object sender, RoutedEventArgs e) => Host.EffectChip_Click(sender, e);

        private void RecentChevron_Click(object sender, RoutedEventArgs e) => Host.RecentChevron_Click(sender, e);

        private void PinMenu_Opening(object sender, object e) => Host.PinMenu_Opening(sender, e);

        private void PinMenu_Click(object sender, RoutedEventArgs e) => Host.PinMenu_Click(sender, e);

        /// <summary>Keeps the clip rectangle in sync with the animated height so
        /// the child card's content never spills outside its shrinking bounds.</summary>
        private void AllEffectsClip_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is Grid grid && grid.Clip is RectangleGeometry clip)
            {
                clip.Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            }
        }
    }
}
