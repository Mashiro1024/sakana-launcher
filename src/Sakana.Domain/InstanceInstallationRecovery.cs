namespace Sakana.Domain;

public sealed record InstanceInstallCheckpoint(
    Guid TaskId,
    bool IsRepair,
    DateTimeOffset StartedAtUtc,
    string? Error = null);

public sealed record ImportedCurseForgeDownload(CurseForgeManualDownload File, string FileName);

public sealed record CurseForgeDownloadChecklist(
    Guid TaskId,
    bool IsRepair,
    DateTimeOffset StartedAtUtc,
    IReadOnlyList<CurseForgeManualDownload> Pending,
    IReadOnlyList<ImportedCurseForgeDownload> Imported);

public sealed record InstanceInstallationRecovery(
    InstanceInstallCheckpoint? Checkpoint,
    CurseForgeDownloadChecklist? ManualDownloads);
