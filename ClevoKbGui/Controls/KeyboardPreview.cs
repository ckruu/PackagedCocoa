using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using System;
using System.Collections.Generic;
using System.IO;

namespace ClevoKbGui.Controls
{
    /// <summary>
    /// Data-driven keyboard backlight preview: renders any <see cref="KeyboardLayoutData"/>
    /// (unit-accurate {x,y,w,h} keycap rects measured from the reference mockups) inside a
    /// Viewbox, with every keycap lit by the glow colour the active lighting state carries.
    /// Icons (Windows / Copilot) render as real vector assets via SvgImageSource; the
    /// Essential75's rotary encoder renders as a knob that follows the same glow.
    /// </summary>
    public sealed class KeyboardPreview : UserControl
    {
        private readonly List<Border> _glowLayers = new();
        private readonly List<Border> _caps = new();
        private readonly List<TextBlock> _labels = new();
        private readonly List<Border> _keyGlows = new();         // index = layout.Keys order
        private readonly List<TextBlock?> _keyPrimaries = new(); // primary legend per key
        private readonly List<string> _physicalLegends = new();  // original legends
        private int _selectedKey = -1;

        /// <summary>Raised when a keycap is clicked (index into LayoutData.Keys).</summary>
        public event Action<int>? KeyClicked;

        private SolidColorBrush _glowFillBrush = new(Colors.Transparent);
        private SolidColorBrush _glowBorderBrush = new(Colors.Transparent);
        private SolidColorBrush _capBrush = new(Colors.Transparent);
        private SolidColorBrush _labelBrush = new(Colors.Transparent);
        private readonly SolidColorBrush _idleLabelBrush = new(Color.FromArgb(0xFF, 0x5A, 0x5A, 0x5A));
        private readonly SolidColorBrush _idleCapBrush = new(Color.FromArgb(0xFF, 0x14, 0x14, 0x14));
        private readonly SolidColorBrush _idleBorderBrush = new(Color.FromArgb(0xFF, 0x2A, 0x2A, 0x2A));

        // Keymap selection outline. A single cached brush (not a per-frame
        // allocation) — SetSelectedKey is called every preview tick.
        private readonly SolidColorBrush _accentBrush = new(Color.FromArgb(0xFF, 0xF8, 0xB4, 0xA0));

        private static readonly string AssetDir =
            System.IO.Path.Combine(AppContext.BaseDirectory, "Assets");

        /// <summary>Convenience for the built-in laptop keyboard.</summary>
        public KeyboardPreview() : this(KeyboardLayoutData.BuiltIn)
        {
        }

        /// <summary>
        /// Layout selector for XAML instantiation ("builtin" | "esse75") — swaps the
        /// rendered layout at construction time.
        /// </summary>
        public string LayoutName
        {
            get => _layoutName;
            set
            {
                _layoutName = value;
                var layout = value == "esse75"
                    ? KeyboardLayoutData.Essential75
                    : KeyboardLayoutData.BuiltIn;
                var viewbox = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    Child = BuildKeyboard(layout),
                };
                Content = viewbox;
            }
        }
        private string _layoutName = "builtin";

        /// <summary>
        /// Flat keymap look (VIA KB mockups): dark unlit keycaps, ONE centered
        /// white legend (the physical label), no glow border, dark knob. The
        /// lighting preview keeps the glow look. Rebuilds the canvas when set.
        /// </summary>
        public bool FlatKeycaps
        {
            get => _flatKeycaps;
            set
            {
                if (_flatKeycaps == value) { return; }
                _flatKeycaps = value;
                LayoutName = _layoutName; // rebuilds with the new style
            }
        }
        private bool _flatKeycaps;

        public KeyboardPreview(KeyboardLayoutData layout)
        {
            var viewbox = new Viewbox
            {
                Stretch = Stretch.Uniform,
                Child = BuildKeyboard(layout),
            };
            Content = viewbox;
            SetState(Color.FromArgb(0xFF, 0x6D, 0xFF, 0x00), 100, true);
        }

        /// <summary>Updates the whole keyboard to the given glow/brightness state.
        /// Flat mode keeps the tighter mockup geometry but tints the same way —
        /// both pages share the live effect preview.</summary>
        public void SetState(Color glow, int brightnessPercent, bool lit)
        {
            var percent = System.Math.Clamp(brightnessPercent, 0, 100);

            // Every keycap / glow layer / legend shares one of these four brush
            // INSTANCES (assigned once in BuildKeyboard), so mutating each brush
            // colour is enough — the framework propagates the change to all
            // elements that reference it. The previous implementation re-assigned
            // the brush to every element every frame (~240 dependency-property
            // writes + a full Viewbox re-render per 33 ms tick). Comparing before
            // writing also makes a static effect a near no-op.
            if (lit)
            {
                var scale = 0.12f + 0.88f * (percent / 100f);
                var scaled = ScaleColor(glow, scale);

                SetBrushColor(_glowFillBrush, Color.FromArgb(0x26, glow.R, glow.G, glow.B));
                SetBrushColor(_glowBorderBrush, Color.FromArgb(0x8C, scaled.R, scaled.G, scaled.B));
                SetBrushColor(_capBrush, Blend(Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B), scaled, 0.14f));
                SetBrushColor(_labelBrush, scaled);
            }
            else
            {
                SetBrushColor(_glowFillBrush, Colors.Transparent);
                SetBrushColor(_glowBorderBrush, _flatKeycaps ? Colors.Transparent : _idleBorderBrush.Color);
                SetBrushColor(_capBrush, _flatKeycaps ? _flatCapBrush.Color : _idleCapBrush.Color);
                SetBrushColor(_labelBrush, _flatKeycaps ? _flatLabelBrush.Color : _idleLabelBrush.Color);
            }
        }

        private static void SetBrushColor(SolidColorBrush brush, Color color)
        {
            if (brush.Color != color)
            {
                brush.Color = color;
            }
        }

        /// <summary>
        /// Overrides the primary legend of every key (keymap mode shows the
        /// assigned keycode per key). Null entries restore the physical legend.
        /// </summary>
        public void SetKeyLabels(IReadOnlyList<string?> labels)
        {
            for (var i = 0; i < _keyPrimaries.Count && i < labels.Count; i++)
            {
                if (_keyPrimaries[i] is { } tb)
                {
                    tb.Text = labels[i] ?? _physicalLegends[i];
                }
            }
        }

        /// <summary>Highlights one key as the keymap editor's current selection (-1 clears).</summary>
        public void SetSelectedKey(int index)
        {
            // Called every preview tick — only touch the visual tree when the
            // selection actually changes (and reuse the cached accent brush).
            if (index == _selectedKey)
            {
                return;
            }

            if (_selectedKey >= 0 && _selectedKey < _keyGlows.Count)
            {
                _keyGlows[_selectedKey].BorderBrush = _glowBorderBrush;
                _keyGlows[_selectedKey].BorderThickness = new Thickness(1);
            }
            _selectedKey = index;
            if (index >= 0 && index < _keyGlows.Count)
            {
                _keyGlows[index].BorderBrush = _accentBrush;
                _keyGlows[index].BorderThickness = new Thickness(2);
            }
        }

        private UIElement BuildKeyboard(KeyboardLayoutData layout)
        {
            // Rebuilds (LayoutName swaps) must start from empty per-key lists or the
            // stale built-in entries shift every index (keymap clicks would map to
            // the wrong key).
            _glowLayers.Clear();
            _caps.Clear();
            _labels.Clear();
            _keyGlows.Clear();
            _keyPrimaries.Clear();
            _physicalLegends.Clear();
            _selectedKey = -1;

            if (_flatKeycaps)
            {
                // Start from the flat OFF state (dark caps, white legends); the
                // live preview then tints through SetState like every other page.
                SetState(Colors.Black, 0, lit: false);
            }

            var canvas = new Canvas
            {
                Width = layout.WidthUnits * layout.Unit + layout.Gap * 2,
                Height = layout.HeightUnits * layout.Unit + layout.Gap * 2,
                Margin = new Thickness(12),
            };

            foreach (var key in layout.Keys)
            {
                // Cap rect in logical px; the glow layer bleeds 1.5px beyond it.
                var x = layout.Gap + key.X * layout.Unit;
                var y = layout.Gap + key.Y * layout.Unit;
                var w = System.Math.Max(1, key.W * layout.Unit - layout.Gap);
                var h = System.Math.Max(1, key.H * layout.Unit - layout.Gap);

                // Flat keymap look (VIA KB mockups): no glow border at all — the
                // Border stays as the click target + selection-highlight host.
                var glow = new Border
                {
                    CornerRadius = key.Shape == KeyShape.Knob
                        ? new CornerRadius(999)
                        : new CornerRadius(_flatKeycaps ? 4 : 8),
                    Margin = new Thickness(_flatKeycaps ? 0 : 1.5),
                    BorderThickness = new Thickness(1),
                    Background = _glowFillBrush,
                    BorderBrush = _glowBorderBrush,
                };

                if (key.Shape == KeyShape.Knob)
                {
                    // Rotary encoder dial: circular cap, no label.
                    var knob = new Border
                    {
                        CornerRadius = new CornerRadius(999),
                        Margin = new Thickness(_flatKeycaps ? 0 : 4),
                        Background = _capBrush,
                    };
                    glow.Child = knob;
                    _caps.Add(knob);
                }
                else
                {
                    var cap = new Border
                    {
                        CornerRadius = new CornerRadius(_flatKeycaps ? 4 : 6),
                        Margin = new Thickness(_flatKeycaps ? 1 : 3),
                        Background = _capBrush,
                    };
                    if (_flatKeycaps)
                    {
                        AttachFlatLegend(cap, key);
                    }
                    else
                    {
                        AttachLegends(cap, key, w, layout.Unit);
                    }
                    glow.Child = cap;
                    _caps.Add(cap);
                }

                var keyIndex = _keyGlows.Count;
                _keyGlows.Add(glow);
                _physicalLegends.Add(key.Shape == KeyShape.Knob ? "" : key.Label);
                _keyPrimaries.Add(LastPrimary);
                glow.Tag = keyIndex;
                glow.PointerPressed += (_, _) =>
                {
                    App.Log($"preview key clicked: index={keyIndex}");
                    KeyClicked?.Invoke(keyIndex);
                };

                Canvas.SetLeft(glow, x);
                Canvas.SetTop(glow, y);
                glow.Width = w;
                glow.Height = h;
                canvas.Children.Add(glow);
                _glowLayers.Add(glow);
            }

            return canvas;
        }

        private TextBlock? LastPrimary;

        /// <summary>
        /// Flat mode legend: ONE centered white physical label (VIA KB_Mapping.png
        /// shows "Backspace"/"Home"/"CapsLk"/digits centered on every cap), or the
        /// vector icon for the Windows/Copilot keys. Empty label (spacebar) = blank cap.
        /// </summary>
        private void AttachFlatLegend(Border cap, KeyDef key)
        {
            if (key.Icon != KeyIcon.None)
            {
                var iconHost = new Viewbox
                {
                    Width = System.Math.Min(key.W * 8.6, key.H * 8.6),
                    Height = System.Math.Min(key.W * 8.6, key.H * 8.6),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = BuildIconGeometry(key.Icon == KeyIcon.Win ? "kb-win.svg" : "kb-copilot.svg"),
                };
                cap.Child = iconHost;
                _labels.Add(new TextBlock());
                LastPrimary = null;
                return;
            }

            var text = new TextBlock
            {
                // The mockup shows the BASE legend (digits, , . / ; ') — the JSON's
                // primary carries the shifted symbol, the sub carries the base.
                Text = string.IsNullOrEmpty(key.Sub) ? key.Label : key.Sub,
                FontSize = key.W >= 2.2 ? 12.5 : (key.W >= 1.4 ? 11 : 10),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = key.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                TextAlignment = Microsoft.UI.Xaml.TextAlignment.Center,
                // Shared label brush (not the fixed _flatLabelBrush) so the live
                // effect tint reaches flat legends without a per-frame loop.
                Foreground = _labelBrush,
            };
            cap.Child = text;
            _labels.Add(text);
            LastPrimary = text;
        }

        // Flat-mode brushes: fixed dark cap on the card, white legend — the
        // mockup's keycaps stay the same regardless of lighting state.
        private readonly SolidColorBrush _flatCapBrush = new(Color.FromArgb(0xFF, 0x2B, 0x2B, 0x2B));
        private readonly SolidColorBrush _flatLabelBrush = new(Color.FromArgb(0xFF, 0xE8, 0xE8, 0xE8));

        private void AttachLegends(Border cap, KeyDef key, double width, double layoutUnit)
        {
            if (key.Icon != KeyIcon.None)
            {
                // Real vector key icon: the SVG's path data becomes XAML Geometry so
                // the Fill IS the shared label brush - the icon follows the glow
                // colour like every other legend (SvgImageSource rasterises with the
                // file's own fixed white fill and cannot tint).
                var iconHost = new Viewbox
                {
                    Width = System.Math.Min(width * 0.62, key.H * layoutUnit * 0.52),
                    Height = System.Math.Min(width * 0.62, key.H * layoutUnit * 0.52),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = BuildIconGeometry(key.Icon == KeyIcon.Win ? "kb-win.svg" : "kb-copilot.svg"),
                };
                cap.Child = iconHost;
                _labels.Add(new TextBlock()); // keeps the shared-brush colour loop symmetric
                LastPrimary = null;
                return;
            }

            if (!string.IsNullOrEmpty(key.Sub))
            {
                // Dual legend: primary top-left, secondary bottom-left (shifted pairs,
                // numpad nav legends, PrtSc/SysRq).
                var minDimD = System.Math.Min(key.W, key.H) * layoutUnit;
                var primary = new TextBlock
                {
                    Text = key.Label,
                    FontSize = minDimD >= 34 ? 10.5 : (minDimD >= 24 ? 8.5 : 7.5),
                    Margin = new Thickness(4, 2, 2, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Foreground = _labelBrush,
                };
                var secondary = new TextBlock
                {
                    Text = key.Sub,
                    FontSize = minDimD >= 34 ? 9 : (minDimD >= 24 ? 7.5 : 6.5),
                    Margin = new Thickness(4, 0, 2, 2),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Foreground = _labelBrush,
                };
                var grid = new Grid();
                grid.Children.Add(primary);
                grid.Children.Add(secondary);
                cap.Child = grid;
                _labels.Add(primary);
                _labels.Add(secondary);
                LastPrimary = primary;
                return;
            }

            // Bottom-left legend (the proven recipe: TextTrimming + Center inside
            // the scaled Viewbox rendered single legends EMPTY — duals without
            // trimming always drew, so no trimming here). "Num Lk" wraps to two
            // lines via the data's wrap flag.
            // Legend sizes are mockup-proportional: the data sits in 1u PITCH
            // units (53.5 logical px per u), so a body cap is 39x46 px - same as
            // the mockup image - and 11px legends match its text size 1:1.
            var minDim = System.Math.Min(key.W, key.H) * layoutUnit;
            var text = new TextBlock
            {
                Text = key.Label,
                FontSize = minDim >= 34 ? 11 : (minDim >= 24 ? 9.5 : 8),
                Margin = new Thickness(4, 2, 2, 3),
                TextWrapping = key.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Foreground = _labelBrush,
            };
            cap.Child = text;
            _labels.Add(text);
            LastPrimary = text;
        }

        /// <summary>
        /// Parses the SVG asset's path elements into tintable XAML geometry.
        /// Both key icons are simple monochrome-ish path sets (Windows: four
        /// rounded squares; Copilot: the four-lobe mark), so every path renders
        /// with the shared label brush and follows the glow state.
        /// </summary>
        private UIElement BuildIconGeometry(string fileName)
        {
            var grid = new Grid();
            try
            {
                var file = System.IO.Path.Combine(AssetDir, fileName);
                if (!File.Exists(file))
                {
                    return grid;
                }

                var svg = File.ReadAllText(file);
                foreach (System.Text.RegularExpressions.Match m in
                    System.Text.RegularExpressions.Regex.Matches(svg, "d=\"([^\"]+)\""))
                {
                    var p = new Microsoft.UI.Xaml.Shapes.Path
                    {
                        Data = ParseSvgPath(m.Groups[1].Value),
                        Fill = _labelBrush,
                    };
                    grid.Children.Add(p);
                }

                // Tighten to the artwork bounds so the Viewbox scales the glyph,
                // not the svg canvas margin (Windows viewBox 14x14, Copilot 15x16).
                grid.Width = fileName.Contains("copilot") ? 15 : 14;
                grid.Height = fileName.Contains("copilot") ? 16 : 14;
            }
            catch
            {
                // A missing/unparsable icon must not take the preview down.
            }
            return grid;
        }

        private static Geometry ParseSvgPath(string data)
        {
            var geometry = new PathGeometry();
            var figures = new PathFigureCollection();
            var tokens = System.Text.RegularExpressions.Regex.Matches(
                data, @"[MLHVCSQTAZmlhvcsqtaz]|-?\d*\.?\d+(?:[eE][-+]?\d+)?");
            var open = false;
            PathFigure? figure = null;
            double curX = 0, curY = 0;
            var i = 0;
            var cmd = 'C';
            var rel = false;

            void Line(double x, double y)
            {
                figure.Segments.Add(new LineSegment { Point = new Windows.Foundation.Point(x, y) });
                curX = x; curY = y;
            }

            void Curve(double x1, double y1, double x2, double y2, double x, double y)
            {
                figure.Segments.Add(new BezierSegment
                {
                    Point1 = new Windows.Foundation.Point(x1, y1),
                    Point2 = new Windows.Foundation.Point(x2, y2),
                    Point3 = new Windows.Foundation.Point(x, y),
                });
                curX = x; curY = y;
            }

            void CloseFigure()
            {
                if (open)
                {
                    figures.Add(figure);
                    open = false;
                }
            }

            void StartOrContinue(double x, double y)
            {
                if (!open)
                {
                    figure = new PathFigure { StartPoint = new Windows.Foundation.Point(x, y) };
                    open = true;
                }
            }

            while (i < tokens.Count)
            {
                var tk = tokens[i].Value;
                var c0 = tk[0];
                if (!char.IsDigit(c0) && c0 != '-' && c0 != '.' && tk.Length == 1 && char.IsLetter(c0))
                {
                    cmd = c0;
                    rel = char.IsLower(c0);
                    i++;
                    continue;
                }

                var v = double.Parse(tk, System.Globalization.CultureInfo.InvariantCulture);
                i++;

                switch (char.ToUpper(cmd))
                {
                    case 'M':
                    {
                        var x = rel ? curX + v : v;
                        var y = rel ? curY + v : Num();
                        CloseFigure();
                        figure = new PathFigure { StartPoint = new Windows.Foundation.Point(x, y) };
                        open = true;
                        curX = x; curY = y;
                        break;
                    }
                    case 'L':
                    {
                        var x = rel ? curX + v : v;
                        var y = rel ? curY + Num() : Num();
                        Line(x, y);
                        break;
                    }
                    case 'H':
                    {
                        Line(rel ? curX + v : v, curY);
                        break;
                    }
                    case 'V':
                    {
                        Line(curX, rel ? curY + v : v);
                        break;
                    }
                    case 'C':
                    {
                        var x1 = rel ? curX + v : v;
                        var y1 = rel ? curY + Num() : Num();
                        var x2 = rel ? curX + Num() : Num();
                        var y2 = rel ? curY + Num() : Num();
                        var x = rel ? curX + Num() : Num();
                        var y = rel ? curY + Num() : Num();
                        Curve(x1, y1, x2, y2, x, y);
                        break;
                    }
                    default:
                        break; // unsupported command: ignore the number(s)
                }
            }
            CloseFigure();
            geometry.Figures = figures;
            return geometry;

            double Num()
            {
                var v = double.Parse(tokens[i].Value, System.Globalization.CultureInfo.InvariantCulture);
                i++;
                return v;
            }
        }

        private static Color ScaleColor(Color color, float scale) =>
            Color.FromArgb(255, (byte)(color.R * scale), (byte)(color.G * scale), (byte)(color.B * scale));

        private static Color Blend(Color baseColor, Color overlay, float amount)
        {
            var r = baseColor.R + (overlay.R - baseColor.R) * amount;
            var g = baseColor.G + (overlay.G - baseColor.G) * amount;
            var b = baseColor.B + (overlay.B - baseColor.B) * amount;
            return Color.FromArgb(255, (byte)r, (byte)g, (byte)b);
        }
    }
}
