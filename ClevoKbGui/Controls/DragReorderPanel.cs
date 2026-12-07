using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace ClevoKbGui.Controls;

/// <summary>One reorderable tray-layout row: a stable key, a label and a
/// visibility flag bound to the row's switch.</summary>
public sealed class TrayLayoutItem
{
    public TrayLayoutItem(string key, string label, bool visible)
    {
        Key = key;
        Label = label;
        Visible = visible;
    }

    public string Key { get; }

    public string Label { get; }

    public bool Visible { get; set; }
}

/// <summary>
/// A short list whose rows can be reordered with press-and-hold pointer drag
/// and toggled visible/hidden. The drop point is shown as a 2 px accent
/// insertion bar in a non-hit-testing Canvas overlay, so rows never shift
/// under the pointer while dragging. <see cref="Changed"/> fires for both a
/// reorder and a visibility toggle; callers persist from <see cref="Items"/>.
/// </summary>
public sealed class DragReorderPanel : UserControl
{
    private const int HoldMs = 350;
    private const double CancelMovePx = 8.0;

    private readonly StackPanel _host;
    private readonly Canvas _overlay;
    private readonly Border _indicator;
    private readonly List<TrayLayoutItem> _items = new();
    private readonly List<FrameworkElement> _rows = new();
    private readonly List<FrameworkElement> _handles = new();

    private DispatcherQueueTimer? _holdTimer;
    private FrameworkElement? _dragHandle;
    private TrayLayoutItem? _dragItem;
    private Pointer? _dragPointer;
    private uint _pointerId;
    private Point _pressPoint;
    private bool _pressed;
    private bool _dragging;
    private double _indicatorY;
    private int _targetIndex;

    public DragReorderPanel()
    {
        _host = new StackPanel { Spacing = 0 };
        _overlay = new Canvas { IsHitTestVisible = false };
        _indicator = new Border
        {
            Style = (Style)Application.Current.Resources["TrayInsertIndicatorStyle"],
            Visibility = Visibility.Collapsed,
        };
        _overlay.Children.Add(_indicator);
        _indicator.SizeChanged += (_, _) => Canvas.SetLeft(_indicator, 0);

        var root = new Grid();
        root.Children.Add(_host);
        root.Children.Add(_overlay);
        root.SizeChanged += (_, _) => _indicator.Width = root.ActualWidth;
        Content = root;
    }

    /// <summary>Raised after a reorder or a visibility toggle.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<TrayLayoutItem> Items => _items;

    public void SetItems(IEnumerable<TrayLayoutItem> items)
    {
        CancelDrag();
        _items.Clear();
        _items.AddRange(items);
        Rebuild();
    }

    private void Rebuild()
    {
        _host.Children.Clear();
        _rows.Clear();
        _handles.Clear();
        foreach (var item in _items)
        {
            var (row, handle) = BuildRow(item);
            _rows.Add(row);
            _handles.Add(handle);
            _host.Children.Add(row);
        }
    }

    private (FrameworkElement Row, FrameworkElement Handle) BuildRow(TrayLayoutItem item)
    {
        var row = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(12, 7, 12, 7),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Tag = item,
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

        // The grip + label is the drag surface; the switch stays independent
        // so a tap on it can never start a drag.
        var handle = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        handle.Children.Add(new FontIcon
        {
            Glyph = "\uE76F", // GripperBarHorizontal
            FontSize = 16,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Center,
        });
        handle.Children.Add(new TextBlock
        {
            Text = item.Label,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var toggle = new ToggleSwitch
        {
            IsOn = item.Visible,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, item.Label);
        toggle.Toggled += (_, _) =>
        {
            item.Visible = toggle.IsOn;
            Changed?.Invoke(this, EventArgs.Empty);
        };

        Grid.SetColumn(handle, 0);
        Grid.SetColumn(toggle, 2);
        row.Children.Add(handle);
        row.Children.Add(toggle);

        handle.PointerPressed += (s, e) => OnHandlePressed(handle, item, e);
        handle.PointerMoved += OnHandleMoved;
        handle.PointerReleased += (s, e) => OnHandleReleased(handle, e);
        handle.PointerCaptureLost += (_, _) => CancelDrag();
        handle.PointerCanceled += (_, _) => CancelDrag();

        return (row, handle);
    }

    private void OnHandlePressed(FrameworkElement handle, TrayLayoutItem item, PointerRoutedEventArgs e)
    {
        if (_dragging)
        {
            return;
        }

        _pressed = true;
        _pressPoint = e.GetCurrentPoint(handle).Position;
        _pointerId = e.Pointer.PointerId;
        _dragPointer = e.Pointer;
        _dragHandle = handle;
        _dragItem = item;

        _holdTimer ??= CreateHoldTimer();
        _holdTimer.Stop();
        _holdTimer.Start();
    }

    private DispatcherQueueTimer CreateHoldTimer()
    {
        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(HoldMs);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_pressed && !_dragging)
            {
                BeginDrag();
            }
        };
        return timer;
    }

    private void OnHandleMoved(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId)
        {
            return;
        }

        var handle = (FrameworkElement)sender;
        var pos = e.GetCurrentPoint(handle).Position;

        if (!_dragging)
        {
            if (Math.Abs(pos.X - _pressPoint.X) > CancelMovePx || Math.Abs(pos.Y - _pressPoint.Y) > CancelMovePx)
            {
                // Scrolling / a tap: not a long-press.
                _pressed = false;
                _holdTimer?.Stop();
            }
            return;
        }

        UpdateIndicator(handle, pos.Y + RowTop(handle));
        e.Handled = true;
    }

    private void BeginDrag()
    {
        if (_dragHandle is null || _dragItem is null)
        {
            return;
        }

        _dragging = true;
        _pressed = false;
        if (_dragPointer is not null)
        {
            _dragHandle.CapturePointer(_dragPointer);
        }
        var row = RowOf(_dragItem);
        if (row is not null)
        {
            row.Opacity = 0.45;
        }
        _targetIndex = _items.IndexOf(_dragItem);
        UpdateIndicator(_dragHandle, _pressPoint.Y + RowTop(_dragHandle));
        _indicator.Visibility = Visibility.Visible;
    }

    private double RowTop(FrameworkElement element)
    {
        try
        {
            return element.TransformToVisual((UIElement)Content).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            return 0;
        }
    }

    private FrameworkElement? RowOf(TrayLayoutItem item) =>
        _rows.FirstOrDefault(r => ReferenceEquals(r.Tag, item));

    private void UpdateIndicator(FrameworkElement handle, double pointerY)
    {
        var root = (UIElement)Content;
        var tops = new double[_rows.Count];
        var mids = new double[_rows.Count];
        for (var i = 0; i < _rows.Count; i++)
        {
            try
            {
                tops[i] = _rows[i].TransformToVisual(root).TransformPoint(new Point(0, 0)).Y;
                mids[i] = tops[i] + _rows[i].ActualHeight / 2;
            }
            catch
            {
                tops[i] = 0;
                mids[i] = 0;
            }
        }

        var index = _rows.Count;
        for (var i = 0; i < mids.Length; i++)
        {
            if (pointerY < mids[i])
            {
                index = i;
                break;
            }
        }

        _targetIndex = index;
        _indicatorY = index switch
        {
            0 => Math.Max(0, tops.Length > 0 ? tops[0] - 2 : 0),
            _ when index >= _rows.Count => (_rows.Count > 0 ? tops[^1] + _rows[^1].ActualHeight : 0) + 2,
            _ => tops[index] - 2,
        };
        Canvas.SetTop(_indicator, _indicatorY);
        _indicator.Visibility = Visibility.Visible;
    }

    private void OnHandleReleased(FrameworkElement handle, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId != _pointerId)
        {
            return;
        }

        _pressed = false;
        _holdTimer?.Stop();

        if (!_dragging)
        {
            Release(handle, e.Pointer);
            ResetDragState();
            return;
        }

        var from = _items.IndexOf(_dragItem!);
        var to = _targetIndex;
        if (from >= 0)
        {
            _items.RemoveAt(from);
            if (to > from)
            {
                to--;
            }
            to = Math.Clamp(to, 0, _items.Count);
            _items.Insert(to, _dragItem!);
        }

        Release(handle, e.Pointer);
        ResetDragState();
        Rebuild();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Release(FrameworkElement handle, Pointer pointer)
    {
        try
        {
            handle.ReleasePointerCapture(pointer);
        }
        catch
        {
            // Already released.
        }
    }

    private void CancelDrag()
    {
        _pressed = false;
        _holdTimer?.Stop();
        ResetDragState();
    }

    private void ResetDragState()
    {
        _dragging = false;
        _indicator.Visibility = Visibility.Collapsed;
        if (_dragItem is not null && RowOf(_dragItem) is { } row)
        {
            row.Opacity = 1;
        }
        _dragItem = null;
        _dragHandle = null;
    }
}
