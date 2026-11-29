using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClevoKbGui.Controls;

/// <summary>
/// Windows 11 battery indicator rendering the literal Segoe Fluent Icons battery
/// families, mapped against the official Segoe Fluent Icons glyph list
/// (learn.microsoft.com/windows/apps/design/style/segoe-fluent-icons-font) and
/// pixel-verified by rendering each codepoint (b3-glyph-sheet2.png, Nov 19):
/// <list type="bullet">
/// <item>Battery0..10 = E850..E859 + E83F — outline with fill growing in 11 steps</item>
/// <item>BatteryCharging0..10 = E85A..E862 + EA93 — bolt + the same fill steps</item>
/// <item>BatterySaver0..10 = E863..E86B + EA95 — saver badge + the same fill steps</item>
/// </list>
/// The earlier mapping (E85A "bolt", E85B "plug") was WRONG: E85A is
/// BatteryCharging0 (bolt + EMPTY battery) which is exactly why the charging
/// hero rendered empty; there is no separate "plug" battery glyph family.
/// The fill level now tracks Percent in 10% steps for every state.
/// See DESIGN_SYSTEM.md §7.
/// </summary>
public sealed partial class BatteryIndicator : UserControl
{
    public enum BatteryStates { OnBattery, PluggedIn, Charging, Low, BatterySaver, FlexiCharge }

    public static readonly DependencyProperty BatteryStateProperty =
        DependencyProperty.Register(nameof(BatteryState), typeof(BatteryStates), typeof(BatteryIndicator),
            new PropertyMetadata(BatteryStates.OnBattery, (d, _) => ((BatteryIndicator)d).Apply()));

    public static readonly DependencyProperty PercentProperty =
        DependencyProperty.Register(nameof(Percent), typeof(int), typeof(BatteryIndicator),
            new PropertyMetadata(0, (d, _) => ((BatteryIndicator)d).Apply()));

    public BatteryStates BatteryState
    {
        get => (BatteryStates)GetValue(BatteryStateProperty);
        set => SetValue(BatteryStateProperty, value);
    }

    public int Percent
    {
        get => (int)GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public BatteryIndicator()
    {
        InitializeComponent();
        Apply();
    }

    // Fill families: base codepoint for steps 0..9, step 10 lives at its own
    // codepoint (the families are not contiguous through 100%).
    private const int BatteryBase = 0xE850;          // Battery0..Battery9
    private const int Battery10 = 0xE83F;            // Battery10
    private const int BatteryChargingBase = 0xE85A;  // BatteryCharging0..9
    private const int BatteryCharging10 = 0xEA93;    // BatteryCharging10
    private const int BatterySaverBase = 0xE863;     // BatterySaver0..9
    private const int BatterySaver10 = 0xEA95;       // BatterySaver10

    private static string FillGlyph(int baseCp, int step10Cp, int pct)
    {
        var step = Math.Clamp(pct, 0, 100) / 10; // 0..10 decile
        return step >= 10
            ? char.ConvertFromUtf32(step10Cp)
            : char.ConvertFromUtf32(baseCp + step);
    }

    private void Apply()
    {
        var pct = Math.Clamp(Percent, 0, 100);
        var low = BatteryState == BatteryStates.Low && pct <= 20;

        // Plugged-in (AC connected, not charging) has no dedicated glyph family;
        // it uses the same fill steps as on-battery so the icon still reflects
        // the real charge level.
        Root.Glyph = BatteryState switch
        {
            BatteryStates.Charging => FillGlyph(BatteryChargingBase, BatteryCharging10, pct),
            BatteryStates.FlexiCharge => FillGlyph(BatteryChargingBase, BatteryCharging10, pct),
            BatteryStates.BatterySaver => FillGlyph(BatterySaverBase, BatterySaver10, pct),
            _ => FillGlyph(BatteryBase, Battery10, pct),   // OnBattery / PluggedIn / Low
        };

        Root.Foreground = low
            ? ThemeResources.SystemFillColorCriticalBrush
            : ThemeResources.TextFillColorPrimaryBrush;
    }

    private static class ThemeResources
    {
        public static Brush TextFillColorPrimaryBrush =>
            (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"];

        public static Brush SystemFillColorCriticalBrush =>
            (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
    }
}
