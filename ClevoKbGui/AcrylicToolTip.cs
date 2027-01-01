using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace ClevoKbGui
{
    /// <summary>
    /// Template root of the app's implicit ToolTip style (Themes/ToolTip.xaml).
    ///
    /// WinUI 3's stock ToolTip paints an in-app AcrylicBrush (ToolTipBackgroundBrush
    /// = AcrylicInAppFillColorDefaultBrush). In-app acrylic can only blur content
    /// inside the same window, and a ToolTip is shown in its own top-level popup
    /// window with nothing behind it, so it renders as a flat #2C2C2C box with no
    /// backdrop. On Loaded this attaches the same always-input-active desktop
    /// acrylic controller the tray flyout and tray menus use to the ToolTip's
    /// internal Popup (Popup.SystemBackdrop), so the popup window samples and
    /// blurs the desktop behind it like the Windows 11 / WinUI 2 tooltips.
    ///
    /// The style paints no background of its own (Background=Transparent) and
    /// keeps the stock ToolTip metrics: 12 px text, 9,6,9,8 padding, 1 px
    /// SurfaceStrokeColorFlyout border, 4 px ControlCornerRadius, drop shadow.
    /// </summary>
    public sealed class AcrylicToolTipRoot : ContentPresenter
    {
        // Shared across every ToolTip: the backdrop keeps one controller per
        // connected popup target (AlwaysActiveAcrylicBackdrop), so several
        // tooltips (or one re-opened popup) connect and disconnect cleanly.
        private static readonly AlwaysActiveAcrylicBackdrop TooltipBackdrop = new("tooltip");

        public AcrylicToolTipRoot()
        {
            Loaded += (_, _) => Attach(allowRetry: true);
        }

        private void Attach(bool allowRetry)
        {
            try
            {
                // The template root's visual parent chain is root <- ToolTip <-
                // popup Canvas; the ToolTip's logical Parent is the internal Popup
                // that hosts the tooltip window.
                ToolTip? tip = null;
                DependencyObject? node = this;
                while (node is not null && tip is null)
                {
                    if (node is ToolTip t)
                    {
                        tip = t;
                    }
                    node = VisualTreeHelper.GetParent(node);
                }
                if (tip is null)
                {
                    return;
                }
                if (tip.Parent is Popup popup)
                {
                    if (!ReferenceEquals(popup.SystemBackdrop, TooltipBackdrop))
                    {
                        popup.SystemBackdrop = TooltipBackdrop;
                    }
                }
                else if (allowRetry)
                {
                    // The ToolTip can be loaded a beat before it is parented to
                    // its Popup; retry once on the next dispatcher turn.
                    DispatcherQueue.TryEnqueue(() => Attach(allowRetry: false));
                }
            }
            catch (Exception ex)
            {
                App.Log("tooltip backdrop attach failed: " + ex.Message);
            }
        }
    }
}
