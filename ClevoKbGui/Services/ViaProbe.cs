using System.Text;

namespace ClevoKbGui.Services;

/// <summary>
/// Read-mostly VIA capability probe (batch research step — NOT a feature).
/// Walks the dynamic-keymap command set against the connected board and logs
/// every raw reply so the report can compare firmware behaviour against the
/// QMK source (quantum/via.c dispatch + quantum/dynamic_keymap.c). WRITE
/// commands: only id 0x05 with the key's OWN current value (a no-op round
/// trip — 2 EEPROM writes total). Macro set (0x0F) and macro reset (0x10) are
/// never sent: 0x0F requires the buffer-validity convention and 0x10 would
/// wipe the user's macros.
/// </summary>
public static class ViaProbe
{
    private static readonly string LogPath =
        Path.Combine(StateStore.Directory, "via-probe.log");

    public static int Run()
    {
        var outLog = new StringBuilder();
        void Say(string line)
        {
            var stamped = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
            outLog.AppendLine(stamped);
            Console.WriteLine(stamped);
        }

        using var hid = new ViaHidService();
        Say($"probe start {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

        hid.ConnectAsync().Wait(8000);
        if (!hid.IsConnected)
        {
            Say("FATAL: no raw-HID (0xFF60/0x61) device connected — plug the keyboard in.");
            File.WriteAllText(LogPath, outLog.ToString());
            return 2;
        }
        Say($"device: {hid.DeviceSummary}");

        // ---- 0x01 protocol version (reply [id, minor, major, ...]) ----
        var ver = hid.RawTransactionAsync(0x01, null).Result;
        Say(ver is { } v1
            ? $"0x01 GET_PROTOCOL_VERSION -> minor {v1[2]}, major {v1[3]} (0x{v1[2] | (v1[3] << 8):X4})"
            : "0x01 GET_PROTOCOL_VERSION -> TIMEOUT");

        // ---- 0x11 layer count ----
        int layerCount = -1;
        var layers = hid.RawTransactionAsync(0x11, new byte[] { 0, 0, 0 }).Result;
        // Reply payload = [command_id, command_data...] — count sits at [1]
        // (via.c: command_data[0] = dynamic_keymap_get_layer_count()).
        if (layers is { } lv && lv[0] == 0x11)
        {
            layerCount = lv[1];
            Say($"0x11 GET_LAYER_COUNT -> {layerCount}");
        }
        else
        {
            Say($"0x11 GET_LAYER_COUNT -> {(layers is null ? "TIMEOUT" : $"echo {Hex(layers)}")}");
        }

        // ---- 0x04 matrix walk on layer 0: bounded 8x22 ----
        int rows = 0, cols = 0;
        var keycodes = new Dictionary<(int r, int c), int>();
        for (var r = 0; r < 8; r++)
        {
            var any = false;
            for (var c = 0; c < 22; c++)
            {
                var kc = GetKeycode(hid, 0, r, c, out var ok);
                if (!ok) { continue; }
                keycodes[(r, c)] = kc;
                any = true;
                cols = Math.Max(cols, c + 1);
            }
            if (any) { rows = r + 1; }
        }
        Say($"0x04 matrix walk: {rows} rows x {cols} cols answered on layer 0 ({keycodes.Count} positions)");

        // ---- full dump of the disputed rows: matrix row 3 (shift row + nav) and
        // the extra row 7, so the mapping questions get answered from the device
        for (var dumpRow = 0; dumpRow < rows; dumpRow++)
        {
            var cells = new List<string>();
            for (var c = 0; c < cols; c++)
            {
                var kc = keycodes.TryGetValue((dumpRow, c), out var v) ? v : -1;
                cells.Add(kc < 0 ? "----" : $"{kc:X4}");
            }
            Say($"row {dumpRow}: {string.Join(' ', cells)}");
        }

        // ---- per-layer samples: first 10 non-TRNS keycodes per layer ----
        for (var l = 0; l < Math.Max(1, layerCount); l++)
        {
            var samples = new List<string>();
            for (var r = 0; r < rows && samples.Count < 10; r++)
            {
                for (var c = 0; c < cols && samples.Count < 10; c++)
                {
                    var kc = GetKeycode(hid, l, r, c, out var ok);
                    if (!ok || kc is 0x0000 or 0x0001) { continue; } // skip NO/TRNS padding
                    samples.Add($"({l},{r},{c})=0x{kc:X4}{KeycodeName(kc)}");
                }
            }
            Say($"layer {l} samples: {(samples.Count > 0 ? string.Join(", ", samples) : "all TRNS/NO")}");
        }

        // 0x05 set round-trip at (0,0,0): read -> write same -> read.
        if (keycodes.TryGetValue((0, 0), out var original))
        {
            Say($"0x05 SET round-trip at (0,0,0): current 0x{original:X4}");
            var setTail = new byte[] { 0, 0, 0, (byte)(original >> 8), (byte)(original & 0xFF) };
            var setReply = hid.RawTransactionAsync(0x05, setTail).Result;
            Say($"0x05 -> {(setReply is null ? "TIMEOUT" : $"echo {Hex(setReply)}")}");
            var verify = GetKeycode(hid, 0, 0, 0, out var ok2);
            Say($"0x04 verify after SET -> 0x{verify:X4} ({(ok2 ? "ok" : "timeout")}) {(verify == original ? "MATCHES original — no functional change" : "DIFFERS — FLAG")}");
        }
        else
        {
            Say("0x05 SET round-trip skipped: (0,0,0) did not answer");
        }

        // ---- macros: 0x0C count, 0x0D buffer size, 0x0E full read (READ-ONLY) ----
        var mc = hid.RawTransactionAsync(0x0C, new byte[] { 0, 0, 0 }).Result;
        int macroCount = mc is { } m1 && m1[0] == 0x0C ? m1[1] : -1;
        Say($"0x0C MACRO_GET_COUNT -> {(macroCount >= 0 ? macroCount.ToString() : (mc is null ? "TIMEOUT" : $"echo {Hex(mc)}"))}");

        var ms = hid.RawTransactionAsync(0x0D, new byte[] { 0, 0, 0 }).Result;
        int macroSize = -1;
        if (ms is { } m2 && m2[0] == 0x0D)
        {
            // command_data[0..1] = size big-endian (via.c: size >> 8, size & 0xFF).
            macroSize = (m2[1] << 8) | m2[2];
            Say($"0x0D MACRO_GET_BUFFER_SIZE -> {macroSize} bytes");
        }
        else
        {
            Say($"0x0D MACRO_GET_BUFFER_SIZE -> {(ms is null ? "TIMEOUT" : $"echo {Hex(ms)}")}");
        }

        if (macroSize > 0)
        {
            var bytes = new List<byte>();
            var invalid = 0;
            for (var off = 0; off < macroSize; off += 28)
            {
                var size = Math.Min(28, macroSize - off);
                // command_data = [off_hi, off_lo, size]; reply echoes them and the
                // macro bytes follow at payload[4..].
                var tail = new byte[] { (byte)(off >> 8), (byte)(off & 0xFF), (byte)size };
                var reply = hid.RawTransactionAsync(0x0E, tail).Result;
                if (reply is not { } rp || rp[0] != 0x0E)
                {
                    invalid++;
                    Say($"0x0E get_buffer @{off} -> {(reply is null ? "TIMEOUT" : "echo mismatch")}");
                    continue;
                }
                for (var i = 0; i < size; i++)
                {
                    bytes.Add(rp[4 + i]);
                }
            }
            var lastByte = bytes.Count > 0 ? bytes[^1] : -1;
            Say($"0x0E MACRO_GET_BUFFER -> {bytes.Count}/{macroSize} bytes read, {invalid} failed chunks; last byte (validity flag) = {lastByte} " +
                (lastByte == 0 ? "(0 = buffer VALID)" : "(non-zero = invalid/mid-write state)"));
            Say($"macro buffer head: {Hex(bytes.Take(24).ToArray())} (0x00 = macro terminator; ASCII after 0x01 header bytes = macro text)");
        }

        // ---- 0x14 encoder get: layer 0, encoder id 0, CW + CCW ----
        foreach (var cw in new byte[] { 0, 1 })
        {
            var tail = new byte[] { 0, 0, cw, 0, 0 };
            var reply = hid.RawTransactionAsync(0x14, tail).Result;
            // payload = [0x14, layer, id, cw, kc_hi, kc_lo].
            if (reply is { } rp && rp[0] == 0x14)
            {
                var kc = (rp[4] << 8) | rp[5];
                Say($"0x14 GET_ENCODER (layer 0, id 0, cw={cw}) -> 0x{kc:X4} {KeycodeName(kc)}");
            }
            else
            {
                Say($"0x14 GET_ENCODER (cw={cw}) -> {(reply is null ? "TIMEOUT" : $"echo {Hex(reply)} — encoder map likely absent in firmware")}");
            }
        }

        Say("probe end");
        File.WriteAllText(LogPath, outLog.ToString());
        Console.WriteLine($"probe written to {LogPath}");
        return 0;
    }

    /// <summary>
    /// `--restore-macros &lt;bundle.json&gt;`: writes the bundle's macro expressions
    /// back into the device buffer (0x0F through ViaKeymapService, which owns the
    /// buffer-validity convention) and verifies byte-exact with a 0x0E re-read.
    /// The Essential75 macro buffer is RAM-backed and resets whenever the board
    /// loses power (verified 2026-11-28: keymap intact — it matches defaults —
    /// while the macro buffer read back all-zero after the board was
    /// unplugged), so the saved layout bundle is the only persistent copy.
    /// </summary>
    public static int RunRestoreMacros(string bundlePath)
    {
        var outLog = new StringBuilder();
        void Say(string line)
        {
            var stamped = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
            outLog.AppendLine(stamped);
            Console.WriteLine(stamped);
        }

        string[] expressions;
        try
        {
            var json = File.ReadAllText(bundlePath);
            var doc = System.Text.Json.JsonDocument.Parse(json);
            expressions = doc.RootElement.GetProperty("macros")
                .EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FATAL: bundle unreadable: {ex.Message}");
            return 2;
        }

        using var hid = new ViaHidService();
        Say($"restore-macros start {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        hid.ConnectAsync().Wait(8000);
        if (!hid.IsConnected)
        {
            Say("FATAL: no raw-HID (0xFF60/0x61) device connected — plug the keyboard in.");
            File.WriteAllText(LogPath, outLog.ToString());
            return 2;
        }
        Say($"device: {hid.DeviceSummary}");

        var keymap = new ViaKeymapService(hid);
        var count = keymap.GetMacroCountAsync().Result;
        var size = keymap.GetMacroBufferSizeAsync().Result;
        Say($"0x0C count={count}, 0x0D size={size}");
        if (count <= 0 || size <= 0)
        {
            Say("FATAL: device reports no macro capacity");
            File.WriteAllText(LogPath, outLog.ToString());
            return 3;
        }

        // Pack: each macro's encoded bytes + 0x00 terminator (SplitMacros' inverse).
        var buffer = new List<byte>();
        var packed = 0;
        for (var i = 0; i < Math.Min(count, expressions.Length); i++)
        {
            if (string.IsNullOrWhiteSpace(expressions[i])) { continue; }
            var body = ViaMacroCodec.ExpressionToBytes(expressions[i]);
            if (packed + body.Count + 1 > size - 1)
            {
                Say($"macro {i + 1} does not fit; skipped");
                continue;
            }
            buffer.AddRange(body);
            buffer.Add(MacroEnd);
            packed += body.Count + 1;
        }
        while (buffer.Count < size)
        {
            buffer.Add(0x00);
        }
        buffer[size - 1] = 0x00; // validity flag: 0 = buffer valid
        Say($"packed {packed} bytes ({expressions.Count(e => !string.IsNullOrWhiteSpace(e))} macros) into {size}-byte buffer");

        if (!keymap.SetMacroBufferAsync(buffer, size).Result)
        {
            Say("FATAL: 0x0F write failed");
            File.WriteAllText(LogPath, outLog.ToString());
            return 4;
        }

        // Verify: byte-exact re-read.
        var reread = keymap.GetMacroBufferAsync(size).Result;
        if (reread is null)
        {
            Say("FATAL: verification read failed");
            File.WriteAllText(LogPath, outLog.ToString());
            return 5;
        }
        var same = reread.Count == buffer.Count && !reread.Select((b, i) => b != buffer[i]).Any(diff => diff);
        Say(same ? "verify: buffer byte-exact — restore OK" : "verify: MISMATCH after restore");
        var head = string.Join(' ', reread.Take(24).Select(b => $"{b:x2}"));
        Say($"buffer head: {head}");
        Say("restore-macros end");
        File.WriteAllText(LogPath, outLog.ToString());
        Console.WriteLine($"probe written to {LogPath}");
        return same ? 0 : 6;
    }

    private const byte MacroEnd = 0x00;

    private static int GetKeycode(ViaHidService hid, int layer, int row, int col, out bool ok)
    {
        // command_data = [layer, row, col]; the reply echoes them and appends the
        // 16-bit keycode big-endian: payload = [0x04, layer, row, col, kc_hi, kc_lo].
        var tail = new byte[] { (byte)layer, (byte)row, (byte)col, 0, 0 };
        var reply = hid.RawTransactionAsync(0x04, tail).Result;
        if (reply is { } rp && rp[0] == 0x04 && rp[1] == layer && rp[2] == row && rp[3] == col)
        {
            ok = true;
            return (rp[4] << 8) | rp[5];
        }
        ok = false;
        return -1;
    }

    /// <summary>Best-effort QMK keycode naming for the report (via.h ranges).</summary>
    private static string KeycodeName(int kc)
    {
        if (kc < 0) { return ""; }
        if (kc == 0x0000) { return " KC_NO"; }
        if (kc == 0x0001) { return " KC_TRNS"; }
        if (kc is >= 0x0004 and <= 0x001D) { return $" KC_{(char)('A' + kc - 0x0004)}"; }
        if (kc is >= 0x001E and <= 0x0027) { return $" KC_{kc - 0x001D}"; }     // digits 1..0
        if (kc is >= 0x003A and <= 0x0045) { return $" KC_F{kc - 0x0039}"; }    // F1..F12
        if (kc is >= 0x0100 and <= 0x1FFF) { return " QK_MODS"; }
        if (kc is >= 0x2000 and <= 0x3FFF) { return " QK_MOD_TAP"; }
        if (kc is >= 0x4000 and <= 0x4FFF) { return " QK_LAYER_TAP"; }
        if (kc is >= 0x5200 and <= 0x521F) { return $" QK_TO({kc & 0x1F})"; }
        if (kc is >= 0x5220 and <= 0x523F) { return $" QK_MOMENTARY({kc & 0x1F})"; }
        if (kc is >= 0x5240 and <= 0x525F) { return $" QK_DF({kc & 0x1F})"; }
        if (kc is >= 0x5260 and <= 0x527F) { return $" QK_TG({kc & 0x1F})"; }
        if (kc is >= 0x7700 and <= 0x777F) { return $" QK_MACRO({kc & 0x7F})"; }
        if (kc == 0x7C77) { return " FN_MO13"; }
        if (kc == 0x7C78) { return " FN_MO15"; }
        if (kc is >= 0x7E00 and <= 0x7EFF) { return " QK_KB"; }
        return "";
    }

    private static string Hex(byte[] data) =>
        string.Join(' ', data.Select(b => $"{b:x2}"));
}
