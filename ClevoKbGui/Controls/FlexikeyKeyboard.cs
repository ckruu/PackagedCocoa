using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace ClevoKbGui.Controls;

/// <summary>One physical key of the built-in keyboard as exposed to Flexikey.</summary>
/// <param name="Id">Stable key id (placeholder: layout index "k0".."k101").</param>
/// <param name="Name">Human label used in lists, the target picker and UIA.</param>
/// <param name="Legend">Text drawn on the keycap.</param>
/// <param name="Def">Geometry from Assets/keyboard-builtin.json.</param>
public sealed record FlexikeyKeyInfo(string Id, string Name, string Legend, KeyDef Def);

/// <summary>
/// Flexikey's key catalog: wraps the shared built-in keyboard layout
/// (Assets/keyboard-builtin.json, Controls/KeyboardLayouts.cs) with stable ids
/// and the physical legends drawn on the Flexikey keycaps.
/// TODO(Wave 2): align <see cref="FlexikeyKeyInfo.Id"/> with the real
/// scancode/keycode table the perkeyhook engine uses.
/// </summary>
public static class FlexikeyKeyCatalog
{
    private static IReadOnlyList<FlexikeyKeyInfo>? _builtIn;

    public static IReadOnlyList<FlexikeyKeyInfo> BuiltIn => _builtIn ??= Build(KeyboardLayoutData.BuiltIn);

    private static IReadOnlyList<FlexikeyKeyInfo> Build(KeyboardLayoutData layout)
    {
        var list = new List<FlexikeyKeyInfo>(layout.Keys.Count);
        for (var i = 0; i < layout.Keys.Count; i++)
        {
            var def = layout.Keys[i];
            var label = ResolveLabel(def);
            list.Add(new FlexikeyKeyInfo($"k{i}", label, label, def));
        }
        return list;
    }

    /// <summary>Physical key label: base legend of shifted pairs ("!" -> "1",
    /// ":" -> ";"), "Win"/"Copilot" for icon keys and "Space" for the blank
    /// spacebar, so the keycaps read like the keyboard itself.</summary>
    private static string ResolveLabel(KeyDef key)
    {
        if (key.Icon == KeyIcon.Win)
        {
            return "Win";
        }
        if (key.Icon == KeyIcon.Copilot)
        {
            return "Copilot";
        }

        var label = key.Label ?? "";
        var sub = key.Sub ?? "";
        if (label.Length == 0 && sub.Length == 0)
        {
            return "Space";
        }
        if (label.Length == 1 && sub.Length == 1 && "!@#$%^&*()_+~{}:\"<>?".IndexOf(label[0]) >= 0)
        {
            return sub;
        }
        return label switch
        {
            "CapsLk" => "Caps Lock",
            "Num Lk" => "Num Lock",
            _ => label,
        };
    }
}

/// <summary>
/// Interactive Flexikey keyboard preview: the built-in laptop keyboard rendered
/// as a clean WinUI 3 key grid (theme-aware keycaps from Chips.xaml
/// <c>FlexiKeycapToggleStyle</c>), with a selectable key (accent fill), an
/// accent dot on every key that has an assignment, and a Viewbox that keeps the
/// keycaps legible by scrolling horizontally once the card is narrower than
/// <see cref="MinKeyboardWidth"/>.
/// </summary>
public sealed class FlexikeyKeyboard : UserControl
{
    private const double Unit = 53.5;
    private const double Pad = 4;
    private const double KeyGap = 2.5;
    private const double MinKeyboardWidth = 860;

    private readonly IReadOnlyList<FlexikeyKeyInfo> _keys = FlexikeyKeyCatalog.BuiltIn;
    private readonly List<ToggleButton> _buttons = new();
    private readonly List<Ellipse> _dots = new();
    private readonly HashSet<string> _assigned = new();
    private readonly Viewbox _viewbox;
    private readonly ScrollViewer _scroller;
    private readonly double _canvasWidth;
    private readonly double _canvasHeight;
    private int _selectedIndex = -1;

    /// <summary>Raised when the user picks a key on the keyboard.</summary>
    public event Action<FlexikeyKeyInfo>? KeyClicked;

    /// <summary>Raised when the keyboard starts/stops scrolling sideways
    /// (card narrower than <see cref="MinKeyboardWidth"/>).</summary>
    public event Action<bool>? OverflowChanged;

    /// <summary>True while the key grid is wider than the card and scrolls sideways.</summary>
    public bool IsOverflowing { get; private set; }

    public FlexikeyKeyboard()
    {
        var layout = KeyboardLayoutData.BuiltIn;
        _canvasWidth = layout.WidthUnits * Unit + Pad * 2;
        _canvasHeight = layout.HeightUnits * Unit + Pad * 2;

        var canvas = new Canvas { Width = _canvasWidth, Height = _canvasHeight };
        var keycapStyle = Application.Current.Resources["FlexiKeycapToggleStyle"] as Style;
        var dotStyle = Application.Current.Resources["FlexiKeyDotStyle"] as Style;

        for (var i = 0; i < _keys.Count; i++)
        {
            var info = _keys[i];
            var def = info.Def;
            var x = Pad + def.X * Unit;
            var y = Pad + def.Y * Unit;
            var w = Math.Max(1, def.W * Unit - KeyGap);
            var h = Math.Max(1, def.H * Unit - KeyGap);

            var legend = new TextBlock
            {
                Text = info.Legend,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = info.Legend.Contains(' ') ? TextWrapping.Wrap : TextWrapping.NoWrap,
                LineHeight = 14,
            };
            var content = new Grid();
            content.Children.Add(legend);

            var dot = new Ellipse
            {
                Style = dotStyle,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 4, 0),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
            };
            content.Children.Add(dot);
            _dots.Add(dot);

            var index = i;
            var button = new ToggleButton
            {
                Width = w,
                Height = h,
                Style = keycapStyle,
                Content = content,
            };
            AutomationProperties.SetName(button, info.Name);
            ToolTipService.SetToolTip(button, info.Name);
            button.Click += (_, _) => SelectIndex(index, raiseEvent: true);

            Canvas.SetLeft(button, x);
            Canvas.SetTop(button, y);
            canvas.Children.Add(button);
            _buttons.Add(button);
        }

        _viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = canvas,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = _viewbox,
        };
        _scroller.SizeChanged += (_, e) => ApplyWidth(e.NewSize.Width);
        Content = _scroller;
    }

    public IReadOnlyList<FlexikeyKeyInfo> Keys => _keys;

    public string? SelectedKeyId => _selectedIndex >= 0 ? _keys[_selectedIndex].Id : null;

    /// <summary>Selects a key without raising <see cref="KeyClicked"/> (null clears).</summary>
    public void SetSelectedKey(string? keyId)
    {
        var index = -1;
        if (!string.IsNullOrEmpty(keyId))
        {
            for (var i = 0; i < _keys.Count; i++)
            {
                if (_keys[i].Id == keyId)
                {
                    index = i;
                    break;
                }
            }
        }
        SelectIndex(index, raiseEvent: false);
    }

    /// <summary>Marks which keys carry an assignment (accent dot).</summary>
    public void SetAssignedKeys(IEnumerable<string> keyIds)
    {
        _assigned.Clear();
        foreach (var id in keyIds)
        {
            _assigned.Add(id);
        }
        RefreshMarks();
    }

    private void SelectIndex(int index, bool raiseEvent)
    {
        if (index < 0 || index >= _keys.Count)
        {
            index = -1;
        }
        var changed = index != _selectedIndex;
        _selectedIndex = index;
        RefreshMarks();
        if (raiseEvent && changed && index >= 0)
        {
            KeyClicked?.Invoke(_keys[index]);
        }
    }

    private void RefreshMarks()
    {
        for (var i = 0; i < _buttons.Count; i++)
        {
            var selected = i == _selectedIndex;
            if (_buttons[i].IsChecked != selected)
            {
                _buttons[i].IsChecked = selected;
            }
            var assigned = _assigned.Contains(_keys[i].Id);
            _dots[i].Visibility = assigned && !selected ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(_buttons[i], assigned ? _keys[i].Name + ", assigned" : _keys[i].Name);
        }
    }

    private void ApplyWidth(double available)
    {
        if (available <= 0)
        {
            return;
        }
        var overflow = available < MinKeyboardWidth - 0.5;
        var width = Math.Max(MinKeyboardWidth, available);
        _viewbox.Width = width;
        _viewbox.Height = width * _canvasHeight / _canvasWidth;
        if (overflow != IsOverflowing)
        {
            IsOverflowing = overflow;
            _scroller.HorizontalScrollBarVisibility = overflow
                ? ScrollBarVisibility.Auto
                : ScrollBarVisibility.Disabled;
            OverflowChanged?.Invoke(overflow);
        }
    }
}
