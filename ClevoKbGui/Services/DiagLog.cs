namespace ClevoKbGui.Services;

/// <summary>Append-only diagnostics file for telemetry services (gui-diag.log).</summary>
public static class DiagLog
{
    private static readonly object _lock = new();
    private static int _count;

    public static void Write(string message)
    {
        try
        {
            if (Interlocked.Increment(ref _count) > 200)
            {
                return; // cap the file during a session
            }

            var path = Path.Combine(StateStore.Directory, "gui-diag.log");
            lock (_lock)
            {
                File.AppendAllText(path, $"[{DateTime.Now:HH:mm:ss}] {message}\r\n");
            }
        }
        catch
        {
            // Diagnostics must never throw.
        }
    }
}
