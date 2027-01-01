using System.Diagnostics;
using HidSharp;

namespace ClevoKbGui.Services;

/// <summary>
/// Transport + command layer for VIA-compatible QMK keyboards over the raw-HID
/// interface (usage page 0xFF60, usage 0x61 — distinct from the keyboard-input
/// interface). Reports are 32 bytes: [command, channel, valueId, values...].
/// The firmware answers in the same buffer, which arrives as the input report;
/// unknown commands come back with 0xFF (id_unhandled), which the channel probe
/// uses. Lighting writes are noeeprom variants — persistence requires SaveEeprom.
/// </summary>
public sealed class ViaHidService : IDisposable
{
    // VIA protocol command ids (QMK via.h, quantum/via.h — the full dispatch
    // table; only the lighting subset was used before the keymap probe).
    private const byte CmdGetProtocolVersion = 0x01;
    private const byte CmdGetKeyboardValue = 0x02;
    private const byte CmdSetKeyboardValue = 0x03;
    private const byte CmdDynamicKeymapGetKeycode = 0x04;
    private const byte CmdDynamicKeymapSetKeycode = 0x05;
    private const byte CmdDynamicKeymapReset = 0x06;
    private const byte CmdCustomSetValue = 0x07;
    private const byte CmdCustomGetValue = 0x08;
    private const byte CmdCustomSave = 0x09;
    private const byte CmdEepromReset = 0x0A;
    private const byte CmdMacroGetCount = 0x0C;
    private const byte CmdMacroGetBufferSize = 0x0D;
    private const byte CmdMacroGetBuffer = 0x0E;
    private const byte CmdMacroSetBuffer = 0x0F;
    private const byte CmdMacroReset = 0x10;
    private const byte CmdDynamicKeymapGetLayerCount = 0x11;
    private const byte CmdDynamicKeymapGetBuffer = 0x12;
    private const byte CmdDynamicKeymapSetBuffer = 0x13;
    private const byte CmdDynamicKeymapGetEncoder = 0x14;
    private const byte CmdDynamicKeymapSetEncoder = 0x15;
    private const byte CmdUnhandled = 0xFF;

    // Lighting channel ids.
    public const byte ChannelRgbMatrix = 3;
    public const byte ChannelRgbLight = 2;
    public const byte ChannelBacklight = 1;

    // RGB-matrix value ids.
    public const byte ValueBrightness = 1;
    public const byte ValueEffect = 2;
    public const byte ValueEffectSpeed = 3;
    public const byte ValueColor = 4;

    // Empirical firmware law (Essential75, VIA protocol 0x0C00, verified via
    // via.log round trips): the brightness SET stores the raw byte as-is while
    // GET returns raw x 255/200 - normalized over the firmware's true ceiling of
    // 200. GET 255 == raw 200 == the absolute maximum the Fn shortcuts reach too
    // (the definition JSON's 160 ceiling under-drives; raw 160 only reads back
    // as GET 204). All app-facing values are normalized 0-255; only the wire
    // write scales down.
    public const byte RawBrightnessMax = 200;

    /// <summary>Normalized 0-255 → the raw byte the firmware stores.</summary>
    public static byte ToRawBrightness(byte normalized) =>
        (byte)((normalized * RawBrightnessMax + 127) / 255);

    private const int PayloadSize = 32;
    private const int ReadTimeoutMs = 250;

    private static readonly SemaphoreSlim IoLock = new(1, 1);

    // A device that stops answering this many transactions in a row (even with
    // pure timeouts rather than a hard I/O error) is treated as gone. The
    // misaligned-first-reply recovery never needs more than a couple of
    // retries, so a real device stays well below this.
    private const int MaxConsecutiveTimeouts = 5;

    private HidDevice? _device;
    private HidStream? _stream;
    private byte _channel;                     // probed working lighting channel
    private readonly System.Threading.SemaphoreSlim _busy = new(1, 1);
    private readonly HidDeviceWatcher _watcher;
    private readonly System.Threading.Timer _reconcileTimer;
    private string? _deadReason;               // set by a failed transaction (caller holds _busy)
    private int _consecutiveTimeouts;
    private int _reconciling;
    private int _reconcileAgain;
    private int _reconcileRetries;
    private int _disposed;
    private DateTime _lastNoDeviceLog = DateTime.MinValue;

    public bool IsConnected => _stream is not null;
    public byte Channel => _channel;
    public string DeviceSummary { get; private set; } = "";
    public int ProtocolVersion { get; private set; }
    public int VendorId { get; private set; }
    public int ProductId { get; private set; }

    /// <summary>Latest log lines land here too so pages can show live evidence.</summary>
    public event Action<string>? LogLine;
    public event Action? Connected;
    public event Action? Disconnected;

    public ViaHidService()
    {
        _reconcileTimer = new System.Threading.Timer(_ => _ = ReconcileAsync(), null, Timeout.Infinite, Timeout.Infinite);
        try
        {
            // HidSharp's Windows device list invalidates its cached enumeration
            // and raises Changed on HID interface arrival/removal; subscribing
            // before the first enumeration means hotplug is live from launch.
            DeviceList.Local.Changed += OnDeviceListChanged;
        }
        catch (Exception ex)
        {
            Log("device watcher: HidSharp Changed subscribe failed - " + ex.Message);
        }

        _watcher = new HidDeviceWatcher();
        _watcher.Arrived += OnInterfaceArrived;
        _watcher.Removed += OnInterfaceRemoved;
        try
        {
            _watcher.Start();
        }
        catch (Exception ex)
        {
            Log("device watcher: start failed - " + ex.Message);
        }
    }

    internal static void Log(string line)
    {
        try
        {
            var path = Path.Combine(StateStore.Directory, "via.log");
            File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {line}\r\n");
        }
        catch
        {
            // Logging must never break the transport.
        }
    }

    /// <summary>Finds the first raw-HID (0xFF60/0x61) device, optionally restricted to a VID/PID pair.</summary>
    public static HidDevice? FindRawHidDevice(int? vid = null, int? pid = null)
    {
        foreach (var device in DeviceList.Local.GetHidDevices())
        {
            try
            {
                if (vid is not null && device.VendorID != vid)
                {
                    continue;
                }

                if (pid is not null && device.ProductID != pid)
                {
                    continue;
                }

                var descriptor = device.GetReportDescriptor();
                foreach (var item in descriptor.DeviceItems)
                {
                    foreach (var usage in item.Usages.GetAllValues())
                    {
                        var page = (usage >> 16) & 0xFFFF;
                        var id = usage & 0xFFFF;
                        if (page == 0xFF60 && id == 0x61)
                        {
                            return device;
                        }
                    }
                }
            }
            catch
            {
                // Devices that fail to expose a descriptor are simply not VIA boards.
            }
        }

        return null;
    }

    /// <summary>Opens the device, reads the protocol version, probes the lighting channel.</summary>
    public async Task<bool> ConnectAsync(int? vid = null, int? pid = null)
    {
        return await Task.Run(async () =>
        {
            await _busy.WaitAsync();
            try
            {
                DisconnectLocked();
                _deadReason = null;
                _consecutiveTimeouts = 0;

                var device = FindRawHidDevice(vid, pid);
                if (device is null)
                {
                    // Polling paths (sync retry / arrival reconcile) call this
                    // repeatedly while the board is away: keep via.log quiet.
                    var now = DateTime.UtcNow;
                    if (now - _lastNoDeviceLog > TimeSpan.FromSeconds(30))
                    {
                        _lastNoDeviceLog = now;
                        Log("connect: no raw-HID (FF60:61) device found");
                    }
                    return false;
                }

                _device = device;
                _stream = device.Open();
                _stream.ReadTimeout = ReadTimeoutMs;
                _stream.WriteTimeout = ReadTimeoutMs;
                VendorId = device.VendorID;
                ProductId = device.ProductID;
                _lastNoDeviceLog = DateTime.MinValue;

                DeviceSummary = $"{device.GetProductName()} (VID {device.VendorID:X4}, PID {device.ProductID:X4})";
                Log($"connect: opened {DeviceSummary}, inLen={device.GetMaxInputReportLength()} outLen={device.GetMaxOutputReportLength()}");

                // Protocol version handshake: reply = [0x01, minor, major, ...].
                // The interface sometimes answers the FIRST transaction with a
                // stale/misaligned report after the device sat idle (probe
                // evidence 2026-11-21: garbage replies, then clean on the second
                // open). Drain: repeat the handshake until the echo id is sane.
                var reply = (byte[]?)null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    reply = Transaction(CmdGetProtocolVersion, null);
                    if (reply is { } r && r[0] == CmdGetProtocolVersion)
                    {
                        break;
                    }
                    Log($"connect: handshake attempt {attempt + 1} gave a misaligned reply - draining");
                }
                if (reply is { } version && version[0] == CmdGetProtocolVersion)
                {
                    ProtocolVersion = version[1] | (version[2] << 8);
                    Log($"connect: protocol version 0x{ProtocolVersion:X4} ({ProtocolVersion})");
                }
                else
                {
                    ProtocolVersion = 0;
                    Log("connect: no protocol version reply (not a VIA firmware?)");
                }

                _channel = ProbeChannelLocked();

                // Brightness-law sanity check with zero visual impact: read, rewrite
                // the same value through the raw scale, read again. Must use direct
                // Transactions - the public async methods would deadlock on _busy,
                // which this connect flow already holds.
                if (_channel != 0)
                {
                    var get0 = Transaction(CmdCustomGetValue, new byte[] { _channel, ValueBrightness, 0 });
                    var get0Value = get0 is { } g0 && g0[0] == CmdCustomGetValue ? g0[3] : (byte)0xFF;
                    var raw = ToRawBrightness(get0Value);
                    Transaction(CmdCustomSetValue, new byte[] { _channel, ValueBrightness, raw });
                    var get1 = Transaction(CmdCustomGetValue, new byte[] { _channel, ValueBrightness, 0 });
                    var get1Value = get1 is { } g1 && g1[0] == CmdCustomGetValue ? g1[3] : (byte)0xFF;
                    Log(Math.Abs(get1Value - get0Value) <= 2
                        ? $"brightness law ok: get={get0Value} raw={raw} get'={get1Value} (scale {RawBrightnessMax})"
                        : $"brightness law MISMATCH: get={get0Value} raw={raw} get'={get1Value} (scale {RawBrightnessMax} may be wrong)");
                }

                InvalidateIfDeadLocked();
                if (_stream is null)
                {
                    return false;
                }

                _reconcileRetries = 0;
                Connected?.Invoke();
                return _channel != 0;
            }
            catch (Exception ex)
            {
                Log($"connect: failed - {ex.Message}");
                _deadReason = null;
                _consecutiveTimeouts = 0;
                DisconnectLocked();
                return false;
            }
            finally
            {
                _busy.Release();
            }
        });
    }

    public void Disconnect()
    {
        _busy.Wait();
        try
        {
            DisconnectLocked();
        }
        finally
        {
            _busy.Release();
        }
    }

    private void DisconnectLocked()
    {
        _deadReason = null;
        _consecutiveTimeouts = 0;
        if (CloseStreamLocked("disconnect"))
        {
            Disconnected?.Invoke();
        }
    }

    /// <summary>
    /// Flips to disconnected when the last transaction hit a dead handle (I/O
    /// error or too many consecutive timeouts). Caller holds _busy.
    /// </summary>
    private void InvalidateIfDeadLocked()
    {
        if (_deadReason is null)
        {
            return;
        }

        var reason = _deadReason;
        _deadReason = null;
        _consecutiveTimeouts = 0;
        if (CloseStreamLocked($"disconnect: handle invalidated ({reason})"))
        {
            Disconnected?.Invoke();
            // The handle died while the board may still be present (firmware
            // hiccup / transient I/O failure): re-enumerate and reopen shortly.
            // A true unplug finds nothing; the arrival event reconnects later.
            ScheduleReconcile(400);
        }
    }

    /// <summary>Closes and clears the open handle. Caller holds _busy.</summary>
    private bool CloseStreamLocked(string logLine)
    {
        var hadStream = _stream is not null;
        if (hadStream)
        {
            try { _stream!.Dispose(); } catch { /* already gone */ }
            _stream = null;
            Log(logLine);
        }

        _device = null;
        DeviceSummary = "";
        ProtocolVersion = 0;
        VendorId = 0;
        ProductId = 0;
        _channel = 0;
        return hadStream;
    }

    // ------------------------------------------------------------- hotplug

    private static string NormalizeInterfacePath(string path)
    {
        var p = path.Trim();
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            p = p[4..];
        }
        return p.ToLowerInvariant();
    }

    /// <summary>Interface identity without the trailing #{guid} (and any \kbd collection suffix).</summary>
    private static string InterfaceKey(string path)
    {
        var p = NormalizeInterfacePath(path);
        var hash = p.IndexOf("#{", StringComparison.Ordinal);
        if (hash > 0)
        {
            p = p[..hash];
        }
        return p;
    }

    private bool PathMatchesCurrent(string path)
    {
        var device = _device;
        if (device is null || string.IsNullOrEmpty(path))
        {
            return false;
        }

        try
        {
            return InterfaceKey(device.DevicePath) == InterfaceKey(path);
        }
        catch
        {
            return false;
        }
    }

    private void OnInterfaceRemoved(string path)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Log($"device-change: HID interface removed {path}");
        if (!PathMatchesCurrent(path))
        {
            return;
        }

        try
        {
            // Immediate invalidation on unplug: closes the handle and raises
            // Disconnected so both UIs switch to the empty state at once.
            Disconnect();
        }
        catch (Exception ex)
        {
            Log("device-change: disconnect failed - " + ex.Message);
        }
    }

    private void OnInterfaceArrived(string path)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Log($"device-change: HID interface arrived {path}");
        ScheduleReconcile(200);
    }

    private void OnDeviceListChanged(object? sender, DeviceListChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Log("device-change: HidSharp device list changed");
        ScheduleReconcile(150);
    }

    private void ScheduleReconcile(int delayMs)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _reconcileTimer.Change(delayMs, Timeout.Infinite);
        }
        catch
        {
            // Timer disposed during shutdown.
        }
    }

    private async Task ReconcileAsync()
    {
        if (Interlocked.Exchange(ref _reconciling, 1) != 0)
        {
            Interlocked.Exchange(ref _reconcileAgain, 1);
            return;
        }

        try
        {
            do
            {
                Interlocked.Exchange(ref _reconcileAgain, 0);
                await ReconcileOnceAsync();
            }
            while (Volatile.Read(ref _reconcileAgain) != 0 && Volatile.Read(ref _disposed) == 0);
        }
        finally
        {
            Interlocked.Exchange(ref _reconciling, 0);
        }

        if (Volatile.Read(ref _reconcileAgain) != 0 && Volatile.Read(ref _disposed) == 0)
        {
            ScheduleReconcile(50);
        }
    }

    private async Task ReconcileOnceAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            if (IsConnected)
            {
                // Re-enumerate fresh: if the open device's interface path is no
                // longer present, the board was replugged (possibly to another
                // port with a new instance path) and the handle is stale.
                if (await Task.Run(IsCurrentDevicePresent))
                {
                    return;
                }

                Log("device-change: current device no longer present - disconnecting");
                Disconnect();
            }

            if (IsConnected)
            {
                return;
            }

            // Fresh enumeration, fresh open, full protocol handshake: the same
            // path as a first connection (no cached device path is reused).
            var ok = await ConnectAsync();
            if (!ok && !IsConnected && FindRawHidDevice() is not null && _reconcileRetries < 4)
            {
                // Board is present but open/handshake failed (HID stack still
                // settling right after plug-in): retry shortly.
                _reconcileRetries++;
                ScheduleReconcile(800);
            }
        }
        catch (Exception ex)
        {
            Log("reconcile failed - " + ex.Message);
        }
    }

    private bool IsCurrentDevicePresent()
    {
        var device = _device;
        if (device is null)
        {
            return false;
        }

        string key;
        try
        {
            key = InterfaceKey(device.DevicePath);
        }
        catch
        {
            return false;
        }

        try
        {
            foreach (var d in DeviceList.Local.GetHidDevices())
            {
                if (InterfaceKey(d.DevicePath) == key)
                {
                    return true;
                }
            }
        }
        catch
        {
            // Enumeration failure: assume gone; the reconnect path re-enumerates.
        }

        return false;
    }

    /// <summary>Tries rgb_matrix (3), rgblight (2), backlight (1); a channel that answers
    /// anything other than id_unhandled counts as supported. Returns 0 when none.</summary>
    private byte ProbeChannelLocked()
    {
        foreach (var channel in new byte[] { ChannelRgbMatrix, ChannelRgbLight, ChannelBacklight })
        {
            var reply = Transaction(CmdCustomGetValue, new byte[] { channel, ValueBrightness, 0 });
            if (reply is { } r && r[0] == CmdCustomGetValue)
            {
                Log($"probe: channel {channel} supported (brightness={r[3]})");
                return channel;
            }

            Log($"probe: channel {channel} unhandled");
        }

        return 0;
    }

    // ------------------------------------------------------------- public API

    /// <summary>Discards any pending stale reply (e.g. one that outlived its
    /// transaction's timeout). Cheap when the stream is clean (~30 ms).</summary>
    public async Task DrainAsync() => await Task.Run(() =>
    {
        var stream = _stream;
        var device = _device;
        if (stream is null || device is null)
        {
            return;
        }

        lock (IoLock)
        {
            try
            {
                stream.ReadTimeout = 30;
                var buffer = new byte[Math.Max(device.GetMaxInputReportLength(), PayloadSize + 1)];
                try
                {
                    _ = stream.Read(buffer, 0, buffer.Length);
                    Log("drain: swallowed a pending reply before polling");
                }
                catch
                {
                    // Clean stream - nothing to discard.
                }
                finally
                {
                    stream.ReadTimeout = ReadTimeoutMs;
                }
            }
            catch
            {
                // Drain is hygiene; never fail the caller.
            }
        }
    });

    /// <summary>Null on timeout/absence - callers must distinguish "device says
    /// zero" from "device said nothing" (a timed-out brightness read as 0 once
    /// mapped the whole app to lights-off).</summary>
    public Task<byte?> TryGetBrightnessAsync() => ValueAsync(ValueBrightness);

    /// <summary>See TryGetBrightnessAsync.</summary>
    public Task<byte?> TryGetEffectAsync() => ValueAsync(ValueEffect);

    /// <summary>See TryGetBrightnessAsync.</summary>
    public Task<byte?> TryGetSpeedAsync() => ValueAsync(ValueEffectSpeed);

    public async Task<byte> GetBrightnessAsync()
    {
        var reply = await ValueAsync(ValueBrightness);
        return reply ?? 0;
    }

    /// <summary>Sets brightness in normalized 0-255 (GET) space; the wire write is
    /// scaled to the firmware's raw ceiling so 255 really is the maximum.</summary>
    public Task SetBrightnessAsync(byte normalized) => SetValueAsync(ValueBrightness, ToRawBrightness(normalized));

    public async Task<byte> GetEffectAsync()
    {
        var reply = await ValueAsync(ValueEffect);
        return reply ?? 0;
    }

    public Task SetEffectAsync(byte effect) => SetValueAsync(ValueEffect, effect);

    public async Task<byte> GetSpeedAsync()
    {
        var reply = await ValueAsync(ValueEffectSpeed);
        return reply ?? 0;
    }

    public Task SetSpeedAsync(byte speed) => SetValueAsync(ValueEffectSpeed, speed);

    /// <summary>Gets hue/sat in QMK 0-255 scales. Returns null when unsupported.</summary>
    public async Task<(byte Hue, byte Sat)?> GetColorAsync()
    {
        if (!IsConnected)
        {
            return null;
        }

        return await Task.Run<(byte, byte)?>(async () =>
        {
            await _busy.WaitAsync();
            try
            {
                var reply = Transaction(CmdCustomGetValue, new byte[] { _channel, ValueColor, 0 });
                InvalidateIfDeadLocked();
                if (reply is not null && reply[0] == CmdCustomGetValue && reply[1] == _channel && reply[2] == ValueColor)
                {
                    return ((byte)reply[3], (byte)reply[4]); // success reads are not logged (via.log bloat fix)
                }

                Log(reply is null ? (IsConnected ? "get color -> timeout" : "get color -> disconnected") : $"get color -> unexpected {Hex(reply)}");
                return null;
            }
            finally
            {
                _busy.Release();
            }
        });
    }

    public Task SetColorAsync(byte hue, byte sat) =>
        RunRawAsync(CmdCustomSetValue, new byte[] { _channel, ValueColor, hue, sat });

    /// <summary>Commits current lighting values to EEPROM (the only persisted write).</summary>
    public Task SaveEepromAsync() => RunRawAsync(CmdCustomSave, new byte[] { _channel, 0, 0 });

    // ------------------------------------------------------------ plumbing

    private async Task<byte?> ValueAsync(byte valueId)
    {
        if (!IsConnected)
        {
            return null;
        }

        return await Task.Run<byte?>(async () =>
        {
            await _busy.WaitAsync();
            try
            {
                var reply = Transaction(CmdCustomGetValue, new byte[] { _channel, valueId, 0 });
                InvalidateIfDeadLocked();
                if (reply is not null && reply[0] == CmdCustomGetValue && reply[1] == _channel && reply[2] == valueId)
                {
                    return (byte)reply[3]; // success reads are not logged (via.log bloat fix)
                }

                Log(reply is null ? (IsConnected ? $"get value {valueId} -> timeout" : $"get value {valueId} -> disconnected") : $"get value {valueId} -> unexpected {Hex(reply)}");
                return null;
            }
            finally
            {
                _busy.Release();
            }
        });
    }

    private Task SetValueAsync(byte valueId, byte value) =>
        RunRawAsync(CmdCustomSetValue, new byte[] { _channel, valueId, value });

    /// <summary>Write + drain. Runs on a worker thread so the UI never blocks.</summary>
    private async Task RunRawAsync(byte command, byte[]? tail)
    {
        if (!IsConnected)
        {
            return;
        }

        await Task.Run(async () =>
        {
            await _busy.WaitAsync();
            try
            {
                var reply = Transaction(command, tail);
                InvalidateIfDeadLocked();
                Log($"{command:x2} {Hex(tail ?? Array.Empty<byte>())} -> {(reply is null ? (IsConnected ? "timeout" : "disconnected") : Hex(reply))}");
            }
            finally
            {
                _busy.Release();
            }
        });
    }

    /// <summary>
    /// Raw VIA command pass-through for keymap/macros: sends [command, tail...]
    /// and returns the echoed reply payload (or null on timeout). Serialized through
    /// the same _busy/IoLock discipline as the lighting paths.
    /// Self-heals the interface's occasional misaligned reply (probe-verified
    /// 2026-11-21: the first transaction after an idle open answers garbage, and
    /// long chunked sequences can desync mid-stream) by validating the echoed
    /// command id and retrying the transaction once.
    /// </summary>
    public Task<byte[]?> RawTransactionAsync(byte command, byte[]? tail) => Task.Run(() =>
    {
        _busy.Wait();
        try
        {
            if (_stream is null)
            {
                return null; // not connected: fail fast without logging a timeout
            }

            byte[]? reply = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                reply = Transaction(command, tail);
                InvalidateIfDeadLocked();
                // Log WRITE commands and every FAILURE; routine reads (the
                // 1 Hz lighting polls that grew via.log past 180 MB) stay
                // silent unless they misbehave.
                if (IsWriteCommand(command) || reply is null || reply[0] != command)
                {
                    Log($"{command:x2} {Hex(tail ?? Array.Empty<byte>())} -> {(reply is null ? (IsConnected ? "timeout" : "disconnected") : Hex(reply))}{(attempt > 0 ? " (retry)" : "")}");
                }
                if (reply is not null && reply[0] == command)
                {
                    return reply;
                }
                if (_stream is null)
                {
                    return null; // dead handle invalidated: no point retrying
                }
                // Misaligned: the reply belongs to another command (or timed out).
                // A second identical transaction re-syncs the report stream.
            }
            return reply;
        }
        finally
        {
            _busy.Release();
        }
    });

    /// <summary>Commands that CHANGE device state — always logged (diagnostic
    /// record for every fix's verification). Everything else is a read.</summary>
    private static bool IsWriteCommand(byte command) =>
        command is 0x03 or 0x05 or 0x06 or 0x07 or 0x09 or 0x0A or 0x0F or 0x10 or 0x13 or 0x15;

    /// <summary>Sends [reportId0, payload...] and reads the echo response. Caller holds _busy.</summary>
    private byte[]? Transaction(byte command, byte[]? tail)
    {
        var stream = _stream;
        var device = _device;
        if (stream is null || device is null)
        {
            return null;
        }

        lock (IoLock)
        {
            try
            {
                var outLen = device.GetMaxOutputReportLength();
                var outBuf = new byte[Math.Max(outLen, PayloadSize + 1)];
                outBuf[0] = 0; // report id
                outBuf[1] = command;
                if (tail is not null)
                {
                    Array.Copy(tail, 0, outBuf, 2, Math.Min(tail.Length, PayloadSize - 1));
                }

                stream.Write(outBuf, 0, outBuf.Length);

                var inLen = Math.Max(device.GetMaxInputReportLength(), PayloadSize + 1);
                var inBuf = new byte[inLen];
                int read;
                try
                {
                    read = stream.Read(inBuf, 0, inBuf.Length);
                }
                catch (TimeoutException)
                {
                    // A late reply can land just after the timeout; if it is not
                    // swallowed here the NEXT transaction consumes it as its own
                    // and every following read is shifted by one (observed live:
                    // responses lagging one command behind after a timeout burst).
                    try
                    {
                        stream.ReadTimeout = 40;
                        _ = stream.Read(inBuf, 0, inBuf.Length);
                        Log("drain: swallowed a late reply after timeout");
                    }
                    catch
                    {
                        // Nothing arrived - the timeout was a genuine silence.
                    }
                    finally
                    {
                        stream.ReadTimeout = ReadTimeoutMs;
                    }

                    if (++_consecutiveTimeouts >= MaxConsecutiveTimeouts)
                    {
                        _deadReason ??= $"{_consecutiveTimeouts} consecutive timeouts";
                    }
                    return null;
                }

                if (read < PayloadSize + 1)
                {
                    return null;
                }

                _consecutiveTimeouts = 0;
                // Payload starts after the report id byte.
                var payload = new byte[PayloadSize];
                Array.Copy(inBuf, 1, payload, 0, PayloadSize);
                return payload;
            }
            catch (Exception ex)
            {
                // Hard I/O failure on the open handle (e.g. "The device is not
                // connected" after a replug): flag it so the caller invalidates
                // the stream and flips to disconnected instead of silently
                // timing out forever on a stale handle.
                Log($"transaction {command:x2} failed - {ex.Message}");
                _deadReason ??= ex.Message;
                return null;
            }
        }
    }

    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes.AsSpan(0, Math.Min(bytes.Length, 8)).ToArray());

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { DeviceList.Local.Changed -= OnDeviceListChanged; } catch { }
        try { _watcher.Dispose(); } catch { }
        try { _reconcileTimer.Dispose(); } catch { }
        try { Disconnect(); } catch { }
        _busy.Dispose();
        GC.SuppressFinalize(this);
    }
}
