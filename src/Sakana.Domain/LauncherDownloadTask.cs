namespace Sakana.Domain;

public enum LauncherDownloadTaskKind
{
    InstanceInstall,
    InstanceRepair,
    JavaRuntime,
    ModrinthModpack,
    ModrinthContent
}

public enum LauncherDownloadTaskState
{
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed record LauncherDownloadTask(
    Guid TaskId,
    Guid? ProfileId,
    LauncherDownloadTaskKind Kind,
    string Title,
    string Subtitle,
    LauncherDownloadTaskState State,
    double PercentComplete,
    string StageText,
    string? CurrentFile,
    string? ErrorMessage,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc = null,
    bool CanCancel = false,
    bool CanRetry = false,
    long BytesDownloaded = 0,
    long TotalBytes = 0,
    double BytesPerSecond = 0,
    int? EstimatedRemainingSeconds = null);
