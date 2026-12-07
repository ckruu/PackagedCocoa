using System.Text;

namespace GpuWorker;

/// <summary>
/// GPU telemetry worker - the only process in the app that loads nvml.dll.
///
/// Why a separate process: nvml.dll faults (access violation reading a clock
/// table it has already released while its device record still says "built")
/// when the dGPU changes power state under an initialized NVML, and .NET
/// cannot catch that kind of fault. Here the fault only kills this process;
/// the GUI sees the exit, logs it and starts a new worker.
///
/// Protocol, one line per command over the parent's pipes:
///   startup : "hi|1|&lt;pid&gt;"
///   "s"     : "ok|name|coreMHz|memMHz|utilGpu|utilMem|tempC|junctionC|powerW|usedMb|totalMb"
///             (junctionC is empty when the GPU has no such sensor)
///          or "no|reason"                      - no sample, nothing is wrong with NVML
///          or "bad|call|CODE"                   - NVML reported the device unusable
///   "q"     : exit 0
///   "x"     : exit 0xC0000005 (test hook: simulates the library fault)
/// stdin closing (parent gone) also exits 0.
///
/// Exit code 3 after a "no|resetting" / "bad|..." response asks the GUI for a
/// new worker: a fresh process is the one reset NVML offers that runs none of
/// its own teardown code on the suspect state.
/// </summary>
internal static class Program
{
    /// <summary>Exit code asking the GUI for a fresh worker (fresh NVML state).</summary>
    internal const int ExitReset = 3;

    private static int Main()
    {
        // Raw streams with explicit encoding and flushing: nothing may sit in a
        // buffer while the GUI waits on its read timeout.
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var sampler = new GpuSampler();

        stdout.WriteLine($"hi|1|{Environment.ProcessId}");

        string? line;
        while ((line = stdin.ReadLine()) is not null)
        {
            switch (line.Trim())
            {
                case "s":
                    // Only a fault inside nvml.dll may end this loop (it does,
                    // by killing the process). A bug on the managed side is
                    // reported as a missed sample and the worker stays up.
                    var (response, reset) = SampleSafely(sampler);
                    stdout.WriteLine(response);
                    if (reset)
                    {
                        return ExitReset;
                    }

                    break;
                case "x":
                    return unchecked((int)0xC0000005);
                case "q":
                    return 0;
                case "":
                    break;
                default:
                    stdout.WriteLine("no|unknown-command");
                    break;
            }
        }

        return 0;
    }

    private static (string Response, bool Reset) SampleSafely(GpuSampler sampler)
    {
        try
        {
            return sampler.Sample();
        }
        catch (Exception ex)
        {
            var message = (ex.Message ?? ex.GetType().Name).Replace('\r', ' ').Replace('\n', ' ');
            return ($"no|worker-error|{ex.GetType().Name}: {message}", false);
        }
    }
}
