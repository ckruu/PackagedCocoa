using Microsoft.UI.Dispatching;
using Windows.UI;

namespace ClevoKbGui.Services;

/// <summary>
/// Bidirectional lighting sync between the internal Clevo backlight (driven by
/// the helper through state.ini / the runtime.ini feed) and an external VIA
/// keyboard. Effects map through the device's own definition keys — internal
/// effects without a reasonable external match fall back to colour+brightness
/// only. Music Pulse streams the helper's live pulse (colour + audio level) at
/// ~30 Hz — QMK keyboards have no on-device audio reactivity.
///
/// Pushes are diff-based per property: only what actually changed since the
/// last push is written, so switching effects never stomps the device
/// brightness and there is no echo loop with the 1 Hz device poll. Brightness
/// is handled entirely in normalized 0-255 space (ViaHidService scales the wire
/// write to the firmware's raw ceiling), which is what killed the old
/// "brightness slowly decays" ratchet: push/mirror used different scales and
/// each round trip shrank the value.
/// </summary>
public sealed class ViaSyncService : IDisposable
{
    // Internal effect → external effect key (must exist in the device definition;
    // otherwise colour+brightness-only sync applies).
    private static readonly Dictionary<string, string> InternalToExternal = new()
    {
        ["static"] = "solid_color",
        ["dynamic"] = "solid_color",
        ["breathe"] = "breathing",
        ["colorbreathe"] = "hue_breathing",
        ["transform"] = "cycle_all",
        ["blink"] = "jellybean_raindrops",
        // "music" streams raw colour/brightness frames - no native match exists.
    };

    private readonly ViaHidService _hid;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly Func<KbState> _stateGetter;
    private readonly Action _saveState;

    // Everything we last pushed, in device spaces: effect id, QMK hue/sat,
    // normalized brightness (what GET should report), speed byte. -1 = unknown.
    private (int Effect, int Hue, int Sat, int Brightness, int Speed) _pushed = (-1, -1, -1, -1, -1);
    private DateTime _lastConnectAttempt = DateTime.MinValue;
    private DateTime _lastMirror = DateTime.MinValue;
    private DateTime _lastWrite = DateTime.MinValue;
    private int _zeroBrightnessVotes;

    // Music streaming bookkeeping (last frame pushed).
    private int _lastMusicHue = -1;
    private int _lastMusicSat = -1;
    private int _lastMusicBrightness = -1;
    private DateTime _lastMusicPush = DateTime.MinValue;
    private int _musicFrameCount;
    private DateTime _musicRateWindow = DateTime.MinValue;

    public bool IsActive => _hid.IsConnected && _stateGetter().ExternalSync;
    public double? MusicPushRate { get; private set; }

    /// <summary>What the sync last pushed / last knows the device shows, in device
    /// spaces (effect, QMK hue/sat, normalized brightness, speed byte). The
    /// External page diffs its own writes against this so one control change
    /// never re-sends (and clobbers) the others.</summary>
    public (int Effect, int Hue, int Sat, int Brightness, int Speed) LastPushed => _pushed;

    /// <summary>Raised on the UI thread after a device-side change was mirrored into
    /// the app state (lets the shell/pages refresh without polling).</summary>
    public event Action? DeviceStateMirrored;

    public ViaSyncService(ViaHidService hid, DispatcherQueue dispatcher, Func<KbState> stateGetter, Action saveState)
    {
        _hid = hid;
        _dispatcher = dispatcher;
        _stateGetter = stateGetter;
        _saveState = saveState;

        _timer = _dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(20);
        _timer.Tick += (_, _) => _ = TickAsync();
        _timer.Start();

        // A replugged board boots from its own EEPROM, not from what we last
        // pushed: forget the fingerprint on disconnect so the first tick after
        // the fresh reconnect pushes the whole state again like a first connect.
        _hid.Disconnected += OnHidDisconnected;
    }

    private void OnHidDisconnected()
    {
        _pushed = (-1, -1, -1, -1, -1);
        _zeroBrightnessVotes = 0;
        _lastMirror = DateTime.MinValue;
        _lastMusicHue = -1;
        _lastMusicSat = -1;
        _lastMusicBrightness = -1;
    }

    /// <summary>
    /// Kept for API compatibility: the tick diffs the internal state against the
    /// pushed fingerprint every 33 ms, so explicit notifications are redundant.
    /// </summary>
    public void NotifyInternalStateChanged()
    {
    }

    /// <summary>
    /// The External page just wrote values to the device directly - record them so
    /// the 1 Hz device poll recognises them as ours instead of mirroring them back.
    /// All values in device spaces (brightness normalized).
    /// </summary>
    public void MarkExternalApplied(int effect, int hue, int sat, int brightness, int speed)
    {
        _pushed = (effect, hue, sat, brightness, speed);
        _lastMusicHue = hue;
        _lastMusicSat = sat;
        _lastMusicBrightness = brightness;
        _lastWrite = DateTime.UtcNow;
    }

    private async Task TickAsync()
    {
        try
        {
            var state = _stateGetter();
            var now = DateTime.UtcNow;

            // Own the connection while sync is enabled: sync runs at app level, not
            // only while the External page is open. Retry every ~3 s so hotplugging
            // works.
            if (!_hid.IsConnected)
            {
                if (state.ExternalSync && (now - _lastConnectAttempt).TotalMilliseconds >= 3000)
                {
                    _lastConnectAttempt = now;
                    await _hid.ConnectAsync();
                }

                return;
            }

            if (!state.ExternalSync)
            {
                _pushed = (-1, -1, -1, -1, -1);
                MusicPushRate = null;
                return;
            }

            // One runtime-feed sample per tick drives everything below.
            var snapshot = MainWindow.ReadRuntimeSnapshot();

            // Built-in Fn brightness detection: the helper publishes EC brightness
            // values it did not write itself (runtime feed EcBrightness field).
            if (MirrorHelperEcBrightness(state, snapshot))
            {
                return; // state updated + saved; next tick pushes it onward
            }

            // Music Pulse streams the helper's live pulse; everything else mirrors
            // the base state diff-style.
            if (state.Mode == "music")
            {
                await StreamMusicFrameAsync(state, snapshot, now);
                return;
            }

            await PushBaseStateAsync(state, snapshot);

            // Device-side changes (Fn shortcuts / VIA app): poll ~1 Hz. Never while
            // streaming music - the stream itself churns the device state and the
            // poll would mistake our own frames for user input.
            if ((now - _lastMirror).TotalMilliseconds >= 950)
            {
                _lastMirror = now;
                await MirrorDeviceChangesAsync(state);
            }
        }
        catch
        {
            // Sync is best-effort; HID hiccups must not destabilise the app.
        }
    }

    /// <summary>Adopts helper-published device-side EC brightness (built-in Fn keys).</summary>
    private bool MirrorHelperEcBrightness(KbState state, MainWindow.RuntimeSnapshot snapshot)
    {
        if (!snapshot.Fresh || snapshot.EcBrightness < 0 || snapshot.EcBrightness > 255 ||
            snapshot.EcBrightness == state.Brightness)
        {
            return false;
        }

        state.Brightness = snapshot.EcBrightness;
        _saveState();
        return true;
    }

    // ------------------------------------------------------- internal → external

    private async Task PushBaseStateAsync(KbState state, MainWindow.RuntimeSnapshot runtime)
    {
        var definition = ViaDefinitionStore.GetForDevice(_hid.VendorId, _hid.ProductId);
        var off = state.Mode == "off";

        var effect = off
            ? _pushed.Effect
            : ResolveEffectId(definition,
                InternalToExternal.TryGetValue(state.Mode, out var mapped) ? mapped : null,
                state.ExternalEffect);

        var (hue, sat) = RgbToHsv(TargetColour(state, runtime));
        var brightness = off ? 0 : Math.Clamp(state.Brightness, 0, 255);
        var speed = ToViaSpeed(state.Speed);

        if (!off && effect >= 0 && effect != _pushed.Effect)
        {
            await _hid.SetEffectAsync((byte)effect);
            _pushed.Effect = effect;
            state.ExternalEffect = effect;
            _lastWrite = DateTime.UtcNow;
        }

        // Colour-ignoring effects (per the device definition's showIf) make colour
        // writes pointless - skip them instead of churning the HID pipe.
        var colourApplies = effect >= 0 && !definition.ColourIgnoringEffects.Contains((byte)effect);
        if (colourApplies && (hue != _pushed.Hue || sat != _pushed.Sat))
        {
            await _hid.SetColorAsync((byte)hue, (byte)sat);
            _pushed.Hue = hue;
            _pushed.Sat = sat;
            state.ExternalHue = hue;
            state.ExternalSat = sat;
            _lastWrite = DateTime.UtcNow;
        }

        if (brightness != _pushed.Brightness && Math.Abs(brightness - _pushed.Brightness) > 2)
        {
            await _hid.SetBrightnessAsync((byte)brightness);
            _pushed.Brightness = brightness; // GET-space ≈ normalized (±1 rounding)
            state.ExternalBrightness = brightness;
            _lastWrite = DateTime.UtcNow;
        }

        if (speed != _pushed.Speed)
        {
            await _hid.SetSpeedAsync((byte)speed);
            _pushed.Speed = speed;
            state.ExternalSpeed = speed;
            _lastWrite = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// The colour the internal keyboard is actually showing right now. Static
    /// sync sources (accent / wallpaper) and the dynamic schedule live only in
    /// the helper's runtime feed, palette effects use their palette head - both
    /// were invisible to the old state.Color-only fingerprint.
    /// </summary>
    private static Color TargetColour(KbState state, MainWindow.RuntimeSnapshot runtime)
    {
        switch (state.Mode)
        {
            case "static":
                return state.SyncSource != "none" && runtime.Fresh ? runtime.Color : state.Color;
            case "dynamic":
                return runtime.Fresh ? runtime.Color : state.Color;
            case "music":
                return state.Palettes.TryGetValue("music", out var music) && music.Count > 0
                    ? music[0]
                    : state.Color;
            default:
                return state.Palettes.TryGetValue(state.Mode, out var palette) && palette.Count > 0
                    ? palette[0]
                    : state.Color;
        }
    }

    private async Task StreamMusicFrameAsync(KbState state, MainWindow.RuntimeSnapshot snapshot, DateTime now)
    {
        if (!snapshot.Fresh)
        {
            // Helper not feeding (stopped): fall back to the base push so the VIA
            // keyboard shows the configured look instead of going stale.
            await PushBaseStateAsync(state, snapshot);
            return;
        }

        var solid = ResolveSolidEffect();
        var definition = ViaDefinitionStore.GetForDevice(_hid.VendorId, _hid.ProductId);
        var (hue, sat) = RgbToHsv(snapshot.Color);

        // Black pulse frame (a palette that starts at black, silence) means dark:
        // drive the VIA to brightness 0 instead of rendering a sat-0 grey.
        var black = snapshot.Color.R == 0 && snapshot.Color.G == 0 && snapshot.Color.B == 0;

        // Smooth silence fade, mirroring the helper: palettes that start (near)
        // black ramp brightness out with the envelope (smoothstep over the last
        // 15% of level) so the VIA fades off instead of stepping.
        var musicHead = state.Palettes.TryGetValue("music", out var mp) && mp.Count > 0 ? mp[0] : default;
        var blackStart = musicHead != default &&
            Math.Max(musicHead.R, Math.Max(musicHead.G, musicHead.B)) <= 12;
        var fade = 1.0;
        if (blackStart)
        {
            var t = Math.Min(1.0, Math.Clamp(snapshot.Level / 255.0, 0, 1) / 0.15);
            fade = t * t * (3 - 2 * t);
        }

        var brightness = black
            ? 0
            : (int)Math.Clamp(Math.Round(
                state.Brightness * (0.25 + 0.75 * Math.Clamp(snapshot.Level / 255.0, 0, 1)) * fade), 0, 255);

        // ~30 Hz ceiling with skip-unchanged so HID is never hammered.
        if ((now - _lastMusicPush).TotalMilliseconds < 25)
        {
            return;
        }

        var effectChanged = _pushed.Effect != solid;
        var colourChanged = !black && (hue != _lastMusicHue || sat != _lastMusicSat);
        var brightnessChanged = Math.Abs(brightness - _lastMusicBrightness) > 2;
        if (!effectChanged && !colourChanged && !brightnessChanged)
        {
            return;
        }

        _lastMusicPush = now;
        if (!black)
        {
            _lastMusicHue = hue;
            _lastMusicSat = sat;
        }

        _lastMusicBrightness = brightness;

        if (effectChanged)
        {
            await _hid.SetEffectAsync((byte)solid);
            _pushed.Effect = solid;
            state.ExternalEffect = solid;
            _lastWrite = DateTime.UtcNow;
        }

        if (colourChanged && !definition.ColourIgnoringEffects.Contains((byte)solid))
        {
            await _hid.SetColorAsync((byte)hue, (byte)sat);
            _pushed.Hue = hue;
            _pushed.Sat = sat;
            state.ExternalHue = hue;
            state.ExternalSat = sat;
            _lastWrite = DateTime.UtcNow;
        }

        if (brightnessChanged)
        {
            await _hid.SetBrightnessAsync((byte)brightness);
            _pushed.Brightness = brightness;
            state.ExternalBrightness = brightness;
            _lastWrite = DateTime.UtcNow;
        }

        // Rate telemetry for the page (one sample per second).
        _musicFrameCount++;
        if ((now - _musicRateWindow).TotalMilliseconds >= 1000)
        {
            MusicPushRate = _musicFrameCount * 1000.0 / Math.Max(1, (now - _musicRateWindow).TotalMilliseconds);
            _musicRateWindow = now;
            _musicFrameCount = 0;
        }
    }

    private int ResolveSolidEffect()
    {
        var definition = ViaDefinitionStore.GetForDevice(_hid.VendorId, _hid.ProductId);
        return ResolveEffectId(definition, "solid_color", 1);
    }

    // ------------------------------------------------------- external → internal

    private async Task MirrorDeviceChangesAsync(KbState state)
    {
        // Never poll on the heels of our own writes: the device may still be
        // answering them and a misread here once mapped the whole app to
        // lights-off. The next round (≈950 ms later) reads a settled device.
        if ((DateTime.UtcNow - _lastWrite).TotalMilliseconds < 700)
        {
            return;
        }

        // Swallow any stale reply left over from a timed-out transaction before
        // reading state (responses were observed lagging one command behind).
        await _hid.DrainAsync();

        var effect = await _hid.TryGetEffectAsync();
        var colour = await _hid.GetColorAsync();
        var brightness = await _hid.TryGetBrightnessAsync();
        var speed = await _hid.TryGetSpeedAsync();

        // A failed read voids the whole round: a timed-out brightness must never
        // be mistaken for "device says zero".
        if (effect is null || brightness is null || speed is null)
        {
            return;
        }

        var seen = ((int)effect, colour?.Hue ?? _pushed.Hue, colour?.Sat ?? _pushed.Sat,
            (int)brightness, (int)speed);

        // Recognise our own writes (brightness GET rounds ±1 against the
        // normalized value we pushed); anything else is device-side.
        var ours = seen.Item1 == _pushed.Effect
            && Math.Abs(seen.Item2 - _pushed.Hue) <= 1
            && Math.Abs(seen.Item3 - _pushed.Sat) <= 1
            && Math.Abs(seen.Item4 - _pushed.Brightness) <= 2
            && seen.Item5 == _pushed.Speed;
        if (ours)
        {
            _zeroBrightnessVotes = seen.Item4 == 0 ? _zeroBrightnessVotes : 0;
            return;
        }

        // Brightness 0 == lights off (Fn+Backspace or the VIA app slider at zero)
        // - but only on two consecutive valid polls; a single glitch must not
        // kill the lights.
        if (seen.Item4 == 0)
        {
            _zeroBrightnessVotes++;
            if (_zeroBrightnessVotes < 2)
            {
                return;
            }
        }
        else
        {
            _zeroBrightnessVotes = 0;
        }

        // The device changed under us (Fn shortcuts / VIA app): map back to the
        // internal keyboard, last-writer-wins.
        var (hue, sat) = (seen.Item2, seen.Item3);

        // Device went dark → internal off, keeping the slider value and colour
        // sources untouched for the come-back. Device lit up from off → restore.
        if (seen.Item4 == 0 && state.Mode != "off")
        {
            state.LastEffectMode = state.Mode;
            state.Mode = "off";
            state.ExternalEffect = seen.Item1;
            state.ExternalHue = hue;
            state.ExternalSat = sat;
            state.ExternalBrightness = 0;
            state.ExternalSpeed = seen.Item5;
            _pushed = seen;
            _saveState();
            _dispatcher.TryEnqueue(() => DeviceStateMirrored?.Invoke());
            return;
        }

        if (seen.Item4 > 0 && state.Mode == "off")
        {
            state.Mode = state.LastEffectMode is "off" or null or "" ? "static" : state.LastEffectMode;
        }

        var definition = ViaDefinitionStore.GetForDevice(_hid.VendorId, _hid.ProductId);
        var key = definition.Effects.FirstOrDefault(e => e.Id == seen.Item1)?.Key ?? "";
        var internalMode = ExternalEffectToInternal(key);

        if (internalMode is not null && state.Mode != internalMode && state.Mode != "music")
        {
            state.Mode = internalMode;
            if (internalMode != "music")
            {
                state.LastEffectMode = internalMode;
            }
        }

        var deviceColour = HsvToRgb(hue, sat, 255);
        if (state.Mode == "breathe")
        {
            // Sync keeps breathe single-colour; the VIA breathing colour IS the palette.
            state.Palettes["breathe"] = new List<Color> { deviceColour };
        }
        else if (state.Mode is "colorbreathe" or "transform" or "blink")
        {
            if (state.Palettes.TryGetValue(state.Mode, out var palette) && palette.Count > 0)
            {
                palette[0] = deviceColour;
            }
        }
        else if (state.Mode is "static" or "dynamic")
        {
            state.Color = deviceColour;
            if (state.SyncSource != "none")
            {
                state.SyncSource = "none"; // a device override switches to manual
            }
        }

        state.Brightness = Math.Clamp(seen.Item4, 0, 255);
        state.Speed = FromViaSpeed(seen.Item5);
        state.ExternalEffect = seen.Item1;
        state.ExternalHue = hue;
        state.ExternalSat = sat;
        state.ExternalBrightness = seen.Item4;
        state.ExternalSpeed = seen.Item5;

        _pushed = seen;
        _saveState();
        _dispatcher.TryEnqueue(() => DeviceStateMirrored?.Invoke());
    }

    /// <summary>External effect key → internal mode (null = no match, colour and
    /// brightness only). Public so the External page can adopt device-space
    /// writes into the internal state while sync is on.</summary>
    public static string? ExternalEffectToInternal(string key)
    {
        if (key is "none" or "solid_color" or "alphas_mods" or "gradient_up_down" or "gradient_left_right")
        {
            return "static";
        }

        if (key == "breathing")
        {
            return "breathe";
        }

        if (key.StartsWith("hue_"))
        {
            return "colorbreathe";
        }

        if (key.StartsWith("cycle_") || key.StartsWith("rainbow_") || key.StartsWith("band_"))
        {
            return "transform";
        }

        if (key.StartsWith("raindrops") || key.Contains("splash") || key.StartsWith("solid_reactive") ||
            key.StartsWith("starlight") || key.StartsWith("pixel") || key is "digital_rain" or "riverflow" or "typing_heatmap")
        {
            return "blink";
        }

        return null; // no reasonable match - colour+brightness only
    }

    private static int ResolveEffectId(ViaDefinition definition, string? key, int fallback)
    {
        if (key is null)
        {
            return fallback;
        }

        var match = definition.Effects.FirstOrDefault(e => e.Key == key);
        return match is not null ? match.Id : fallback;
    }

    // --------------------------------------------------- speed scale (0.25-4.0 ↔ 0-255)

    /// <summary>Internal speed multiplier → VIA effect-speed byte (higher = faster).</summary>
    private static int ToViaSpeed(double multiplier) =>
        Math.Clamp((int)Math.Round((multiplier - 0.25) * 68.0), 0, 255);

    /// <summary>VIA effect-speed byte → internal speed multiplier.</summary>
    private static double FromViaSpeed(int via) =>
        Math.Clamp(0.25 + via / 68.0, 0.25, 4.0);

    // ------------------------------------------------------- colour conversion

    /// <summary>WinUI RGB → QMK HSV (all channels 0-255).</summary>
    public static (int Hue, int Sat) RgbToHsv(Color colour)
    {
        RgbToHsv(colour.R, colour.G, colour.B, out var h, out var s, out _);
        return (h, s);
    }

    public static void RgbToHsv(int r, int g, int b, out int hue, out int sat, out int val)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;

        val = max;
        sat = max == 0 ? 0 : delta * 255 / max;

        if (delta == 0)
        {
            hue = 0;
            return;
        }

        int h;
        if (max == r)
        {
            h = 60 * (g - b) / delta;
        }
        else if (max == g)
        {
            h = 120 + 60 * (b - r) / delta;
        }
        else
        {
            h = 240 + 60 * (r - g) / delta;
        }

        if (h < 0)
        {
            h += 360;
        }

        hue = h * 255 / 360;
    }

    /// <summary>QMK HSV (0-255 scales) → WinUI RGB.</summary>
    public static Color HsvToRgb(int hue, int sat, int val)
    {
        var h = hue * 360.0 / 255.0;
        var s = sat / 255.0;
        var v = val / 255.0;

        var c = v * s;
        var x = c * (1 - Math.Abs(h / 60.0 % 2 - 1));
        var m = v - c;

        double r, g, b;
        (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };

        return StateStore.FromRgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    public void Dispose()
    {
        _hid.Disconnected -= OnHidDisconnected;
        _timer.Stop();
    }
}
