using System.Runtime.InteropServices;

namespace ClevoKbGui.Services
{
    /// <summary>
    /// "Is a full-screen app running?" answered by the Shell itself. Windows
    /// tracks this for its own notifications: it reports a running D3D
    /// full-screen application or presentation mode (slide shows). No
    /// window-rectangle heuristics are involved. Whether a borderless
    /// windowed game is reported is up to the Shell (not verified here).
    /// </summary>
    internal static class FullscreenGate
    {
        private enum UserNotificationState
        {
            NotPresent = 1,
            Busy = 2,
            RunningD3dFullScreen = 3,
            PresentationMode = 4,
            AcceptsNotifications = 5,
            QuietTime = 6,
            App = 7,
        }

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out UserNotificationState state);

        /// <summary>True while a full-screen game or a presentation runs.</summary>
        public static bool IsFullscreenAppRunning() => Read(out _);

        /// <summary>The Shell's answer as text, for the log.</summary>
        public static string Describe()
        {
            Read(out var state);
            return state?.ToString() ?? "query failed";
        }

        private static bool Read(out UserNotificationState? state)
        {
            try
            {
                int hr = SHQueryUserNotificationState(out var value);
                state = hr == 0 ? value : null;
                return hr == 0 && value is UserNotificationState.RunningD3dFullScreen or UserNotificationState.PresentationMode;
            }
            catch
            {
                state = null;
                return false;
            }
        }
    }
}
