using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ClevoKbGui.Services;

/// <summary>
/// Typed VIA dynamic-keymap / macro / encoder commands over the raw-HID
/// transport, plus the macro byte codec. Reply layouts verified against
/// QMK quantum/via.c and live-probed (see Tools/via-research-report.md).
/// Macro byte format per the VIA app's macro-api.v11 (KeyActionPrefix 0x01,
/// actions Tap=1/Down=2/Up=3/Delay=4, '|' delay terminator, 0x00 macro
/// terminator, literal bytes = character stream).
/// </summary>
public sealed class ViaKeymapService(ViaHidService hid)
{
    private readonly ViaHidService _hid = hid;

    private const byte CmdGetKeycode = 0x04;
    private const byte CmdSetKeycode = 0x05;
    private const byte CmdMacroGetCount = 0x0C;
    private const byte CmdMacroGetBufferSize = 0x0D;
    private const byte CmdMacroGetBuffer = 0x0E;
    private const byte CmdMacroSetBuffer = 0x0F;
    private const byte CmdGetLayerCount = 0x11;
    private const byte CmdGetKeymapBuffer = 0x12;
    private const byte CmdSetKeymapBuffer = 0x13;
    private const byte CmdGetEncoder = 0x14;
    private const byte CmdSetEncoder = 0x15;

    private const int ChunkSize = 28; // via.c command_data capacity after the address bytes

    // ---------------------------------------------------------------- layers

    public async Task<int> GetLayerCountAsync()
    {
        var reply = await _hid.RawTransactionAsync(CmdGetLayerCount, [0, 0, 0]);
        return reply is { } r && r[0] == CmdGetLayerCount ? r[1] : -1;
    }

    // ---------------------------------------------------------------- keymap

    /// <summary>Reads one keycode. Returns -1 when the position didn't answer.</summary>
    public async Task<int> GetKeycodeAsync(int layer, int row, int col)
    {
        var reply = await _hid.RawTransactionAsync(CmdGetKeycode,
            [(byte)layer, (byte)row, (byte)col, 0, 0]);
        return reply is { } r && r[0] == CmdGetKeycode && r[1] == layer && r[2] == row && r[3] == col
            ? (r[4] << 8) | r[5]
            : -1;
    }

    public async Task<bool> SetKeycodeAsync(int layer, int row, int col, int keycode)
    {
        var reply = await _hid.RawTransactionAsync(CmdSetKeycode,
            [(byte)layer, (byte)row, (byte)col, (byte)(keycode >> 8), (byte)(keycode & 0xFF)]);
        return reply is not null && reply[0] == CmdSetKeycode;
    }

    /// <summary>
    /// Reads the whole keymap (all layers) as keycodes[layer][row*22+col] using
    /// the 0x12 chunked accessor (28 bytes = 14 keycodes per transfer).
    /// </summary>
    public async Task<int[][]> ReadKeymapAsync(int layerCount, int rows, int cols)
    {
        var total = layerCount * rows * cols * 2;
        var bytes = await ReadBufferAsync(CmdGetKeymapBuffer, total);
        var map = new int[layerCount][];
        for (var l = 0; l < layerCount; l++)
        {
            map[l] = new int[rows * cols];
            for (var i = 0; i < rows * cols; i++)
            {
                var o = (l * rows * cols + i) * 2;
                map[l][i] = o + 1 < bytes.Count ? (bytes[o] << 8) | bytes[o + 1] : -1;
            }
        }
        return map;
    }

    /// <summary>Writes the whole keymap back (same chunking as the read).</summary>
    public async Task<bool> WriteKeymapAsync(int layerCount, int rows, int cols, int[][] map)
    {
        var bytes = new List<byte>();
        for (var l = 0; l < layerCount; l++)
        {
            for (var i = 0; i < rows * cols; i++)
            {
                var kc = l < map.Length && i < map[l].Length ? map[l][i] : 0;
                bytes.Add((byte)(kc >> 8));
                bytes.Add((byte)(kc & 0xFF));
            }
        }
        await WriteBufferAsync(CmdSetKeymapBuffer, bytes);
        return true;
    }

    // ---------------------------------------------------------------- macros

    public async Task<int> GetMacroCountAsync()
    {
        var reply = await _hid.RawTransactionAsync(CmdMacroGetCount, [0, 0, 0]);
        return reply is { } r && r[0] == CmdMacroGetCount ? r[1] : -1;
    }

    public async Task<int> GetMacroBufferSizeAsync()
    {
        var reply = await _hid.RawTransactionAsync(CmdMacroGetBufferSize, [0, 0, 0]);
        return reply is { } r && r[0] == CmdMacroGetBufferSize ? (r[1] << 8) | r[2] : -1;
    }

    /// <summary>Reads the full macro buffer (0x0E chunked). Returns null on failure.</summary>
    public async Task<List<byte>?> GetMacroBufferAsync(int size)
    {
        var bytes = new List<byte>();
        for (var off = 0; off < size; off += ChunkSize - 4)
        {
            var take = Math.Min(ChunkSize - 4, size - off);
            var tail = new byte[] { (byte)(off >> 8), (byte)(off & 0xFF), (byte)take };
            var reply = await _hid.RawTransactionAsync(CmdMacroGetBuffer, tail);
            if (reply is not { } r || r[0] != CmdMacroGetBuffer)
            {
                return null;
            }
            for (var i = 0; i < take; i++)
            {
                bytes.Add(r[4 + i]);
            }
        }
        return bytes;
    }

    /// <summary>
    /// Writes the macro buffer honouring QMK's validity convention
    /// (dynamic_keymap.c:149): the LAST byte of the buffer must be non-zero
    /// while writing and 0 when the transfer completes.
    /// </summary>
    public async Task<bool> SetMacroBufferAsync(IReadOnlyList<byte> bytes, int totalSize)
    {
        // 1. mark the buffer invalid: last byte = 0xFF
        var lastOff = totalSize - 1;
        await _hid.RawTransactionAsync(CmdMacroSetBuffer,
            [0, (byte)lastOff, 1, 0xFF]);
        // 2. write all chunks (the incoming buffer's last byte must already be 0)
        await WriteBufferAsync(CmdMacroSetBuffer, bytes, totalSize);
        // 3. verify the last byte reads back 0
        var check = await ReadBufferAsync(CmdMacroGetBuffer, totalSize);
        return check.Count == totalSize && check[totalSize - 1] == 0;
    }

    // ---------------------------------------------------------------- encoder

    public async Task<int> GetEncoderAsync(int layer, int id, bool clockwise)
    {
        var reply = await _hid.RawTransactionAsync(CmdGetEncoder,
            [(byte)layer, (byte)id, clockwise ? (byte)1 : (byte)0, 0, 0]);
        return reply is { } r && r[0] == CmdGetEncoder ? (r[4] << 8) | r[5] : -1;
    }

    public async Task<bool> SetEncoderAsync(int layer, int id, bool clockwise, int keycode)
    {
        var reply = await _hid.RawTransactionAsync(CmdSetEncoder,
            [(byte)layer, (byte)id, clockwise ? (byte)1 : (byte)0,
             (byte)(keycode >> 8), (byte)(keycode & 0xFF)]);
        return reply is not null && reply[0] == CmdSetEncoder;
    }

    // ---------------------------------------------------------------- buffer io

    private async Task<List<byte>> ReadBufferAsync(byte cmd, int total)
    {
        var bytes = new List<byte>();
        for (var off = 0; off < total; off += ChunkSize - 4)
        {
            var take = Math.Min(ChunkSize - 4, total - off);
            var tail = new byte[] { (byte)(off >> 8), (byte)(off & 0xFF), (byte)take };
            var reply = await _hid.RawTransactionAsync(cmd, tail);
            if (reply is { } r && r[0] == cmd)
            {
                for (var i = 0; i < take; i++)
                {
                    bytes.Add(r[4 + i]);
                }
            }
        }
        return bytes;
    }

    private async Task WriteBufferAsync(byte cmd, IReadOnlyList<byte> bytes, int? totalSize = null)
    {
        var size = totalSize ?? bytes.Count;
        for (var off = 0; off < size; off += ChunkSize - 4)
        {
            var take = Math.Min(ChunkSize - 4, size - off);
            var tail = new List<byte> { (byte)(off >> 8), (byte)(off & 0xFF), (byte)take };
            for (var i = 0; i < take; i++)
            {
                tail.Add(off + i < bytes.Count ? bytes[off + i] : (byte)0);
            }
            await _hid.RawTransactionAsync(cmd, tail.ToArray());
        }
    }
}

/// <summary>
/// VIA macro expression codec (the-via/app macro-api.v11 semantics): buffer
/// bytes ⇄ the {+KC_X}/{-KC_X}/{KC_X}/{delay}/{chord} text format with
/// character streams. Also loads the keycode name⇄byte dataset.
/// </summary>
public static class ViaMacroCodec
{
    private static Dictionary<string, int>? _nameToByte;
    private static Dictionary<int, string>? _byteToName;
    private static List<(int Value, string Code, string Label, string Category)>? _entries;

    public static (Dictionary<string, int> nameToByte, Dictionary<int, string> byteToName) LoadKeycodes(string path)
    {
        var n2b = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var b2n = new Dictionary<int, string>();
        _entries = new List<(int Value, string Code, string Label, string Category)>();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var k in doc.RootElement.GetProperty("keycodes").EnumerateArray())
        {
            var code = k.GetProperty("code").GetString()!;
            var value = k.GetProperty("value").GetInt32();
            var label = k.TryGetProperty("label", out var lb) ? lb.GetString() ?? code : code;
            var cat = k.TryGetProperty("category", out var ct) ? ct.GetString() ?? "Basic" : "Basic";
            _entries.Add((value, code, label, cat));
            if (!n2b.TryAdd(code, value))
            {
                continue;
            }
            b2n.TryAdd(value, code);
        }
        _nameToByte = n2b;
        _byteToName = b2n;
        return (n2b, b2n);
    }

    /// <summary>The loaded dataset entries (Value, Code, Label, Category).</summary>
    public static IReadOnlyList<(int Value, string Code, string Label, string Category)> Keycodes
    {
        get
        {
            EnsureKeycodes();
            return _entries!;
        }
    }

    /// <summary>Short keycap label for a keycode value ("A", "VOLU", "GESC", "Any"...).</summary>
    public static string ShortLabel(int value)
    {
        EnsureKeycodes();
        if (_byteToName!.TryGetValue(value, out var name))
        {
            var shorted = ShortName(name);
            return shorted;
        }
        return "0x" + value.ToString("X4");
    }

    /// <summary>Short keycap label for a keycode NAME (e.g. "KC_LGUI" -> "LGUI").</summary>
    public static string ShortLabel(string code)
    {
        return ShortName(code.StartsWith("KC_") ? code : "KC_" + code);
    }

    /// <summary>Reverse lookup: a ShortLabel/display name back to its code name.</summary>
    public static string? NameForLabel(string label)
    {
        EnsureKeycodes();
        var l = label.Trim().Replace(" ", "_");
        if (_nameToByte!.TryGetValue(l, out var v) && _byteToName!.TryGetValue(v, out var code))
        {
            return code;
        }
        // also accept the raw code name itself
        if (_nameToByte.ContainsKey(label))
        {
            return label;
        }
        return null;
    }

    public static IReadOnlyList<(int Value, string Code, string Label, string Category)> AllKeycodes() => Keycodes;

    private static string ShortName(string code)
    {
        var n = code.StartsWith("KC_") ? code[3..] : code;
        return n.Replace("_", "");
    }

    private static void EnsureKeycodes()
    {
        if (_nameToByte is null)
        {
            LoadKeycodes(Path.Combine(AppContext.BaseDirectory, "Assets", "via-keycodes.json"));
        }
    }

    public static string? NameForByte(int value)
    {
        EnsureKeycodes();
        return _byteToName!.TryGetValue(value, out var n) ? n : null;
    }

    public static int? ByteForName(string name)
    {
        EnsureKeycodes();
        return _nameToByte!.TryGetValue(name, out var v) ? v : null;
    }

    private const byte KeyActionPrefix = 0x01;
    private const byte ActionTap = 0x01;
    private const byte ActionDown = 0x02;
    private const byte ActionUp = 0x03;
    private const byte ActionDelay = 0x04;
    private const byte DelayTerminator = 0x7C; // '|'
    private const byte MacroTerminator = 0x00;

    /// <summary>Splits the raw buffer into per-macro byte sequences (0x00 terminated).</summary>
    public static List<byte[]> SplitMacros(IReadOnlyList<byte> buffer)
    {
        var macros = new List<byte[]>();
        var current = new List<byte>();
        foreach (var b in buffer)
        {
            if (b == MacroTerminator)
            {
                macros.Add(current.ToArray());
                current = new List<byte>();
            }
            else
            {
                current.Add(b);
            }
        }
        return macros;
    }

    /// <summary>Decodes one macro's bytes into the VIA expression text.</summary>
    public static string BytesToExpression(IReadOnlyList<byte> macro)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < macro.Count)
        {
            var b = macro[i];
            if (b == KeyActionPrefix && i + 1 < macro.Count)
            {
                var action = macro[i + 1];
                i += 2;
                switch (action)
                {
                    case ActionTap:
                        if (i < macro.Count)
                        {
                            sb.Append('{').Append(NameForByte(macro[i]) ?? "KC_NO").Append('}');
                            i++;
                        }
                        break;
                    case ActionDown:
                        if (i < macro.Count)
                        {
                            sb.Append("{+").Append(NameForByte(macro[i]) ?? "KC_NO").Append('}');
                            i++;
                        }
                        break;
                    case ActionUp:
                        if (i < macro.Count)
                        {
                            sb.Append("{-").Append(NameForByte(macro[i]) ?? "KC_NO").Append('}');
                            i++;
                        }
                        break;
                    case ActionDelay:
                    {
                        var digits = new StringBuilder();
                        while (i < macro.Count && macro[i] != DelayTerminator)
                        {
                            digits.Append((char)macro[i]);
                            i++;
                        }
                        if (i < macro.Count)
                        {
                            i++; // consume '|'
                        }
                        sb.Append('{').Append(digits).Append('}');
                        break;
                    }
                    default:
                        i = macro.Count; // unknown action: bail out of this macro
                        break;
                }
            }
            else
            {
                // Literal character (character stream); escape braces.
                if (b == (byte)'{')
                {
                    sb.Append('\\');
                }
                sb.Append((char)b);
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>Encodes the VIA expression text into macro bytes (0x00 terminated).</summary>
    public static List<byte> ExpressionToBytes(string expression)
    {
        EnsureKeycodes();
        var bytes = new List<byte>();
        foreach (var part in SplitExpression(expression))
        {
            if (part.StartsWith('{') && part.EndsWith('}') && !part.StartsWith("\\{"))
            {
                var inner = part[1..^1];
                if (inner.Length == 0)
                {
                    // literal {} — emit the characters
                    EmitChars(bytes, part);
                    continue;
                }
                if (inner.Length > 0 && inner.All(char.IsDigit))
                {
                    // delay: {N}
                    bytes.Add(KeyActionPrefix);
                    bytes.Add(ActionDelay);
                    foreach (var c in inner)
                    {
                        bytes.Add((byte)c);
                    }
                    bytes.Add(DelayTerminator);
                    continue;
                }
                var isDown = inner.StartsWith('+');
                var isUp = inner.StartsWith('-');
                var names = inner.TrimStart('+', '-').Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (names.Length == 0)
                {
                    continue;
                }
                if (isDown || isUp)
                {
                    // single-key down/up
                    var action = isDown ? ActionDown : ActionUp;
                    if (ByteForName(names[0].ToUpperInvariant()) is { } b)
                    {
                        bytes.Add(KeyActionPrefix);
                        bytes.Add(action);
                        bytes.Add((byte)b);
                    }
                }
                else if (names.Length == 1)
                {
                    // single tap
                    if (ByteForName(names[0].ToUpperInvariant()) is { } b)
                    {
                        bytes.Add(KeyActionPrefix);
                        bytes.Add(ActionTap);
                        bytes.Add((byte)b);
                    }
                }
                else
                {
                    // chord: all downs then reversed ups
                    foreach (var n in names)
                    {
                        if (ByteForName(n.ToUpperInvariant()) is { } b)
                        {
                            bytes.Add(KeyActionPrefix);
                            bytes.Add(ActionDown);
                            bytes.Add((byte)b);
                        }
                    }
                    foreach (var n in names.Reverse())
                    {
                        if (ByteForName(n.ToUpperInvariant()) is { } b)
                        {
                            bytes.Add(KeyActionPrefix);
                            bytes.Add(ActionUp);
                            bytes.Add((byte)b);
                        }
                    }
                }
            }
            else
            {
                EmitChars(bytes, part.StartsWith('\\') ? part[1..] : part);
            }
        }
        bytes.Add(MacroTerminator);
        return bytes;

        static void EmitChars(List<byte> bytes, string text)
        {
            var unescaped = text.Replace("\\{", "{");
            foreach (var c in unescaped)
            {
                bytes.Add((byte)c);
            }
        }

        static IEnumerable<string> SplitExpression(string text)
        {
            var parts = new List<string>();
            var current = new StringBuilder();
            var inBraces = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\\' && i + 1 < text.Length && text[i + 1] == '{')
                {
                    current.Append('\\').Append('{');
                    i++;
                    continue;
                }
                if (c == '{')
                {
                    if (current.Length > 0)
                    {
                        parts.Add(current.ToString());
                        current.Clear();
                    }
                    inBraces = true;
                    current.Append(c);
                    continue;
                }
                if (c == '}' && inBraces)
                {
                    current.Append(c);
                    parts.Add(current.ToString());
                    current.Clear();
                    inBraces = false;
                    continue;
                }
                current.Append(c);
            }
            if (current.Length > 0)
            {
                parts.Add(current.ToString());
            }
            return parts;
        }
    }
}
