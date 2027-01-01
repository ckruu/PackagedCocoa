using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClevoKbGui.Controls;

/// <summary>
/// Home System Usage bar: 4px accent fill (2px radius) over a 2px track,
/// measured off the Home redesign mockup. <see cref="Value"/> is 0..100; the
/// fill is hidden at 0 so an empty row shows only the track.
/// </summary>
public sealed partial class MetricBar : UserControl
{
    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(MetricBar),
            new PropertyMetadata(0.0, (d, _) => ((MetricBar)d).UpdateFill()));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public MetricBar()
    {
        InitializeComponent();
        Root.SizeChanged += (_, _) => UpdateFill();
    }

    private void UpdateFill()
    {
        var width = Root.ActualWidth;
        var pct = double.IsNaN(Value) ? 0 : Math.Clamp(Value, 0, 100);
        if (width <= 0 || pct <= 0)
        {
            Fill.Visibility = Visibility.Collapsed;
            return;
        }

        Fill.Visibility = Visibility.Visible;
        Fill.Width = width * pct / 100.0;
    }
}
