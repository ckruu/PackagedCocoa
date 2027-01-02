using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// Clevo HotKey filter wrapper (<c>kb.dll</c>, x64, 20 exports) — the exact
/// native contract stock CC40's Flexikey uses (spec-native.md §5, §7).
/// Both kb.dll and the HKFltrLib.dll it imports are shipped beside
/// PackagedCocoa.exe from ClevoKbGui/Assets/Flexikey; nothing is loaded from
/// the protected WindowsApps package folder at runtime.
///
/// All arrays passed to kb.dll are zero-initialised (unused hotkey / macro /
/// start / send slots must have VK_Key == 0), keyboard actions are registered
/// three times ([key] / [0xE077,key] / [0xE078,key]) and mouse actions once
/// with the single HKFLTRBTN_* button code.
/// </summary>
internal static class KbDll
{
    [StructLayout(LayoutKind.Sequential)]
    public struct ClevoKB
    {
        public int VK_Key;
        public int DownDelay;
        public int UpDelay;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClevoKeyEx
    {
        public int key;
        public int status;
        public int DelayTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyboardFilterLog
    {
        public short KeyCode;
        public short Reserved;
        public short MakeCount;
        public short BreakCount;
    }

    private const string Lib = "kb.dll";

    // Keyboard device
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int EnableFilter();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int DisableFilter();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ClearFilterMacro();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateMacroKeyEx([In] ClevoKB[] hotkey, [In] ClevoKeyEx[] macro);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateMacroKey([In] ClevoKB[] hotkey, [In] ClevoKB[] macro);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateStringKey([In] ClevoKB[] hotkey, [In] ClevoKB[] start, [In] byte[] utf16z, [In] ClevoKB[] end);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateFilterSysEvent([In] ClevoKB[] hotkey, int eventId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int RemoveMacroKey([In] ClevoKB[] hotkey);

    // Mouse device
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int EnableFilter_Mouse();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int DisableFilter_Mouse();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int ClearFilterMacro_Mouse();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateMacroKey_MouseEx(int button, [In] ClevoKeyEx[] macro);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateMacroKey_Mouse(int button, [In] ClevoKB[] macro);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateStringKey_Mouse(int button, [In] ClevoKB[] start, [In] byte[] utf16z, [In] ClevoKB[] end);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CreateFilterSysEvent_Mouse(int button, int eventId);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int RemoveMacroKey_Mouse(int button);

    // Statistics log (keyboard device only, as CC40 uses it)
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int StartFilterLog();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int StopFilterLog();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int CountFilterLog();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int GetFilterLog(int index, ref KeyboardFilterLog log);
}

/// <summary>
/// Direct <c>HKFltrLib.dll</c> access for the one thing kb.dll's wrapper cannot
/// express: replaying recorded mouse-button macros. kb.dll's
/// CreateMacroKey_MouseEx builds keyboard-key nodes only; the filter driver
/// also supports HKFLTRKEY_MOUSE nodes (type 1, AddKeyCode), which is what a
/// recorded mouse-click sequence needs. Everything else stays on kb.dll.
/// </summary>
internal static class HkFltrLib
{
    public const int DevKeyboard = 0;
    public const int DevMouse = 1;
    public const int KeyKeyboard = 0;
    public const int KeyMouse = 1;
    public const int KeyString = 2;
    public const int KeySysEvent = 3;

    private const string Lib = "HKFltrLib.dll";

    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr HKFltrLib_CreateKeyCollection();
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_DeleteKeyCollection(IntPtr collection);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_ClearKeyCollection(IntPtr collection);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_AddKeyCode(IntPtr collection, int keyType, ushort keyCode, uint makeDelayMs, uint breakDelayMs);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr HKFltrLib_OpenDevice(int deviceType);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_CloseDevice(IntPtr device);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_AddFilterMacro(IntPtr device, IntPtr hotKeyCollection, IntPtr macroKeyCollection);
    [DllImport(Lib, CallingConvention = CallingConvention.Cdecl)] public static extern int HKFltrLib_GetError();
}

/// <summary>
/// InsydeDCHU's AppSettings exports (read-only on the GUI side; writes normally
/// go through the elevated helper's InsydeDCHU wrapper). CC40 reads the
/// Flexikey enable bits with ReadAppSettings(1, 8, 1) [keyboard] and
/// ReadAppSettings(1, 9, 1) [mouse] and writes them with WriteAppSettings;
/// both functions are called with slack in the buffer because the vendor DLL
/// has a history of writing past the requested length (NOTES: oversized-buffer
/// trap).
/// </summary>
internal static class InsydeDchu
{
    private const string Lib = "InsydeDCHU.dll";

    [DllImport(Lib, CallingConvention = CallingConvention.StdCall, EntryPoint = "ReadAppSettings")]
    private static extern int ReadAppSettingsNative(int page, int offset, int length, [Out] byte[] buffer);

    [DllImport(Lib, CallingConvention = CallingConvention.StdCall, EntryPoint = "WriteAppSettings")]
    private static extern int WriteAppSettingsNative(int page, int offset, int length, [In] byte[] buffer);

    public const int FlexikeyKbPage = 1;
    public const int FlexikeyKbOffset = 8;
    public const int FlexikeyMouseOffset = 9;

    /// <summary>Reads one AppSettings byte; returns -1 when the DLL is unavailable or the read fails.</summary>
    public static int ReadByte(int page, int offset)
    {
        try
        {
            var buffer = new byte[8];
            var result = ReadAppSettingsNative(page, offset, 1, buffer);
            return result != 0 ? buffer[0] : -1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Direct write fallback (CC40's own path); the helper wrapper is preferred.</summary>
    public static bool WriteByte(int page, int offset, byte value)
    {
        try
        {
            var buffer = new byte[8];
            buffer[0] = value;
            return WriteAppSettingsNative(page, offset, 1, buffer) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static int ReadFlexikeyKb() => ReadByte(FlexikeyKbPage, FlexikeyKbOffset);
    public static int ReadFlexikeyMouse() => ReadByte(FlexikeyKbPage, FlexikeyMouseOffset);
}
