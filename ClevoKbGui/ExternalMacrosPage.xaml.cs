using Microsoft.UI.Xaml;

namespace ClevoKbGui
{
    /// <summary>Macros tab: slot chips, Record/Code segments, editor + byte
    /// meter. All logic and state live on the host ExternalPage.</summary>
    public sealed partial class ExternalMacrosPage : ExternalTabBase
    {
        public ExternalMacrosPage()
        {
            InitializeComponent();
            // WinUI resolves the entrance transition target from a static list
            // of every element ever marked IsTargetElement and returns the last
            // one even when it is not inside this page (PageShell's ContentHost
            // would otherwise capture this page's transition). Register this
            // page's own body so the sub-tab switch animates the tab content.
            Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(MacrosPanel, true);
        }

        protected override void OnTabShown()
        {
            Host.RenderMacroChips();
            Host.RenderMacroEditor();
        }

        private void MacroChip_Click(object sender, RoutedEventArgs e) => Host.MacroChip_Click(sender, e);

        private void RecordMode_Click(object sender, RoutedEventArgs e) => Host.RecordMode_Click(sender, e);

        private void CodeMode_Click(object sender, RoutedEventArgs e) => Host.CodeMode_Click(sender, e);

        private void RecordStart_Click(object sender, RoutedEventArgs e) => Host.RecordStart_Click(sender, e);

        private void MacroSave_Click(object sender, RoutedEventArgs e) => Host.MacroSave_Click(sender, e);

        private void MacroUndo_Click(object sender, RoutedEventArgs e) => Host.MacroUndo_Click(sender, e);

        private void MacroDelete_Click(object sender, RoutedEventArgs e) => Host.MacroDelete_Click(sender, e);

        private void MacroEdit_Click(object sender, RoutedEventArgs e) => Host.MacroEdit_Click(sender, e);

        private void MacroDelay_Click(object sender, RoutedEventArgs e) => Host.MacroDelay_Click(sender, e);

        private void MacroCode_TextChanged(object sender, Microsoft.UI.Xaml.Controls.TextChangedEventArgs e)
            => Host.MacroCode_TextChanged(sender, e);
    }
}
