using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace ClevoKbGui.Controls;

/// <summary>
/// Page content root: a StackPanel whose width is exactly
/// min(viewport, PageContentMaxWidth) — identical on every page at a given
/// window size, so the content edges align by construction (DESIGN_SYSTEM.md §1).
/// Plain panels get no UIA peer in WinUI 3, so this also reports one;
/// Verify-PageAlignment.ps1 measures this element ("PageContentRoot").
/// The width is decided in MeasureOverride because a Stretch+MaxWidth panel
/// inside a ScrollViewer gets re-arranged at a bogus horizontal offset by the
/// ScrollContentPresenter whenever its desired width changes after async content
/// loads (observed on this Insider build), and an externally set Width applied
/// from layout events silently never sticks.
/// </summary>
public class PageRootPanel : StackPanel
{
    private double _columnWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        var max = ColumnMaxWidth();
        // The shell's ScrollViewer (HorizontalScrollBarVisibility=Disabled)
        // constrains this panel to the viewport width; hug-sized callers pass
        // infinity, where the column simply takes the token width.
        var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
            ? Math.Min(availableSize.Width, max)
            : max;
        // Re-measure children with the final column constraint so stretch
        // children (cards, grids) fill the column edge to edge.
        var inner = base.MeasureOverride(new Size(width, availableSize.Height));
        _columnWidth = width;
        return new Size(width, inner.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        return base.ArrangeOverride(new Size(_columnWidth, finalSize.Height));
    }

    private static double ColumnMaxWidth()
    {
        try
        {
            return (double)Application.Current.Resources["PageContentMaxWidth"];
        }
        catch
        {
            return 1080;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}

/// <summary>
/// The single page-chrome control (see PageShell.xaml). Page chrome values are
/// not settable here on purpose — they live only in Themes/Chips.xaml.
/// </summary>
public sealed partial class PageShell : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PageShell),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty PageContentProperty =
        DependencyProperty.Register(nameof(PageContent), typeof(UIElement), typeof(PageShell),
            new PropertyMetadata(null, OnPageContentChanged));

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>The page's sections. Distinct from UserControl.Content so the
    /// shell's own ScrollViewer/StackPanel layout cannot be replaced.</summary>
    public UIElement PageContent
    {
        get => (UIElement)GetValue(PageContentProperty);
        set => SetValue(PageContentProperty, value);
    }

    public PageShell()
    {
        InitializeComponent();

        // WinUI's built-in page-refresh entrance (EntranceNavigationTransitionInfo,
        // the Windows 11 Settings page transition) animates the element marked
        // IsTargetElement instead of the whole page. Target the body: the title
        // stays static and switches on the click frame (see SetTitleVisible),
        // while the body fades out / slides in from +140 DIP.
        Microsoft.UI.Xaml.Media.Animation.EntranceNavigationTransitionInfo.SetIsTargetElement(ContentHost, true);

        // Alignment telemetry (DESIGN_SYSTEM.md §1): publishes this page's exact
        // content-root geometry to %LocalAppData%\ClevoKb\layout-feed.log so
        // Test\Build\Tools\Verify-PageAlignment.ps1 can assert identical edges
        // on every page. UIA drives the navigation, but this Insider build's UIA
        // rect marshaling returns corrupted values for panel elements, so the
        // authoritative numbers come from the layout engine itself.
        Root.LayoutUpdated += OnRootLayoutUpdated;
        Root.Unloaded += (_, _) => _lastFeed = null;
    }

    /// <summary>
    /// Shows or hides the page title without animating it. The shell hides the
    /// outgoing page's title the instant navigation starts (only ContentHost is
    /// the entrance transition target, so the title would otherwise linger for
    /// the 150 ms exit fade) and reveals the incoming page's title immediately.
    /// </summary>
    public void SetTitleVisible(bool visible)
    {
        TitleText.Opacity = visible ? 1 : 0;
    }

    /// <summary>
    /// Resets the page scroll to the top. Called by the shell after every
    /// top-level navigation: pages are cached (NavigationCacheMode=Enabled),
    /// so without this a revisit restores the previous scroll offset.
    /// The deferral matters for a first navigation, where ChangeView before
    /// the content has laid out would be a no-op.
    /// </summary>
    public void ScrollToTop()
    {
        if (!Scroller.IsLoaded)
        {
            Scroller.Loaded += ResetOnce;
        }
        else
        {
            DispatcherQueue.TryEnqueue(Reset);
        }
    }

    private void ResetOnce(object sender, RoutedEventArgs e)
    {
        Scroller.Loaded -= ResetOnce;
        Reset();
    }

    private void Reset()
    {
        Scroller.ChangeView(null, 0, null, true);
        Scroller.UpdateLayout();
    }

    private string? _lastFeed;

    private void OnRootLayoutUpdated(object? sender, object e)
    {
        try
        {
            var origin = Root.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
            var line = $"PageShell[{Title}] x={origin.X:0.##} y={origin.Y:0.##} w={Root.ActualWidth:0.##} h={Root.ActualHeight:0.##}";
            if (line == _lastFeed)
            {
                return;
            }
            _lastFeed = line;
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                    "ClevoKb", "layout-feed.log"),
                line + Environment.NewLine);
        }
        catch
        {
            // Telemetry must never break layout.
        }
    }

    private static void OnPageContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var shell = (PageShell)d;
        if (shell.ContentHost != null)
        {
            shell.ContentHost.Content = e.NewValue;
        }
    }
}
