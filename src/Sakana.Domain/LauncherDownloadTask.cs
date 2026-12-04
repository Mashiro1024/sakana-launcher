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
    Cancelled,
    Resumable,
    AwaitingManualDownloads
}

public static class LauncherDownloadTaskStates
{
    public static bool IsClearable(this LauncherDownloadTaskState state) =>
        state is LauncherDownloadTaskState.Completed or LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled;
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
    int? EstimatedRemainingSeconds = null,
    int PendingManualDownloadCount = 0,
    int FilesCompleted = 0,
    int FilesTotal = 0,
    bool FileTotalPending = false);
