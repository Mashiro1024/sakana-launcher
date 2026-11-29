using System.Text.Json;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.Infrastructure;

public sealed class JsonFileSakanaLogger : ISakanaLogger
{
    private readonly string _logDirectory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JsonFileSakanaLogger(string dataDirectory)
    {
        _logDirectory = Path.Combine(dataDirectory, "logs");
        TryCreateLogDirectory();
    }

    public Task InformationAsync(string eventName, string message, CancellationToken cancellationToken = default) =>
        WriteAsync("Information", eventName, message, exception: null, cancellationToken);

    public Task ErrorAsync(string eventName, string message, Exception exception, CancellationToken cancellationToken = default) =>
        WriteAsync("Error", eventName, message, exception, cancellationToken);

    private async Task WriteAsync(
        string level,
        string eventName,
        string message,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var entry = new LogEntry(
            timestamp,
            level,
            eventName,
            SensitiveDataRedactor.Redact(message),
            exception?.GetType().FullName,
            exception is null ? null : SensitiveDataRedactor.Redact(exception.Message),
            exception is null ? null : SensitiveDataRedactor.Redact(exception.StackTrace),
            exception?.InnerException is { } inner ? SensitiveDataRedactor.Redact(inner.ToString()) : null);
        var line = JsonSerializer.Serialize(entry) + Environment.NewLine;
        var filePath = Path.Combine(_logDirectory, $"sakana-{timestamp:yyyyMMdd}.jsonl");

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_logDirectory)) TryCreateLogDirectory();
            await File.AppendAllTextAsync(filePath, line, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (IOException)
        {
            // Logging must not prevent the launcher UI from opening or saving data.
        }
        catch (UnauthorizedAccessException)
        {
            // Logging must not prevent the launcher UI from opening or saving data.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void TryCreateLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(_logDirectory);
            WindowsSecureVault.TryRestrictPathToCurrentUser(_logDirectory);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed record LogEntry(
        DateTimeOffset TimestampUtc,
        string Level,
        string EventName,
        string Message,
        string? ExceptionType,
        string? ExceptionMessage,
        string? StackTrace,
        string? InnerException);
}
