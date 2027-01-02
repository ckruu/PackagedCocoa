using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace ClevoKbGui.Services;

/// <summary>
/// Client for the helper's standalone Fn-event engine (spec-events.md §3.2 /
/// §5.2): connects to the named pipe \\.\pipe\ClevoKbFnEvents (message mode,
/// one event per line "&lt;tick&gt;\t&lt;value&gt;") with reconnect, falls
/// back to tailing %LocalAppData%\ClevoKb\fn-events.log while the pipe is
/// down, and exposes the engine state from fn-engine.ini
/// (Passive / Owned / Unavailable). Read-only: never touches the AcpiBridge
/// device, OutLog or any EC path.
/// </summary>
public sealed class FnEventClient : IDisposable
{
    public enum EngineState
    {
        Unknown,
        Passive,
        Owned,
        Unavailable,
    }

    private const string PipeName = "ClevoKbFnEvents";
    private const int LogPollMs = 100;
    private const int ConnectTimeoutMs = 150;

    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;
    private readonly object _gate = new();
    private EngineState _state = EngineState.Unknown;
    private DateTime _stateStamp = DateTime.MinValue;
    private long _stateLength = -1;
    private bool _stateLoaded;
    private volatile bool _disposed;

    /// <summary>Raised on the client thread for every event value (Arg001).</summary>
    public event Action<int>? EventReceived;

    /// <summary>Raised on the client thread when fn-engine.ini changes state.</summary>
    public event Action<EngineState>? StateChanged;

    public FnEventClient()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "FnEventClient" };
    }

    public EngineState State
    {
        get { lock (_gate) { return _state; } }
    }

    public void Start() => _thread.Start();

    /// <summary>Human-readable engine state for the Fn Key page caption.</summary>
    public static string Describe(EngineState state) => state switch
    {
        EngineState.Owned => "Owned (standalone)",
        EngineState.Passive => "Passive (stock stack)",
        EngineState.Unavailable => "Unavailable",
        _ => "Unknown (helper offline)",
    };

    /// <summary>Reads fn-engine.ini (the helper's engine state mirror).</summary>
    public static EngineState ReadStateFile()
    {
        try
        {
            var path = Path.Combine(StateStore.Directory, "fn-engine.ini");
            if (!File.Exists(path))
            {
                return EngineState.Unknown;
            }

            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (!line.StartsWith("State=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return line["State=".Length..].Trim() switch
                {
                    "Owned" => EngineState.Owned,
                    "Passive" => EngineState.Passive,
                    "Unavailable" => EngineState.Unavailable,
                    _ => EngineState.Unknown,
                };
            }
        }
        catch
        {
            // Transient read (file replaced): keep Unknown, retry next poll.
        }

        return EngineState.Unknown;
    }

    /// <summary>Re-reads fn-engine.ini when its stamp changed; returns the current state.</summary>
    public EngineState RefreshEngineState()
    {
        var path = Path.Combine(StateStore.Directory, "fn-engine.ini");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                if (_stateLoaded && _state != EngineState.Unknown)
                {
                    UpdateState(EngineState.Unknown, "fn-engine.ini missing");
                }

                return State;
            }

            if (_stateLoaded && info.LastWriteTimeUtc == _stateStamp && info.Length == _stateLength)
            {
                return State;
            }

            _stateStamp = info.LastWriteTimeUtc;
            _stateLength = info.Length;
            _stateLoaded = true;
            var parsed = ReadStateFile();
            UpdateState(parsed, "fn-engine.ini");
            return State;
        }
        catch
        {
            return State;
        }
    }

    /// <summary>Fresh state read for the dispatcher's Owned gate (stamp-cached).</summary>
    public EngineState RefreshStateNow() => RefreshEngineState();

    private void UpdateState(EngineState next, string source)
    {
        EngineState previous;
        lock (_gate)
        {
            previous = _state;
            _state = next;
        }

        if (previous != next)
        {
            App.Log($"fnevent: engine state {previous} -> {next} ({source})");
            try
            {
                StateChanged?.Invoke(next);
            }
            catch (Exception ex)
            {
                App.Log("fnevent: StateChanged handler error: " + ex.Message);
            }
        }
    }

    private void Loop()
    {
        long logOffset = -1;
        while (!_stop.IsCancellationRequested)
        {
            RefreshEngineState();
            NamedPipeClientStream? pipe = null;
            try
            {
                pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.In);
                pipe.Connect(ConnectTimeoutMs);
                App.Log($"fnevent: pipe connected (engine state={State})");
                logOffset = -1;
                ReadPipe(pipe);
                App.Log("fnevent: pipe disconnected");
            }
            catch (TimeoutException)
            {
                // Helper not serving the pipe yet: fall back to the log tail.
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                App.Log($"fnevent: pipe connect/read failed ({ex.GetType().Name}: {ex.Message})");
            }
            finally
            {
                try { pipe?.Dispose(); } catch { /* best effort */ }
            }

            if (_stop.IsCancellationRequested)
            {
                break;
            }

            RefreshEngineState();
            TailLogWindow(ref logOffset, 500);
        }
    }

    private void ReadPipe(NamedPipeClientStream pipe)
    {
        var buffer = new byte[256];
        var pending = new StringBuilder();
        while (!_stop.IsCancellationRequested)
        {
            var read = pipe.Read(buffer, 0, buffer.Length);
            if (read <= 0)
            {
                break;
            }

            pending.Append(Encoding.UTF8.GetString(buffer, 0, read));
            DrainLines(pending, "pipe");
        }
    }

    private void TailLogWindow(ref long offset, int durationMs)
    {
        var path = Path.Combine(StateStore.Directory, "fn-events.log");
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < durationMs && !_stop.IsCancellationRequested)
        {
            RefreshEngineState();
            try
            {
                if (File.Exists(path))
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    var length = fs.Length;
                    if (offset < 0)
                    {
                        // First fallback sample: start at EOF so old events are
                        // never replayed (the pipe owned everything before).
                        offset = length;
                    }
                    else if (length < offset)
                    {
                        // Rotated or truncated: read the new file from the start.
                        offset = 0;
                    }

                    if (length > offset)
                    {
                        fs.Seek(offset, SeekOrigin.Begin);
                        var buffer = new byte[length - offset];
                        var read = fs.Read(buffer, 0, buffer.Length);
                        if (read > 0)
                        {
                            offset += read;
                            var pending = new StringBuilder(Encoding.UTF8.GetString(buffer, 0, read));
                            DrainLines(pending, "log");
                        }
                    }
                }
            }
            catch (Exception ex) when (!_stop.IsCancellationRequested)
            {
                App.Log($"fnevent: log tail error ({ex.GetType().Name}: {ex.Message})");
            }

            _stop.Token.WaitHandle.WaitOne(LogPollMs);
        }
    }

    private void DrainLines(StringBuilder pending, string source)
    {
        while (true)
        {
            var text = pending.ToString();
            var nl = text.IndexOf('\n');
            if (nl < 0)
            {
                break;
            }

            var line = text[..nl];
            pending.Remove(0, nl + 1);
            ParseEventLine(line, source);
        }
    }

    private void ParseEventLine(string line, string source)
    {
        line = line.Trim();
        if (line.Length == 0)
        {
            return;
        }

        var tab = line.IndexOf('\t');
        if (tab <= 0)
        {
            return;
        }

        if (!int.TryParse(line[(tab + 1)..].Trim(), out var value))
        {
            return;
        }

        ProcessEvent(value, source);
    }

    private void ProcessEvent(int value, string source)
    {
        try
        {
            RefreshEngineState();
            App.Log($"fnevent: event value={value} code={value & 0xFF} source={source} state={State}");
            EventReceived?.Invoke(value);
        }
        catch (Exception ex)
        {
            App.Log("fnevent: EventReceived handler error: " + ex.Message);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stop.Cancel();
        try
        {
            if (_thread.IsAlive)
            {
                _thread.Join(400);
            }
        }
        catch
        {
            // Best effort only.
        }

        _stop.Dispose();
    }
}
