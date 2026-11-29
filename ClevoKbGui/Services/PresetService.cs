using System.Text.Json;
using Windows.UI;

namespace ClevoKbGui.Services;

/// <summary>
/// Presets are JSON files; every section is optional so a preset can carry, for
/// example, only the Breathe palette and leave everything else untouched.
/// </summary>
public static class PresetService
{
    public sealed class Sections
    {
        public bool Mode;
        public bool StaticColor;
        public bool Speed;
        public bool Brightness;
        public bool Audio;
        public bool Schedule;
        public bool External;
        public HashSet<string> Palettes { get; } = new();

        public bool Any => Mode || StaticColor || Speed || Brightness || Audio || Schedule || External || Palettes.Count > 0;
    }

    private sealed class PresetFile
    {
        public int Version { get; set; } = 1;
        public string? Mode { get; set; }
        public string? StaticColor { get; set; }
        public double? Speed { get; set; }
        public int? Brightness { get; set; }
        public string? AudioBand { get; set; }
        public double? AudioIntensity { get; set; }
        public double? AudioSmooth { get; set; }
        public string? Schedule { get; set; }
        public int? ExternalEffect { get; set; }
        public int? ExternalBrightness { get; set; }
        public int? ExternalSpeed { get; set; }
        public int? ExternalHue { get; set; }
        public int? ExternalSat { get; set; }
        public bool? ExternalSync { get; set; }
        public Dictionary<string, List<string>>? Palettes { get; set; }
    }

    public static string Build(KbState state, Sections selected)
    {
        var file = new PresetFile
        {
            Version = 1,
            Mode = selected.Mode ? state.Mode : null,
            StaticColor = selected.StaticColor ? StateStore.ToHex(state.Color) : null,
            Speed = selected.Speed ? state.Speed : null,
            Brightness = selected.Brightness ? state.Brightness : null,
            AudioBand = selected.Audio ? state.AudioBand : null,
            AudioIntensity = selected.Audio ? state.AudioIntensity : null,
            AudioSmooth = selected.Audio ? state.AudioSmooth : null,
            Schedule = selected.Schedule ? state.Schedule : null,
            ExternalEffect = selected.External ? state.ExternalEffect : null,
            ExternalBrightness = selected.External ? state.ExternalBrightness : null,
            ExternalSpeed = selected.External ? state.ExternalSpeed : null,
            ExternalHue = selected.External ? state.ExternalHue : null,
            ExternalSat = selected.External ? state.ExternalSat : null,
            ExternalSync = selected.External ? state.ExternalSync : null,
        };

        var palettes = new Dictionary<string, List<string>>();
        foreach (var key in selected.Palettes)
        {
            if (state.Palettes.TryGetValue(key, out var colours) && colours.Count > 0)
            {
                palettes[key] = colours.Select(StateStore.ToHex).ToList();
            }
        }

        if (palettes.Count > 0)
        {
            file.Palettes = palettes;
        }

        return JsonSerializer.Serialize(file, new JsonSerializerOptions
        {
            WriteIndented = true,
        });
    }

    /// <summary>Parses a preset file and reports which sections it actually contains.</summary>
    public static (KbState Preset, HashSet<string> Present) Parse(string json)
    {
        var preset = new KbState();
        var present = new HashSet<string>();

        var file = JsonSerializer.Deserialize<PresetFile>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
        });

        if (file is null)
        {
            return (preset, present);
        }

        if (file.Mode is not null)
        {
            preset.Mode = file.Mode.ToLowerInvariant();
            present.Add("mode");
        }

        if (file.StaticColor is not null && StateStore.ParseColorSafe(file.StaticColor) is { } colour)
        {
            preset.Color = colour;
            present.Add("staticColor");
        }

        if (file.Speed is { } speed && speed is >= 0.25 and <= 4.0)
        {
            preset.Speed = speed;
            present.Add("speed");
        }

        if (file.Brightness is { } brightness && brightness is >= 0 and <= 255)
        {
            preset.Brightness = brightness;
            present.Add("brightness");
        }

        if (file.AudioBand is { } band && StateStore.AudioBands.Contains(band.ToLowerInvariant()))
        {
            preset.AudioBand = band.ToLowerInvariant();
            present.Add("audio");
        }

        if (file.AudioIntensity is { } intensity && intensity is >= 0.25 and <= 2.0)
        {
            preset.AudioIntensity = intensity;
            present.Add("audio");
        }

        if (file.AudioSmooth is { } smooth && smooth is >= 0.0 and <= 1.0)
        {
            preset.AudioSmooth = smooth;
            present.Add("audio");
        }

        if (file.Schedule is { } schedule && schedule.Contains('='))
        {
            preset.Schedule = schedule;
            present.Add("schedule");
        }

        if (file.ExternalEffect is { } extEffect || file.ExternalBrightness is { } extBrightness ||
            file.ExternalSpeed is { } extSpeed || file.ExternalHue is { } extHue ||
            file.ExternalSat is { } extSat || file.ExternalSync is { } extSync)
        {
            if (file.ExternalEffect is { } e && e is >= 0 and <= 255)
            {
                preset.ExternalEffect = e;
            }

            if (file.ExternalBrightness is { } b && b is >= 0 and <= 255)
            {
                preset.ExternalBrightness = b;
            }

            if (file.ExternalSpeed is { } s && s is >= 0 and <= 255)
            {
                preset.ExternalSpeed = s;
            }

            if (file.ExternalHue is { } h && h is >= 0 and <= 255)
            {
                preset.ExternalHue = h;
            }

            if (file.ExternalSat is { } sa && sa is >= 0 and <= 255)
            {
                preset.ExternalSat = sa;
            }

            if (file.ExternalSync is { } sy)
            {
                preset.ExternalSync = sy;
            }

            present.Add("external");
        }

        if (file.Palettes is { } palettes)
        {
            foreach (var (key, list) in palettes)
            {
                var colours = list
                    .Select(StateStore.ParseColorSafe)
                    .Where(c => c is not null)
                    .Select(c => c!.Value)
                    .ToList();

                if (colours.Count > 0 && StateStore.PaletteKeys.Contains(key))
                {
                    preset.Palettes[key] = colours;
                    present.Add("palette:" + key);
                }
            }
        }

        return (preset, present);
    }

    /// <summary>Applies only the checked sections of a parsed preset onto the live state.</summary>
    public static void Apply(KbState target, KbState preset, Sections selected)
    {
        if (selected.Mode)
        {
            target.Mode = preset.Mode;
        }

        if (selected.StaticColor)
        {
            target.Color = preset.Color;
        }

        if (selected.Speed)
        {
            target.Speed = preset.Speed;
        }

        if (selected.Brightness)
        {
            target.Brightness = preset.Brightness;
        }

        if (selected.Audio)
        {
            target.AudioBand = preset.AudioBand;
            target.AudioIntensity = preset.AudioIntensity;
            target.AudioSmooth = preset.AudioSmooth;
        }

        if (selected.Schedule)
        {
            target.Schedule = preset.Schedule;
        }

        if (selected.External)
        {
            target.ExternalEffect = preset.ExternalEffect;
            target.ExternalBrightness = preset.ExternalBrightness;
            target.ExternalSpeed = preset.ExternalSpeed;
            target.ExternalHue = preset.ExternalHue;
            target.ExternalSat = preset.ExternalSat;
            target.ExternalSync = preset.ExternalSync;
        }

        foreach (var key in selected.Palettes)
        {
            if (preset.Palettes.TryGetValue(key, out var colours) && colours.Count > 0)
            {
                target.Palettes[key] = colours;
            }
        }
    }
}
