using System.Text.Json;

namespace ClevoKbGui.Services;

/// <summary>One lighting effect as reported by a device definition.</summary>
public sealed record ViaEffect(byte Id, string Key, string Label);

/// <summary>
/// Lighting capabilities of one VIA keyboard. Effect ids come from the device's
/// own VIA definition JSON when one exists (firmware builds differ, ids are not
/// standardized across keyboards) and fall back to the QMK standard registry.
/// </summary>
public sealed class ViaDefinition
{
    public string Name { get; init; } = "VIA keyboard";
    public int VendorId { get; init; }
    public int ProductId { get; init; }
    public List<ViaEffect> Effects { get; init; } = new();
    public byte[] ColourIgnoringEffects { get; init; } = Array.Empty<byte>();

    /// <summary>Raw brightness ceiling from the definition ("options": [0, 160] → 160).
    /// This firmware family stores the SET value raw while GET returns a normalized
    /// value, so outgoing writes must be scaled to this ceiling.</summary>
    public int BrightnessMax { get; init; } = 255;
    public bool IsBuiltin { get; init; }
}

/// <summary>
/// Loads VIA definition JSONs from %LocalAppData%\ClevoKb\via\*.json and provides
/// the QMK standard RGB-matrix registry as fallback for boards without a definition.
/// </summary>
public static class ViaDefinitionStore
{
    private static List<ViaDefinition>? _definitions;

    public static string DefinitionsDirectory => Path.Combine(StateStore.Directory, "via");

    /// <summary>The QMK RGB-matrix effect registry in enum order (ids 0..45); this is the
    /// de-facto VIA contract for boards compiled with the full effect set.</summary>
    private static readonly string[] QmkRgbMatrixKeys =
    {
        "none", "solid_color", "alphas_mods", "gradient_up_down", "gradient_left_right",
        "breathing", "band_sat", "band_val", "band_pinwheel_sat", "band_pinwheel_val",
        "band_spiral_sat", "band_spiral_val", "cycle_all", "cycle_left_right", "cycle_up_down",
        "cycle_out_in", "cycle_out_in_dual", "rainbow_moving_chevron", "cycle_pinwheel",
        "cycle_spiral", "dual_beacon", "rainbow_beacon", "rainbow_pinwheels", "flower_blooming",
        "raindrops", "jellybean_raindrops", "hue_breathing", "hue_pendulum", "hue_wave",
        "pixel_rain", "pixel_flow", "pixel_fractal", "typing_heatmap", "digital_rain",
        "solid_reactive_simple", "solid_reactive", "solid_reactive_wide", "solid_reactive_cross",
        "solid_reactive_nexus", "splash", "solid_splash", "starlight_smooth", "starlight",
        "starlight_dual_sat", "starlight_dual_hue", "riverflow",
    };

    public static IReadOnlyList<ViaDefinition> Definitions
    {
        get
        {
            if (_definitions is null)
            {
                _definitions = LoadFromDisk();
            }

            return _definitions;
        }
    }

    public static void Reload() => _definitions = LoadFromDisk();

    /// <summary>Looks up a definition for a connected device; falls back to the QMK registry.</summary>
    public static ViaDefinition GetForDevice(int vendorId, int productId)
    {
        foreach (var definition in Definitions)
        {
            if (definition.VendorId == vendorId && definition.ProductId == productId)
            {
                return definition;
            }
        }

        return BuiltinRgbMatrix();
    }

    public static ViaDefinition BuiltinRgbMatrix() => new()
    {
        Name = "QMK RGB Matrix (generic)",
        Effects = QmkRgbMatrixKeys
            .Select((key, index) => new ViaEffect((byte)index, key, LabelFromKey(key)))
            .ToList(),
        IsBuiltin = true,
    };

    private static List<ViaDefinition> LoadFromDisk()
    {
        var list = new List<ViaDefinition>();
        try
        {
            Directory.CreateDirectory(DefinitionsDirectory);
            foreach (var file in Directory.GetFiles(DefinitionsDirectory, "*.json"))
            {
                try
                {
                    var definition = Parse(File.ReadAllText(file));
                    if (definition is not null)
                    {
                        list.Add(definition);
                    }
                }
                catch (Exception ex)
                {
                    ViaHidServiceLog($"definition {Path.GetFileName(file)} failed to parse: {ex.Message}");
                }
            }
        }
        catch
        {
            // No definitions folder yet - the builtin registry still works.
        }

        return list;
    }

    /// <summary>
    /// Parses the lighting capabilities out of a VIA definition JSON: the effect
    /// dropdown bound to id_qmk_rgb_matrix_effect (fallback: rgblight), its ordered
    /// options, and the "showIf" conditions that mark effects ignoring colour.
    /// </summary>
    public static ViaDefinition? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        int vendorId = ParseHexOrInt(root, "vendorId");
        int productId = ParseHexOrInt(root, "productId");
        var name = root.TryGetProperty("name", out var nameElement) ? nameElement.GetString() ?? "VIA keyboard" : "VIA keyboard";

        // Walk the menu tree for the effect dropdown.
        List<ViaEffect>? effects = null;
        var colourIgnored = new List<byte>();
        int brightnessMax = 255;
        byte? brightnessId = null, effectId = null, speedId = null, colourId = null;
        WalkMenus(root, node =>
        {
            var content = node.TryGetProperty("content", out var c) ? c : default;
            if (content.ValueKind != JsonValueKind.Array || content.GetArrayLength() == 0)
            {
                return;
            }

            var first = content[0];
            if (first.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (first.GetString())
            {
                case "id_qmk_rgb_matrix_effect":
                case "id_qmk_rgblight_effect":
                    effectId = 2;
                    if (node.TryGetProperty("options", out var options))
                    {
                        effects = ParseEffectOptions(options);
                    }

                    break;
                case "id_qmk_rgb_matrix_brightness":
                case "id_qmk_rgblight_brightness":
                    brightnessId = 1;
                    if (node.TryGetProperty("options", out var brightnessOptions) &&
                        brightnessOptions.ValueKind == JsonValueKind.Array &&
                        brightnessOptions.GetArrayLength() == 2)
                    {
                        var max = brightnessOptions[1].GetInt32();
                        if (max is > 0 and <= 255)
                        {
                            brightnessMax = max;
                        }
                    }

                    break;
                case "id_qmk_rgb_matrix_effect_speed":
                case "id_qmk_rgblight_effect_speed":
                    speedId = 3;
                    break;
                case "id_qmk_rgb_matrix_color":
                case "id_qmk_rgblight_color":
                    colourId = 4;
                    if (node.TryGetProperty("showIf", out var showIf))
                    {
                        CollectColourIgnoringEffects(showIf.GetString() ?? "", colourIgnored);
                    }

                    break;
            }
        });

        if (effects is null || effects.Count == 0)
        {
            return null; // Definition without a lighting effect menu is not useful to us.
        }

        _ = brightnessId; _ = effectId; _ = speedId; _ = colourId;
        return new ViaDefinition
        {
            Name = name,
            VendorId = vendorId,
            ProductId = productId,
            Effects = effects,
            ColourIgnoringEffects = colourIgnored.ToArray(),
            BrightnessMax = brightnessMax,
        };
    }

    private static void WalkMenus(JsonElement node, Action<JsonElement> visit)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            visit(node);
            foreach (var property in node.EnumerateObject())
            {
                if (property.Name is "menus" or "content" or "options")
                {
                    WalkMenus(property.Value, visit);
                }
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                WalkMenus(item, visit);
            }
        }
    }

    /// <summary>Effect dropdown options are [["key", id], ...] rows.</summary>
    private static List<ViaEffect> ParseEffectOptions(JsonElement options)
    {
        var effects = new List<ViaEffect>();
        foreach (var option in options.EnumerateArray())
        {
            try
            {
                if (option.ValueKind == JsonValueKind.Array && option.GetArrayLength() >= 2)
                {
                    var key = option[0].GetString() ?? $"effect_{effects.Count}";
                    var id = option[1].GetInt32();
                    effects.Add(new ViaEffect((byte)id, key, LabelFromKey(key)));
                }
            }
            catch
            {
                // Skip malformed option rows.
            }
        }

        return effects;
    }

    /// <summary>showIf looks like "{id_qmk_rgb_matrix_effect} != 0 && {id_qmk_rgb_matrix_effect} != 24 && ..."
    /// - every "!= N" on the effect id marks an effect that ignores the colour control.</summary>
    private static void CollectColourIgnoringEffects(string showIf, List<byte> into)
    {
        foreach (var part in showIf.Split("&&"))
        {
            var trimmed = part.Trim();
            if (trimmed.StartsWith("{id_qmk_rgb_matrix_effect}") ||
                trimmed.StartsWith("{id_qmk_rgblight_effect}"))
            {
                var value = trimmed["{id_qmk_rgb_matrix_effect}".Length..].Trim();
                if (value.StartsWith("!=") && int.TryParse(value[2..].Trim(), out var n) && n != 0)
                {
                    into.Add((byte)n);
                }
            }
        }
    }

    private static int ParseHexOrInt(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var element))
        {
            return 0;
        }

        var text = element.GetString() ?? "0";
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt32(text[2..], 16)
            : int.TryParse(text, out var n) ? n : 0;
    }

    public static string LabelFromKey(string key) => string.Create(key.Length, key, (span, source) =>
    {
        var upperNext = true;
        for (var i = 0; i < source.Length; i++)
        {
            var ch = source[i];
            if (ch == '_')
            {
                span[i] = ' ';
                upperNext = true;
            }
            else
            {
                span[i] = upperNext ? char.ToUpperInvariant(ch) : ch;
                upperNext = false;
            }
        }
    });

    private static void ViaHidServiceLog(string line)
    {
        try
        {
            File.AppendAllText(Path.Combine(StateStore.Directory, "via.log"),
                $"{DateTime.Now:HH:mm:ss.fff} definitions: {line}\r\n");
        }
        catch
        {
            // Logging must never break loading.
        }
    }
}
