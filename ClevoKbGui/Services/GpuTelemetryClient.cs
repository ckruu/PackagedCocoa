using System.Diagnostics;
using System.Globalization;

namespace ClevoKbGui.Services;

/// <summary>
/// Live GPU telemetry through the GpuWorker child process (protocol:
/// Test\Build\GpuWorker\Program.cs).
///
/// nvml.dll faults when the dGPU changes power state under an initialized
/// library, and .NET cannot catch that fault - so the library must never load
/// into this process. The worker's process handle is the crash boundary: when
/// it dies (fault, hang, anything but an asked-for exit) the exit is logged,
/// telemetry reads as unavailable, and a new worker is started with backoff.
///
/// Nothing here blocks or throws on the UI thread: RequestSample() only raises
/// a flag, Sample() only reads the last answer and expires it.
/// </summary>
public sealed class GpuTelemetryClient : IDisposable
{
    public sealed record GpuSample(
        string Name,
        double CoreClockMhz,
        double MemClockMhz,
        int UtilGpu,
        int UtilMem,
        double TempC,
        double? JunctionC,
        double PowerW,
        ulong MemUsedMb,
        ulong MemTotalMb);

    private sealed record Answer(GpuSample Sample, DateTime TakenUtc);

    private sealed record ExitInfo(int Code, DateTime AtUtc);

    /// <summary>One worker process plus what it said: nothing of it outlives it.</summary>
    private sealed class Worker(Process process)
    {
        // Captured once the process has started: the Process object is off
        // limits after it has exited, the id is not.
        public int Pid { get; set; }

        public Process Process { get; } = process;

        // Set when the supervisor itself is ending this worker: the reason is
        // already logged, so the exit is not reported again as a crash.
        public volatile bool TerminatedHere;

        // Its last protocol lines, time-stamped: the sequence leading up to a fault.
        public Queue<string> Recent { get; } = new();

        // Written (under the worker's lock) as the LAST step of handling an exit,
        // after the exit code has been read and logged. Null until then.
        public ExitInfo? Exit { get; set; }
    }

    private const int ProtocolVersion = 1;

    /// <summary>Worker exit code asking for a fresh worker (fresh NVML state).</summary>
    private const int WorkerResetExitCode = 3;

    private const int RememberedResponses = 6;

    private static readonly string WorkerExe = Path.Combine(AppContext.BaseDirectory, "GpuWorker", "GpuWorker.exe");

    /// <summary>Telemetry older than this is shown as unavailable, never frozen.</summary>
    private static readonly TimeSpan AnswerLifetime = TimeSpan.FromSeconds(3.5);

    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RestartBaseDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan RestartMaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A worker that served at least this long was not in a start-up crash
    /// loop, so the next one starts from the shortest delay again. The known
    /// NVML fault kills 42-67 s after start: with a longer threshold every one
    /// of those would wait out the accumulated backoff. Churn stays bounded
    /// either way, because a restart can never come sooner than this.
    /// </summary>
    private static readonly TimeSpan StableUptime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan MissingWorkerRetry = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly ManualResetEventSlim _exited = new(false);
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly WaitHandle[] _waitOn;

    private Thread? _thread;
    private bool _stopping;
    private int _requestPending;

    // Last answer. Null the moment the worker is gone, so a dead GPU can never
    // leave a frozen number on screen.
    private volatile Answer? _answer;

    public GpuTelemetryClient()
    {
        _waitOn = new WaitHandle[] { _wake.WaitHandle, _exited.WaitHandle, _stop.WaitHandle };
    }

    /// <summary>The last sample, or null when none is fresh (not polling, worker starting or down).</summary>
    public GpuSample? Sample(DateTime utcNow)
    {
        var answer = _answer;
        return answer is not null && utcNow - answer.TakenUtc <= AnswerLifetime ? answer.Sample : null;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            _thread = new Thread(Run) { IsBackground = true, Name = "GpuTelemetry" };
            _thread.Start();
        }
    }

    /// <summary>Asks the worker for one sample. Never blocks; at most one request is queued.</summary>
    public void RequestSample()
    {
        if (_stopping)
        {
            return;
        }

        Interlocked.Exchange(ref _requestPending, 1);
        _wake.Set();
    }

    public void Dispose()
    {
        Thread? thread;
        lock (_gate)
        {
            if (_stopping)
            {
                return;
            }

            _stopping = true;
            thread = _thread;
        }

        _stop.Set();
        thread?.Join(TimeSpan.FromSeconds(3));

        // The wait handles are deliberately left alone: the worker's exit event
        // can still be delivered on a thread-pool thread after the supervisor
        // has ended, and a disposed handle would turn that into an unhandled
        // exception in the app. They are three kernel objects, held for the
        // life of the app.
    }

    // ------------------------------------------------------------------ supervisor thread

    private void Run()
    {
        var restartDelay = TimeSpan.Zero;
        var missingLogs = 0;
        Worker? worker = null;
        var spawnedAtUtc = DateTime.UtcNow;
        var reportedReady = false;

        try
        {
            while (!_stopping)
            {
                if (worker is null)
                {
                    // Backoff before a (re)start. A request arriving meanwhile
                    // keeps its flag and is served once the worker is up.
                    if (restartDelay > TimeSpan.Zero && _stop.Wait(restartDelay))
                    {
                        break;
                    }

                    var (spawned, missing) = Spawn(ref missingLogs);
                    spawnedAtUtc = DateTime.UtcNow;
                    reportedReady = false;
                    if (spawned is null)
                    {
                        if (missing)
                        {
                            // Nothing to run: look again later, without churn.
                            if (_stop.Wait(MissingWorkerRetry))
                            {
                                break;
                            }
                        }
                        else
                        {
                            // Died (or hung) while starting: a crash like any other.
                            restartDelay = NextDelay(restartDelay);
                        }

                        continue;
                    }

                    worker = spawned;
                }

                if (Interlocked.Exchange(ref _requestPending, 0) == 1)
                {
                    var line = Ask(worker, "s");
                    var sample = ParseOk(line);
                    _answer = sample is null ? null : new Answer(sample, DateTime.UtcNow);
                    Remember(worker, line ?? "<no answer>");
                    if (line is not null && line.StartsWith("bad|", StringComparison.Ordinal))
                    {
                        App.Log("gpu worker reported a broken NVML state: " + line);
                    }
                    else if (sample is not null && !reportedReady)
                    {
                        reportedReady = true;
                        App.Log($"gpu telemetry: worker pid={worker.Pid} serving samples");
                    }
                }

                if (worker.TerminatedHere)
                {
                    // The supervisor ended it above (unresponsive): back off like a crash.
                    restartDelay = NextDelay(restartDelay);
                    worker = null;
                    continue;
                }

                // The exit event is the normal route; the direct check covers a
                // death noticed here before the event has been delivered.
                if (worker.Exit is null && worker.Process.HasExited)
                {
                    HandleExit(worker);
                }

                if (worker.Exit is not null)
                {
                    // A worker that stayed up for a while is not in a crash
                    // loop: the next one starts from the shortest delay.
                    var uptime = worker.Exit.AtUtc - spawnedAtUtc;
                    restartDelay = uptime >= StableUptime ? RestartBaseDelay : NextDelay(restartDelay);
                    worker.Process.Dispose();
                    worker = null;
                    continue;
                }

                _exited.Reset();
                _wake.Reset();
                if (Volatile.Read(ref _requestPending) != 1 && worker.Exit is null)
                {
                    WaitHandle.WaitAny(_waitOn, 500);
                }
            }
        }
        catch (Exception ex)
        {
            // The supervisor itself must never take the app down.
            App.Log("gpu telemetry supervisor stopped: " + ex.Message);
        }
        finally
        {
            _answer = null;
            if (worker is not null)
            {
                try
                {
                    // "q" is the polite path; closing our end of the pipe makes
                    // the worker exit on EOF even if that write is lost.
                    worker.Process.StandardInput.WriteLine("q");
                    worker.Process.StandardInput.Close();
                    if (!worker.Process.WaitForExit(1500))
                    {
                        worker.Process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception)
                {
                    // Already gone.
                }

                worker.Process.Dispose();
            }
        }
    }

    /// <summary>Starts a worker and waits for its handshake line.</summary>
    /// <returns>The worker, or null with <c>missing</c> true when there is nothing to run.</returns>
    private (Worker? Spawned, bool Missing) Spawn(ref int missingLogs)
    {
        if (!File.Exists(WorkerExe))
        {
            if (missingLogs++ == 0)
            {
                App.Log("gpu worker not found (" + WorkerExe + ") - GPU telemetry unavailable");
            }

            return (null, true);
        }

        Worker? worker = null;
        try
        {
            var started = new Worker(new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = WorkerExe,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                },
            });

            // The exit event's handler closes over this worker: from here on
            // 'worker' is only used to dispose a process that failed to start.
            worker = started;
            started.Process.Start();
            started.Pid = started.Process.Id;

            // The process-exit event is the crash boundary: it fires for every
            // exit (fault, hang-kill, reset) on whatever thread, and it is what
            // makes the last answer disappear immediately.
            started.Process.EnableRaisingEvents = true;
            started.Process.Exited += (_, _) => HandleExit(started);

            var hello = ReadLine(started.Process);
            if (hello is null || !hello.StartsWith("hi|" + ProtocolVersion + "|", StringComparison.Ordinal))
            {
                if (started.Process.HasExited)
                {
                    // Died before (or while) saying hello: a crash like any
                    // other, with its code - not a protocol problem.
                    HandleExit(started);
                    started.Process.Dispose();
                    return (null, false);
                }

                Terminate(started, "gpu worker handshake failed (" + (hello ?? "no answer") + ", protocol " + ProtocolVersion + " expected)");
                return (null, false);
            }

            missingLogs = 0;
            Remember(started, hello);
            return (started, false);
        }
        catch (Exception ex)
        {
            App.Log("gpu worker failed to start: " + ex.Message);
            worker?.Process.Dispose();
            return (null, false);
        }
    }

    /// <summary>
    /// Records and logs one worker's exit. Called from the exit event and (as a
    /// fallback) from the supervisor thread; the worker's lock makes it run
    /// once, and the exit code is read while that lock is held - before anyone
    /// may dispose the process handle.
    /// </summary>
    private void HandleExit(Worker worker)
    {
        lock (worker)
        {
            if (worker.Exit is not null)
            {
                return;
            }

            _answer = null;

            var code = -1;
            try
            {
                // A worker that died at once can exit before Spawn() returns:
                // the id is read here too, so the log line never shows 0.
                worker.Pid = worker.Process.Id;
                code = worker.Process.ExitCode;
            }
            catch (Exception)
            {
                // Handle already gone (the supervisor terminated it): the reason was logged.
            }

            worker.Exit = new ExitInfo(code, DateTime.UtcNow);
            LogExit(worker, code);
        }

        _exited.Set();
    }

    private void LogExit(Worker worker, int code)
    {
        // One line per exit, carrying what THIS worker said before it.
        try
        {
            if (_stopping || worker.TerminatedHere)
            {
                // Asked for (shutdown) or already explained (unresponsive, bad handshake).
                return;
            }

            string recent;
            lock (worker.Recent)
            {
                recent = string.Join(" ; ", worker.Recent);
            }

            var kind = code == WorkerResetExitCode
                ? "asked for a fresh NVML state"
                : code == 0
                    ? "closed"
                    : "CRASHED";
            App.Log($"gpu worker {kind}: code=0x{unchecked((uint)code):X8} pid={worker.Pid} last responses: {recent}");
        }
        catch (Exception)
        {
            // Logging must never throw.
        }
    }

    /// <summary>Ends a worker that is not coming back (hung, or never said hello).</summary>
    private void Terminate(Worker worker, string reason)
    {
        App.Log(reason + " - pid=" + worker.Pid + " - terminating it");
        worker.TerminatedHere = true;
        try { worker.Process.Kill(entireProcessTree: true); } catch { }
        worker.Process.Dispose();
    }

    private static TimeSpan NextDelay(TimeSpan current) =>
        current >= RestartMaxDelay
            ? RestartMaxDelay
            : current == TimeSpan.Zero ? RestartBaseDelay : TimeSpan.FromTicks(Math.Min(current.Ticks * 2, RestartMaxDelay.Ticks));

    private static void Remember(Worker worker, string line)
    {
        lock (worker.Recent)
        {
            worker.Recent.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff ") + line);
            while (worker.Recent.Count > RememberedResponses)
            {
                worker.Recent.Dequeue();
            }
        }
    }

    private string? Ask(Worker worker, string command)
    {
        try
        {
            worker.Process.StandardInput.WriteLine(command);
            worker.Process.StandardInput.Flush();
            var line = ReadLine(worker.Process);
            if (line is null && worker.Exit is null && !worker.Process.HasExited)
            {
                // A call into nvml.dll can hang on a sleeping GPU. The worker
                // is not coming back: treat it exactly like a crash.
                Terminate(worker, $"gpu worker unresponsive for {ResponseTimeout.TotalSeconds:0}s");
            }

            return line;
        }
        catch (Exception)
        {
            // Broken pipe: the worker died mid-request; its exit event handles that.
            return null;
        }
    }

    /// <summary>One protocol line, or null on timeout / closed pipe / blank.</summary>
    private static string? ReadLine(Process process)
    {
        var read = process.StandardOutput.ReadLineAsync();
        if (!read.Wait(ResponseTimeout))
        {
            return null;
        }

        var line = read.Result;
        return string.IsNullOrWhiteSpace(line) ? null : line.Trim();
    }

    internal static GpuSample? ParseOk(string? line)
    {
        if (line is null || !line.StartsWith("ok|", StringComparison.Ordinal))
        {
            return null;
        }

        // ok | name | core | mem | utilGpu | utilMem | temp | junction | power | used | total
        var f = line.Split('|');
        if (f.Length < 11
            || !Num(f[2], out var core) || !Num(f[3], out var mem)
            || !Num(f[4], out var utilGpu) || !Num(f[5], out var utilMem)
            || !Num(f[6], out var temp) || !Num(f[8], out var power)
            || !Num(f[9], out var usedMb) || !Num(f[10], out var totalMb))
        {
            return null;
        }

        return new GpuSample(
            f[1],
            core,
            mem,
            (int)utilGpu,
            (int)utilMem,
            temp,
            Num(f[7], out var junction) ? junction : null,
            power,
            (ulong)usedMb,
            (ulong)totalMb);
    }

    private static bool Num(string field, out double value) =>
        double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
