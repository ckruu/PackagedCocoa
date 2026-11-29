using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ClevoKbGui.Controls;

public enum KeyIcon
{
    None,
    Win,
    Copilot,
}

public enum KeyShape
{
    Rect,
    Knob,
}

/// <summary>
/// One keycap of a data-driven keyboard layout, in key-unit terms
/// (x/y/w/h are in 1u keycap widths relative to the layout's origin).
/// </summary>
/// <param name="Label">Primary legend (drawn top-left when a sub legend exists, else centered-left).</param>
/// <param name="Sub">Secondary legend (drawn bottom-left; shifted pairs and numpad nav legends).</param>
/// <param name="Icon">Vector icon rendered instead of text (win / copilot SVG assets).</param>
/// <param name="Shape">Rect = keycap, Knob = rotary encoder dial.</param>
/// <param name="Wrap">Wrap the primary legend onto two lines ("Num Lk").</param>
public sealed record KeyDef(
    double X, double Y, double W, double H,
    string Label = "", string? Sub = null,
    KeyIcon Icon = KeyIcon.None, KeyShape Shape = KeyShape.Rect,
    bool Wrap = false, string? Kc = null);

/// <summary>One full keyboard layout loaded from Assets\keyboard-*.json.</summary>
public sealed class KeyboardLayoutData
{
    public string Name { get; init; } = "";
    public double Unit { get; init; } = 40;
    public double Gap { get; init; } = 5;
    public IReadOnlyList<KeyDef> Keys { get; init; } = Array.Empty<KeyDef>();

    public double WidthUnits { get; private set; }
    public double HeightUnits { get; private set; }

    private static readonly string AssetDir =
        Path.Combine(AppContext.BaseDirectory, "Assets");

    public static KeyboardLayoutData Load(string fileName)
    {
        var path = Path.Combine(AssetDir, fileName);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"keyboard layout data missing: {path}");
        }

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var keys = new List<KeyDef>();
        foreach (var k in root.GetProperty("keys").EnumerateArray())
        {
            double Get(string n) => k.TryGetProperty(n, out var v) ? v.GetDouble() : 0;
            var icon = k.TryGetProperty("icon", out var ic) && ic.GetString() is { } i
                ? Enum.TryParse<KeyIcon>(i, true, out var parsed) ? parsed : KeyIcon.None
                : KeyIcon.None;
            var shape = k.TryGetProperty("shape", out var sh) && sh.GetString() is { } s
                ? Enum.TryParse<KeyShape>(s, true, out var parsedS) ? parsedS : KeyShape.Rect
                : KeyShape.Rect;
            keys.Add(new KeyDef(
                Get("x"), Get("y"), Get("w"), Get("h"),
                k.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "",
                k.TryGetProperty("sub", out var sb) ? sb.GetString() : null,
                icon, shape,
                k.TryGetProperty("wrap", out var wr) && wr.ValueKind == JsonValueKind.True,
                k.TryGetProperty("kc", out var kc) ? kc.GetString() : null));
        }

        var data = new KeyboardLayoutData
        {
            Name = root.GetProperty("name").GetString() ?? "",
            Unit = root.TryGetProperty("unit", out var u) ? u.GetDouble() : 40,
            Gap = root.TryGetProperty("gap", out var g) ? g.GetDouble() : 5,
            Keys = keys,
        };
        foreach (var k in keys)
        {
            data.WidthUnits = Math.Max(data.WidthUnits, k.X + k.W);
            data.HeightUnits = Math.Max(data.HeightUnits, k.Y + k.H);
        }
        return data;
    }

    /// <summary>Built-in laptop keyboard (Assets\keyboard-builtin.json).</summary>
    public static KeyboardLayoutData BuiltIn => _builtin ??= Load("keyboard-builtin.json");
    private static KeyboardLayoutData? _builtin;

    /// <summary>Essential75 75% board (Assets\keyboard-esse75.json).</summary>
    public static KeyboardLayoutData Essential75 => _esse75 ??= Load("keyboard-esse75.json");
    private static KeyboardLayoutData? _esse75;
}
