using System.Runtime.InteropServices;

namespace ClevoKbGui.Services;

/// <summary>
/// Win32 open/save dialogs. Windows.Storage.Pickers do not work in unpackaged
/// WinUI 3 apps without package identity, so we go through comdlg32.
///
/// NOTE (2026-11-14): this Insider build's broker-backed File dialogs crash the
/// process when shown through COM IFileDialog (observed: app dies between
/// Show() and return, no exception).
/// NOTE (2026-11-20): the "legacy" IFileSaveDialog coclass now AVs in
/// GetOptions on Insider 26340 (AccessViolationException, event-logged). Both
/// paths therefore go through the classic comdlg32 GetOpenFileNameW /
/// GetSaveFileNameW, which have no broker dependency.
/// </summary>
public static class FileDialogService
{
    public const string JsonFilter = "JSON layout (*.json)\0*.json\0All files (*.*)\0*.*\0\0";
    public const string XmlProfileFilter = "Flexikey profiles (*.xml)\0*.xml\0All files (*.*)\0*.*\0\0";

    public static string? SaveFile(nint ownerHwnd, string defaultName, string title = "Save layout", string defExt = "json", string filter = JsonFilter)
    {
        return OnStaThread(() => SaveFileCore(ownerHwnd, defaultName, title, defExt, filter));
    }

    public static string? OpenFile(nint ownerHwnd, string? title = null, string? filter = null)
    {
        return OnStaThread(() => OpenFileCore(ownerHwnd, title, filter ?? "All files (*.*)\0*.*\0\0"));
    }

    /// <summary>
    /// comdlg32 dialogs fail with CommDlgExtendedError=87 when called directly
    /// on the WinUI 3 XAML UI thread of this Insider build (verified: the same
    /// call from a plain STA process opens fine). Run them on a dedicated STA
    /// thread; the dialog pumps its own messages and the owner window is
    /// disabled for the duration, so this is safe to block on.
    /// </summary>
    private static T OnStaThread<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure is not null)
        {
            App.Log("FileDialog thread FAILED: " + failure.Message);
            return default!;
        }
        return result!;
    }

    private static string? SaveFileCore(nint ownerHwnd, string defaultName, string title, string defExt, string filterSpec)
    {
        try
        {
            var ofn = new OPENFILENAMEW
            {
                lStructSize = (uint)Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrTitle = title,
                lpstrDefExt = defExt,
                Flags = OFN.OFN_PATHMUSTEXIST | OFN.OFN_NOCHANGEDIR | OFN.OFN_OVERWRITEPROMPT,
            };

            var buffer = new char[1024];
            var initial = (defaultName ?? "") + "\0";
            // The filter must be a double-null-terminated list of pairs; marshalling
            // a managed string would truncate at the first embedded NUL.
            var filter = Marshal.StringToHGlobalUni(filterSpec);
            ofn.lpstrFile = Marshal.AllocHGlobal(buffer.Length * sizeof(char));
            try
            {
                ofn.lpstrFilter = filter;
                ofn.nMaxFile = (uint)buffer.Length;
                Marshal.Copy(initial.ToCharArray(), 0, ofn.lpstrFile, Math.Min(initial.Length, buffer.Length));

                if (!GetSaveFileNameW(ref ofn))
                {
                    App.Log($"FileDialog: GetSaveFileNameW cancelled/failed (CommDlgExtendedError={Marshal.GetLastWin32Error()})");
                    return null;
                }

                var managed = Marshal.PtrToStringUni(ofn.lpstrFile);
                App.Log($"FileDialog: GetSaveFileNameW returned '{managed}'");
                return string.IsNullOrWhiteSpace(managed) ? null : managed;
            }
            finally
            {
                Marshal.FreeHGlobal(ofn.lpstrFile);
                Marshal.FreeHGlobal(filter);
            }
        }
        catch (Exception ex)
        {
            App.Log("FileDialog GetSaveFileNameW FAILED: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Classic open dialog. Returns the chosen path or null. Never throws.
    /// </summary>
    private static string? OpenFileCore(nint ownerHwnd, string? title, string filterSpec)
    {
        try
        {
            var ofn = new OPENFILENAMEW
            {
                lStructSize = (uint)Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = ownerHwnd,
                lpstrTitle = title ?? "Open file",
                Flags = OFN.OFN_PATHMUSTEXIST | OFN.OFN_FILEMUSTEXIST | OFN.OFN_NOCHANGEDIR,
            };

            var buffer = new char[1024];
            // The filter must be a double-null-terminated list of pairs; marshalling
            // a managed string would truncate at the first embedded NUL.
            var spec = Marshal.StringToHGlobalUni(filterSpec);
            ofn.lpstrFile = Marshal.AllocHGlobal(buffer.Length * sizeof(char));
            try
            {
                ofn.lpstrFilter = spec;
                ofn.nMaxFile = (uint)buffer.Length;
                // The first buffer char holds the used length; an empty initial
                // name means "start blank".
                Marshal.Copy(buffer.AsSpan(0, 1).ToArray(), 0, ofn.lpstrFile, 1);

                if (!GetOpenFileNameW(ref ofn))
                {
                    App.Log($"FileDialog: GetOpenFileNameW cancelled/failed (CommDlgExtendedError={Marshal.GetLastWin32Error()})");
                    return null;
                }

                var managed = Marshal.PtrToStringUni(ofn.lpstrFile);
                App.Log($"FileDialog: GetOpenFileNameW returned '{managed}'");
                return string.IsNullOrWhiteSpace(managed) ? null : managed;
            }
            finally
            {
                Marshal.FreeHGlobal(ofn.lpstrFile);
                Marshal.FreeHGlobal(spec);
            }
        }
        catch (Exception ex)
        {
            App.Log("FileDialog GetOpenFileNameW FAILED: " + ex.Message);
            return null;
        }
    }

    [Flags]
    private enum OFN : uint
    {
        OFN_OVERWRITEPROMPT = 0x2,
        OFN_PATHMUSTEXIST = 0x800,
        OFN_FILEMUSTEXIST = 0x1000,
        OFN_NOCHANGEDIR = 0x8,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public uint lStructSize;
        public nint hwndOwner;
        public nint hInstance;
        public nint lpstrFilter; // manually allocated, double-null-terminated
        public string? lpstrCustomFilter;
        public uint nMaxCustFilter;
        public uint nFilterIndex;
        public nint lpstrFile;
        public uint nMaxFile;
        public string? lpstrFileTitle;
        public uint nMaxFileTitle;
        public string? lpstrInitialDir;
        public string? lpstrTitle;
        public OFN Flags;
        public ushort nFileOffset;
        public ushort nFileExtension;
        public string? lpstrDefExt;
        public nint lCustData;
        public nint lpfnHook;
        public string? lpTemplateName;
        public nint pvReserved;
        public uint dwReserved;
        public uint FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileNameW(ref OPENFILENAMEW lpofn);
}
