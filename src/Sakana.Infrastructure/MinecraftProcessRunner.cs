using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using System.Threading.Channels;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Infrastructure;

public sealed class MinecraftProcessRunner : IMinecraftProcessRunner
{
    private const int OutputBufferCapacity = 2048;
    private const int MaximumLineBytes = 256 * 1024;

    /// <summary>
    /// Decodes a raw stdout/stderr line emitted by a Minecraft JVM or its native libraries (e.g. OpenAL32.dll).
    /// Valid UTF-8 takes priority. On Windows, legacy lines use the native ANSI code page
    /// and GB18030 as fallbacks.
    /// </summary>
    public static string DecodeConsoleLineBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return string.Empty;
        }

        if (Utf8.IsValid(bytes))
        {
            return Encoding.UTF8.GetString(bytes);
        }

        return OperatingSystem.IsWindows()
            ? DecodeWindowsConsoleLine(bytes, GetACP())
            : Encoding.UTF8.GetString(bytes);
    }

    internal static string DecodeWindowsConsoleLine(ReadOnlySpan<byte> bytes, uint ansiCodePage)
    {
        const uint cpWestern = 1252;
        const uint cpUtf8 = 65001;
        const uint cpGb18030 = 54936;
        const uint mbErrInvalidChars = 0x00000008;

        // CP1252 decodes nearly any byte sequence. Prefer GB18030 only when the bytes
        // contain a long non-ASCII run and the strict result contains a sequence of Han characters.
        if (ansiCodePage == cpWestern && HasHighByteRun(bytes) &&
            TryMultiByteToWideChar(cpGb18030, mbErrInvalidChars, bytes, out var chineseText) &&
            HasHanRun(chineseText))
        {
            return chineseText;
        }

        if (ansiCodePage != cpUtf8 && TryMultiByteToWideChar(ansiCodePage, mbErrInvalidChars, bytes, out var ansiText))
        {
            return ansiText;
        }

        if (ansiCodePage != cpGb18030 && TryMultiByteToWideChar(cpGb18030, mbErrInvalidChars, bytes, out var gbText))
        {
            return gbText;
        }

        return ansiCodePage != cpUtf8 && TryMultiByteToWideChar(ansiCodePage, 0, bytes, out var fallbackText)
            ? fallbackText
            : Encoding.UTF8.GetString(bytes);
    }

    private static bool HasHighByteRun(ReadOnlySpan<byte> bytes)
    {
        var runLength = 0;
        foreach (var value in bytes)
        {
            runLength = value is >= 0x81 and <= 0xfe ? runLength + 1 : 0;
            if (runLength >= 6) return true;
        }

        return false;
    }

    private static bool HasHanRun(string text)
    {
        var runLength = 0;
        foreach (var character in text)
        {
            runLength = character is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff' ? runLength + 1 : 0;
            if (runLength >= 3) return true;
        }

        return false;
    }

    private static bool TryMultiByteToWideChar(uint codePage, uint flags, ReadOnlySpan<byte> bytes, out string text)
    {
        text = string.Empty;
        if (bytes.IsEmpty)
        {
            return true;
        }

        ref var firstByte = ref MemoryMarshal.GetReference(bytes);
        var requiredChars = MultiByteToWideChar(codePage, flags, ref firstByte, bytes.Length, null, 0);
        if (requiredChars <= 0)
        {
            return false;
        }

        var buffer = new char[requiredChars];
        var written = MultiByteToWideChar(codePage, flags, ref firstByte, bytes.Length, buffer, requiredChars);
        if (written <= 0)
        {
            return false;
        }

        text = new string(buffer, 0, written);
        return true;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int MultiByteToWideChar(
        uint codePage,
        uint dwFlags,
        ref byte lpMultiByteStr,
        int cbMultiByte,
        [Out] char[]? lpWideCharStr,
        int cchWideChar);

    public Task<IMinecraftGameProcess> StartAsync(
        MinecraftLaunchPlan plan,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancellationToken.ThrowIfCancellationRequested();

        if (!File.Exists(plan.JavaExecutablePath))
        {
            throw new FileNotFoundException("The configured Java executable was not found.", plan.JavaExecutablePath);
        }

        if (!Directory.Exists(plan.WorkingDirectory))
        {
            throw new DirectoryNotFoundException("The configured Minecraft working directory was not found.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = plan.JavaExecutablePath,
            WorkingDirectory = plan.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var argument in plan.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in plan.EnvironmentVariables)
        {
            startInfo.Environment[name] = value;
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("Windows did not start the Minecraft Java process.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            IMinecraftGameProcess gameProcess = new MinecraftGameProcess(process, plan);
            return Task.FromResult(gameProcess);
        }
        catch
        {
            TryKill(process);
            process.Dispose();
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process may not have started, or may have exited during cleanup.
        }
        catch (Win32Exception)
        {
            // Best effort cleanup while unwinding a failed launch.
        }
    }

    private sealed class MinecraftGameProcess : IMinecraftGameProcess
    {
        private readonly Process _process;
        private readonly Channel<MinecraftProcessOutput> _output;
        private readonly Task _standardOutputPump;
        private readonly Task _standardErrorPump;
        private readonly Task<int> _completion;
        private readonly IReadOnlyList<string> _sensitiveValues;
        private int _disposed;

        public MinecraftGameProcess(Process process, MinecraftLaunchPlan plan)
        {
            _process = process;
            InstanceId = plan.InstanceId;
            VersionId = plan.VersionId;
            ProcessId = process.Id;
            StartedAt = DateTimeOffset.UtcNow;
            _sensitiveValues = plan.SensitiveValues.OrderByDescending(value => value.Length).ToArray();
            _output = Channel.CreateBounded<MinecraftProcessOutput>(new BoundedChannelOptions(OutputBufferCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });

            _standardOutputPump = PumpBytesAsync(process.StandardOutput.BaseStream, MinecraftOutputStream.StandardOutput);
            _standardErrorPump = PumpBytesAsync(process.StandardError.BaseStream, MinecraftOutputStream.StandardError);
            _completion = CompleteAsync();
        }

        public Guid InstanceId { get; }
        public string VersionId { get; }
        public int ProcessId { get; }
        public DateTimeOffset StartedAt { get; }
        public bool HasExited => _completion.IsCompleted;
        public Task<int> Completion => _completion;

        public IAsyncEnumerable<MinecraftProcessOutput> ReadOutputAsync(CancellationToken cancellationToken = default) =>
            _output.Reader.ReadAllAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (!_completion.IsCompleted)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                    }
                }
                catch (ObjectDisposedException) when (_completion.IsCompleted)
                {
                    // The completion observer released the process handle as it exited.
                }
                catch (InvalidOperationException)
                {
                    // It exited while StopAsync was checking its state.
                }
                catch (Win32Exception) when (_completion.IsCompleted || TryProcessHasExited(_process))
                {
                    // It exited while StopAsync was signaling it.
                }
            }

            await _completion.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static bool TryProcessHasExited(Process process)
        {
            try
            {
                return process.HasExited;
            }
            catch
            {
                return true;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await StopAsync().ConfigureAwait(false);
            _process.Dispose();
        }

        private async Task PumpBytesAsync(Stream rawStream, MinecraftOutputStream stream)
        {
            var readBuffer = new byte[8192];
            using var lineBuffer = new MemoryStream(512);
            var isFirstLine = true;
            var pendingCarriageReturn = false;

            void FlushLine()
            {
                var length = (int)lineBuffer.Length;
                if (length == 0)
                {
                    _output.Writer.TryWrite(new MinecraftProcessOutput(DateTimeOffset.UtcNow, stream, string.Empty));
                    isFirstLine = false;
                    return;
                }

                var span = lineBuffer.GetBuffer().AsSpan(0, length);
                if (isFirstLine && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                {
                    span = span[3..];
                }

                isFirstLine = false;
                var decoded = DecodeConsoleLineBytes(span);
                lineBuffer.SetLength(0);
                _output.Writer.TryWrite(new MinecraftProcessOutput(
                    DateTimeOffset.UtcNow,
                    stream,
                    Redact(decoded)));
            }

            try
            {
                while (true)
                {
                    var bytesRead = await rawStream.ReadAsync(readBuffer.AsMemory()).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        break;
                    }

                    var i = 0;
                    if (pendingCarriageReturn)
                    {
                        pendingCarriageReturn = false;
                        if (readBuffer[0] == (byte)'\n')
                        {
                            i = 1;
                        }
                    }

                    var segmentStart = i;
                    for (; i < bytesRead; i++)
                    {
                        var b = readBuffer[i];
                        if (b is (byte)'\n' or (byte)'\r')
                        {
                            var count = i - segmentStart;
                            if (count > 0 && lineBuffer.Length < MaximumLineBytes)
                            {
                                var take = (int)Math.Min(count, MaximumLineBytes - lineBuffer.Length);
                                lineBuffer.Write(readBuffer, segmentStart, take);
                            }

                            FlushLine();
                            if (b == (byte)'\r')
                            {
                                if (i + 1 < bytesRead && readBuffer[i + 1] == (byte)'\n')
                                {
                                    i++;
                                }
                                else if (i + 1 == bytesRead)
                                {
                                    pendingCarriageReturn = true;
                                }
                            }

                            segmentStart = i + 1;
                        }
                    }

                    if (segmentStart < bytesRead && lineBuffer.Length < MaximumLineBytes)
                    {
                        var remaining = bytesRead - segmentStart;
                        var take = (int)Math.Min(remaining, MaximumLineBytes - lineBuffer.Length);
                        lineBuffer.Write(readBuffer, segmentStart, take);
                    }
                }

                if (lineBuffer.Length > 0)
                {
                    FlushLine();
                }
            }
            catch (ObjectDisposedException)
            {
                // Process disposal can close redirected streams after exit.
            }
            catch (IOException)
            {
                // A redirected stream can close while the child process is exiting.
            }
        }

        private async Task<int> CompleteAsync()
        {
            try
            {
                await _process.WaitForExitAsync().ConfigureAwait(false);
                var pumps = Task.WhenAll(_standardOutputPump, _standardErrorPump);
                // Bound post-exit pipe drain so a grandchild inheriting stdout/stderr handles never hangs completion.
                await Task.WhenAny(pumps, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                return _process.ExitCode;
            }
            finally
            {
                _output.Writer.TryComplete();
            }
        }

        private string Redact(string line) =>
            SensitiveDataRedactor.Redact(line, _sensitiveValues);
    }
}
