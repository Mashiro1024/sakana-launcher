using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Sakana.Domain;

namespace Sakana.Minecraft;

internal static class ForgeFamilyInstallerProcess
{
    private const int TailLength = 4000;
    private const int MaximumLineLength = 16 * 1024;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan OverallLimit = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ActiveCpuThreshold = TimeSpan.FromMilliseconds(250);

    internal static async Task<(int ExitCode, string Details)> RunAsync(
        ProcessStartInfo startInfo, Action<string>? reportLine, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var job = OperatingSystem.IsWindows() ? WindowsInstallerJob.Create() : null;
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Could not start the loader installer.");
        }

        if (job is not null && !WindowsInstallerJob.AssignProcessToJobObject(job, process.SafeHandle))
        {
            var error = Marshal.GetLastWin32Error();
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                throw new Win32Exception(error, "Could not track the loader installer process for recovery.");
            }
        }

        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // The installer can finish before its priority is set.
        }

        var started = Stopwatch.GetTimestamp();
        var lastActivity = started;
        var cpuTime = ReadCpuTime(process);
        var tail = new StringBuilder(TailLength);
        using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var output = Task.WhenAll(
            ReadOutputAsync(process.StandardOutput, stopReading.Token),
            ReadOutputAsync(process.StandardError, stopReading.Token));
        var exit = process.WaitForExitAsync();
        string? timeoutMessage = null;

        try
        {
            while (await Task.WhenAny(exit, Task.Delay(CheckInterval, cancellationToken)) != exit)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(started, now) >= OverallLimit)
                {
                    timeoutMessage = "The loader installer exceeded the 30-minute limit.";
                    break;
                }

                var sampledCpu = ReadCpuTime(process);
                // Patching can be CPU-heavy without producing a progress line.
                if (sampledCpu - cpuTime >= ActiveCpuThreshold)
                {
                    Interlocked.Exchange(ref lastActivity, now);
                }

                cpuTime = sampledCpu;
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastActivity)) >= IdleLimit)
                {
                    timeoutMessage = "The loader installer made no progress for 90 seconds.";
                    break;
                }
            }
        }
        finally
        {
            if (!exit.IsCompleted)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // The process exited before it could be killed.
                }

                try
                {
                    await exit.WaitAsync(ShutdownLimit);
                }
                catch (TimeoutException)
                {
                    AddToTail("The loader installer did not exit within the shutdown period.");
                }
            }

            try
            {
                await output.WaitAsync(ShutdownLimit);
            }
            catch (TimeoutException)
            {
                // Inherited pipe handles can outlive the installer.
                stopReading.Cancel();
                _ = output.ContinueWith(
                    task => { _ = task.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (stopReading.IsCancellationRequested)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (timeoutMessage is not null)
        {
            AddToTail(timeoutMessage);
        }
        else
        {
            await exit;
        }

        lock (tail)
        {
            return (timeoutMessage is null ? process.ExitCode : -1, tail.ToString());
        }

        async Task ReadOutputAsync(StreamReader reader, CancellationToken token)
        {
            var buffer = new char[1024];
            var line = new StringBuilder();
            var discardLine = false;
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
            {
                Interlocked.Exchange(ref lastActivity, Stopwatch.GetTimestamp());
                for (var i = 0; i < count; i++)
                {
                    var ch = buffer[i];
                    if (ch is '\n' or '\r')
                    {
                        ReportLine();
                        line.Clear();
                        discardLine = false;
                    }
                    else if (!discardLine && line.Length < MaximumLineLength)
                    {
                        line.Append(ch);
                    }
                    else
                    {
                        discardLine = true;
                    }
                }
            }

            ReportLine();

            void ReportLine()
            {
                if (discardLine || line.Length == 0)
                {
                    return;
                }

                var redacted = SensitiveDataRedactor.Redact(line.ToString());
                lock (tail)
                {
                    AddToTail(redacted);
                    reportLine?.Invoke(redacted.Length <= TailLength ? redacted : redacted[..TailLength]);
                }
            }
        }

        void AddToTail(string line)
        {
            lock (tail)
            {
                tail.AppendLine(line);
                if (tail.Length > TailLength)
                {
                    tail.Remove(0, tail.Length - TailLength);
                }
            }
        }
    }

    private static TimeSpan ReadCpuTime(Process process)
    {
        try
        {
            return process.TotalProcessorTime;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return TimeSpan.Zero;
        }
    }
}
