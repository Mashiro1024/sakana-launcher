using Sakana.Domain;

namespace Sakana.Application;

public sealed partial class LauncherService
{
    public async Task<IReadOnlyList<CurseForgeManualDownload>> GetPendingCurseForgeDownloadsAsync(
        Guid profileId, CancellationToken cancellationToken = default)
    {
        var recovery = await store.GetInstallationRecoveryAsync(profileId, cancellationToken);
        return recovery.ManualDownloads?.Pending ?? [];
    }

    public async Task ImportCurseForgeManualDownloadAsync(
        Guid profileId, CurseForgeManualDownload file, string sourcePath, CancellationToken cancellationToken = default)
    {
        ReserveContentChanges(profileId);
        try
        {
            using var installationLease = InstanceInstallationLease.TryAcquire(store.DataDirectory, profileId)
                ?? throw new InvalidOperationException("This instance is already being installed or repaired.");
            var profile = await GetInstalledModLoaderProfileForModsAsync(profileId, cancellationToken);
            var recovery = await store.GetInstallationRecoveryAsync(profileId, cancellationToken);
            if (recovery.ManualDownloads is not { } checklist || !checklist.Pending.Contains(file))
            {
                throw new InvalidOperationException("该文件已不在待导入清单中。");
            }

            var fileName = Path.GetFileName(sourcePath);
            if (checklist.Imported.Any(item => string.Equals(item.FileName, fileName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("这个 JAR 已对应清单中的另一个文件。");
            }

            var instanceDirectoryName = InstanceDirectoryName.ForProfile(profile);
            var instanceRoot = Path.Combine(store.DataDirectory, "instances");
            var instancePath = Path.Combine(instanceRoot, instanceDirectoryName);
            var gamePath = Path.Combine(instancePath, "game");
            EnsureNotReparsePoint(instanceRoot);
            EnsureNotReparsePoint(instancePath);
            EnsureNotReparsePoint(gamePath);
            EnsureNotReparsePoint(Path.Combine(gamePath, "mods"));
            await localModService.ImportManualDownloadAsync(instanceDirectoryName, sourcePath, cancellationToken);
            var updated = checklist with
            {
                Pending = checklist.Pending.Where(item => item != file).ToArray(),
                Imported = [.. checklist.Imported, new ImportedCurseForgeDownload(file, fileName)]
            };
            await store.SaveInstallationRecoveryAsync(profileId, profile.State, profile.LastError,
                recovery with { ManualDownloads = updated }, CancellationToken.None);
            UpsertDownloadTask(CreateManualDownloadsTask(CreateRecoveryTask(profile), updated));
        }
        finally
        {
            _contentReservations.TryRemove(profileId, out _);
        }
    }

    private void RestoreDownloadTask(InstanceProfile profile, InstanceInstallationRecovery recovery)
    {
        if (profile.State == InstanceProfileState.Installing) return;

        var task = CreateRecoveryTask(profile);
        if (recovery.Checkpoint is { } checkpoint)
        {
            UpsertDownloadTask(task with
            {
                TaskId = checkpoint.TaskId,
                Kind = checkpoint.IsRepair ? LauncherDownloadTaskKind.InstanceRepair : LauncherDownloadTaskKind.InstanceInstall,
                State = LauncherDownloadTaskState.Resumable,
                StartedAtUtc = checkpoint.StartedAtUtc,
                StageText = checkpoint.Error is null ? "安装已中断" : "安装失败",
                ErrorMessage = checkpoint.Error,
                CanRetry = true
            });
        }
        if (recovery.ManualDownloads is { Pending.Count: > 0 } checklist)
        {
            UpsertDownloadTask(CreateManualDownloadsTask(task, checklist));
        }
    }

    private static LauncherDownloadTask CreateRecoveryTask(InstanceProfile profile) => new(
        profile.Id, profile.Id, LauncherDownloadTaskKind.InstanceInstall, profile.Name, FormatInstallationSubtitle(profile),
        LauncherDownloadTaskState.Resumable, 0, string.Empty, null, null, profile.CreatedAtUtc);

    private static LauncherDownloadTask CreateManualDownloadsTask(LauncherDownloadTask task, CurseForgeDownloadChecklist checklist) => task with
    {
        TaskId = checklist.TaskId,
        Kind = checklist.IsRepair ? LauncherDownloadTaskKind.InstanceRepair : LauncherDownloadTaskKind.InstanceInstall,
        State = checklist.Pending.Count == 0 ? LauncherDownloadTaskState.Completed : LauncherDownloadTaskState.AwaitingManualDownloads,
        PercentComplete = 100,
        StartedAtUtc = checklist.StartedAtUtc,
        StageText = "游戏文件与 Java 已就绪",
        CompletedAtUtc = checklist.Pending.Count == 0 ? DateTimeOffset.UtcNow : null,
        CanCancel = false,
        CanRetry = false,
        PendingManualDownloadCount = checklist.Pending.Count
    };

    private static string FormatInstallationSubtitle(InstanceProfile profile) => profile.LoaderType == MinecraftLoaderType.Vanilla
        ? $"Minecraft {profile.VersionId}"
        : $"Minecraft {profile.VersionId} · {profile.LoaderType} {profile.LoaderVersion}";
}
