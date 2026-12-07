using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Instance installation, repair, Minecraft process launch, lifecycle monitoring, and output forwarding.
/// </summary>
public sealed partial class LauncherService
{
    public Task<IReadOnlyList<CurseForgeManualDownload>> InstallProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        RunProfileInstallAsync(profileId, requireInstalled: false, cancellationToken);

    public Task<IReadOnlyList<CurseForgeManualDownload>> RepairProfileAsync(Guid profileId, CancellationToken cancellationToken = default) =>
        RunProfileInstallAsync(profileId, requireInstalled: true, cancellationToken);

    private async Task<IReadOnlyList<CurseForgeManualDownload>> RunProfileInstallAsync(
        Guid profileId,
        bool requireInstalled,
        CancellationToken cancellationToken)
    {
        using var userCancellation = new CancellationTokenSource();
        using var installCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, userCancellation.Token);
        if (!TryReserveStorageActivity(() => _activeInstalls.TryAdd(profileId, userCancellation)))
        {
            throw new InvalidOperationException("This instance is already being installed or repaired.");
        }

        var downloadTaskId = Guid.NewGuid();
        var downloadStartedAt = DateTimeOffset.UtcNow;
        var taskKind = requireInstalled ? LauncherDownloadTaskKind.InstanceRepair : LauncherDownloadTaskKind.InstanceInstall;
        var checkpoint = new InstanceInstallCheckpoint(downloadTaskId, requireInstalled, downloadStartedAt);
        InstanceInstallationRecovery? recovery = null;
        LauncherDownloadTask? runningTask = null;
        var taskFinished = 0;
        FileStream? installationLease = null;
        try
        {
            if (_deletingProfiles.ContainsKey(profileId))
            {
                throw new InvalidOperationException("This instance is being deleted and cannot be installed or repaired.");
            }

            if (_contentReservations.ContainsKey(profileId) || _launchReservations.ContainsKey(profileId) ||
                _activeLaunches.ContainsKey(profileId))
            {
                throw new InvalidOperationException("Stop the running Minecraft game before installing or repairing this instance.");
            }

            installationLease = InstanceInstallationLease.TryAcquire(store.DataDirectory, profileId)
                ?? throw new InvalidOperationException("This instance is already being installed or repaired.");
            var profile = await store.GetProfileAsync(profileId, installCancellation.Token)
                ?? throw new KeyNotFoundException("The selected instance profile no longer exists.");

            if (requireInstalled && profile.State != InstanceProfileState.Installed)
            {
                throw new InvalidOperationException("Only an installed instance can be checked and repaired.");
            }

            if (!requireInstalled && profile.State == InstanceProfileState.Installed)
            {
                return await GetPendingCurseForgeDownloadsAsync(profileId, installCancellation.Token);
            }

            if (_contentReservations.ContainsKey(profileId) || _launchReservations.ContainsKey(profileId) ||
                _activeLaunches.ContainsKey(profileId))
            {
                throw new InvalidOperationException("Stop the running Minecraft game before installing or repairing this instance.");
            }

            var launchSettings = await store.GetSettingsAsync(installCancellation.Token);
            var effectiveProfile = profile.UseGlobalLaunchSettings
                ? InstanceLaunchSettingsValidator.ApplyGlobalSettings(profile, launchSettings.GlobalLaunchSettings)
                : profile;
            var previous = await store.GetInstallationRecoveryAsync(profileId, installCancellation.Token);
            var installing = previous with { Checkpoint = checkpoint };
            await store.SaveInstallationRecoveryAsync(profileId, InstanceProfileState.Installing, null, installing, installCancellation.Token);
            recovery = installing;

            _downloadTaskRegistry.RegisterCancellation(downloadTaskId, userCancellation);
            _downloadTaskRegistry.RemoveRetryableTasksForProfile(profileId, taskKind);
            _downloadTaskRegistry.RemoveRecoveryTasksForProfile(profileId);

            runningTask = new LauncherDownloadTask(
                downloadTaskId,
                profileId,
                taskKind,
                profile.Name,
                FormatInstallationSubtitle(profile),
                LauncherDownloadTaskState.Running,
                0,
                "正在解析清单…",
                null,
                null,
                downloadStartedAt,
                CanCancel: true,
                FileTotalPending: true);
            UpsertDownloadTask(runningTask);

            var lastProgressEmitTicks = 0L;
            var lastProgressStage = (InstallationStage)(-1);
            var lastDownloadKind = (InstallationDownloadKind)(-1);
            var lastFileCounts = (Completed: 0, Total: 0, Pending: true);
            var progress = new SynchronousProgress<InstallationProgress>(update =>
            {
                var nowTicks = Environment.TickCount64;
                var stageChanged = update.Stage != lastProgressStage || update.DownloadKind != lastDownloadKind ||
                    update.InstallFilesTotal != lastFileCounts.Total || update.InstallFileTotalPending != lastFileCounts.Pending;
                lastFileCounts = (update.InstallFilesCompleted, update.InstallFilesTotal, update.InstallFileTotalPending);
                var isFinalFile = update.FilesTotal > 0 && update.FilesCompleted >= update.FilesTotal;
                if (!stageChanged && !isFinalFile && update.Stage != InstallationStage.Completed &&
                    nowTicks - lastProgressEmitTicks < 100)
                {
                    return;
                }

                lastProgressEmitTicks = nowTicks;
                lastProgressStage = update.Stage;
                lastDownloadKind = update.DownloadKind;
                InstallationProgressChanged?.Invoke(update);
                if (Volatile.Read(ref taskFinished) != 0 || update.Stage == InstallationStage.Completed)
                {
                    return;
                }

                var isDownloading = update.Stage == InstallationStage.Downloading;
                var liveBps = isDownloading
                    ? (downloadConcurrencyOptions?.Telemetry.GetCurrentBytesPerSecond() ?? 0d)
                    : 0d;
                int? etaSec = isDownloading && liveBps > 512 && update.TotalBytes > update.BytesDownloaded
                    ? (int)Math.Clamp((update.TotalBytes - update.BytesDownloaded) / liveBps, 1, 86400)
                    : null;
                runningTask = runningTask with
                {
                    PercentComplete = update.OverallPercentComplete,
                    StageText = update.StageLabel,
                    FilesCompleted = update.InstallFilesCompleted,
                    FilesTotal = update.InstallFilesTotal,
                    FileTotalPending = update.InstallFileTotalPending,
                    CurrentFile = update.CurrentFile,
                    BytesDownloaded = isDownloading ? update.BytesDownloaded : 0,
                    TotalBytes = isDownloading ? update.TotalBytes : 0,
                    BytesPerSecond = liveBps,
                    EstimatedRemainingSeconds = etaSec
                };
                UpsertDownloadTask(runningTask);
            });

            var manualDownloads = await installer.InstallAsync(effectiveProfile, progress, installCancellation.Token, forceRevalidation: requireInstalled);
            Interlocked.Exchange(ref taskFinished, 1);
            var imported = previous.ManualDownloads?.Imported ?? [];
            var importedFiles = imported.Select(item => item.File).ToHashSet();
            var pending = manualDownloads.Distinct().Where(file => !importedFiles.Contains(file)).ToArray();
            var checklist = pending.Length > 0 || imported.Count > 0
                ? new CurseForgeDownloadChecklist(downloadTaskId, requireInstalled, downloadStartedAt, pending, imported)
                : null;
            await store.SaveInstallationRecoveryAsync(profileId, InstanceProfileState.Installed, null,
                new InstanceInstallationRecovery(null, checklist), CancellationToken.None);
            UpsertDownloadTask(runningTask with
            {
                State = pending.Length > 0 ? LauncherDownloadTaskState.AwaitingManualDownloads : LauncherDownloadTaskState.Completed,
                PercentComplete = 100,
                StageText = requireInstalled ? "校验与修复完成" : "游戏文件与 Java 已就绪",
                CurrentFile = null,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                CanCancel = false,
                PendingManualDownloadCount = pending.Length,
                FilesTotal = lastFileCounts.Total,
                FileTotalPending = false,
                FilesCompleted = Math.Min(lastFileCounts.Total, lastFileCounts.Completed + manualDownloads.Distinct().Count() - pending.Length)
            });
            return pending;
        }
        catch (OperationCanceledException) when (userCancellation.IsCancellationRequested)
        {
            Interlocked.Exchange(ref taskFinished, 1);
            if (recovery is not null && runningTask is not null)
            {
                var restoredState = requireInstalled ? InstanceProfileState.Installed : InstanceProfileState.Cancelled;
                await store.SaveInstallationRecoveryAsync(profileId, restoredState, null, recovery with { Checkpoint = null });
                UpsertDownloadTask(runningTask with
                {
                    State = LauncherDownloadTaskState.Cancelled,
                    StageText = requireInstalled ? "校验修复已取消" : "安装已取消",
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    CanCancel = false,
                    CanRetry = true
                });
                if (recovery.ManualDownloads is { Pending.Count: > 0 } checklist)
                {
                    UpsertDownloadTask(CreateManualDownloadsTask(runningTask, checklist));
                }
            }

            throw;
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(ref taskFinished, 1);
            if (recovery is not null && runningTask is not null)
            {
                var restoredState = requireInstalled ? InstanceProfileState.Installed : InstanceProfileState.Failed;
                var error = exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                    ? null
                    : SensitiveDataRedactor.Redact(exception.Message);
                await store.SaveInstallationRecoveryAsync(profileId, restoredState, requireInstalled ? null : error,
                    recovery with { Checkpoint = checkpoint with { Error = error } });
                UpsertDownloadTask(runningTask with
                {
                    State = LauncherDownloadTaskState.Resumable,
                    StageText = error is null ? "安装已中断" : "安装失败",
                    ErrorMessage = error,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    CanCancel = false,
                    CanRetry = true
                });
                if (recovery.ManualDownloads is { Pending.Count: > 0 } checklist)
                {
                    UpsertDownloadTask(CreateManualDownloadsTask(runningTask, checklist));
                }
            }

            throw;
        }
        finally
        {
            installationLease?.Dispose();
            _downloadTaskRegistry.UnregisterCancellation(downloadTaskId);
            _activeInstalls.TryRemove(profileId, out _);
        }
    }

    public async Task<MinecraftLaunchPlan> PrepareLaunchPlanAsync(
        Guid profileId,
        MinecraftAccountSession session,
        CancellationToken cancellationToken = default,
        MinecraftQuickPlayTarget? quickPlayTarget = null)
    {
        var (_, plan) = await ResolveAndCreateLaunchPlanAsync(profileId, session, cancellationToken, quickPlayTarget);
        return plan;
    }

    private async Task<(InstanceProfile EffectiveProfile, MinecraftLaunchPlan Plan)> ResolveAndCreateLaunchPlanAsync(
        Guid profileId,
        MinecraftAccountSession session,
        CancellationToken cancellationToken,
        MinecraftQuickPlayTarget? quickPlayTarget,
        LaunchMemoryConfirmation? confirmMemory = null)
    {
        var profile = await store.GetProfileAsync(profileId, cancellationToken)
            ?? throw new KeyNotFoundException("The selected instance profile no longer exists.");

        if (profile.State != InstanceProfileState.Installed)
        {
            throw new InvalidOperationException("Install the game files and matching Java runtime before preparing a launch.");
        }

        if (profile.UseGlobalLaunchSettings)
        {
            var settings = await store.GetSettingsAsync(cancellationToken);
            profile = InstanceLaunchSettingsValidator.ApplyGlobalSettings(profile, settings.GlobalLaunchSettings);
        }

        var plan = await launchPlanner.CreatePlanAsync(profile, session, cancellationToken, quickPlayTarget, confirmMemory);
        return (profile, plan);
    }

    public async Task<IMinecraftGameProcess> LaunchGameAsync(
        Guid profileId,
        MinecraftAccountSession session,
        CancellationToken cancellationToken = default,
        MinecraftQuickPlayTarget? quickPlayTarget = null,
        LaunchMemoryConfirmation? confirmMemory = null)
    {
        if (!TryReserveStorageActivity(() => _launchReservations.TryAdd(profileId, 0)))
        {
            throw new InvalidOperationException("This instance is already starting a game process.");
        }

        try
        {
            if (_deletingProfiles.ContainsKey(profileId))
            {
                throw new InvalidOperationException("This instance is being deleted and cannot be launched.");
            }

            if (_activeInstalls.ContainsKey(profileId) || _contentReservations.ContainsKey(profileId))
            {
                throw new InvalidOperationException("This instance is being installed or repaired. Try launching it again when the operation finishes.");
            }

            if (_activeLaunches.ContainsKey(profileId))
            {
                throw new InvalidOperationException("This instance already has a running game process.");
            }

            var (effectiveProfile, plan) = await ResolveAndCreateLaunchPlanAsync(profileId, session, cancellationToken, quickPlayTarget, confirmMemory);
            IMinecraftGameProcess gameProcess;
            try
            {
                if (!string.IsNullOrWhiteSpace(effectiveProfile.PreLaunchCommand))
                {
                    await RunLifecycleHookCommandAsync(effectiveProfile, plan, effectiveProfile.PreLaunchCommand, isPreLaunch: true, cancellationToken);
                }

                gameProcess = await processRunner.StartAsync(plan, cancellationToken);
            }
            catch
            {
                try
                {
                    await FlushAndCloseInstanceLogWriterAsync(profileId, CancellationToken.None);
                }
                catch (Exception exception)
                {
                    await TryLogErrorAsync("launch.log_close_failed", "Could not close the instance log after a failed launch.", exception);
                }

                throw;
            }

            if (!_activeLaunches.TryAdd(profileId, gameProcess))
            {
                await gameProcess.DisposeAsync();
                throw new InvalidOperationException("This instance already has a running game process.");
            }

            var outputForwardTask = ForwardProcessOutputAsync(gameProcess);
            var historyEntry = new MinecraftLaunchHistoryEntry(
                Guid.NewGuid(),
                profileId,
                gameProcess.VersionId,
                gameProcess.StartedAt,
                EndedAtUtc: null,
                ExitCode: null);
            try
            {
                await store.AddLaunchHistoryAsync(historyEntry, cancellationToken);
            }
            catch (Exception exception)
            {
                await TryLogErrorAsync("launch.history_start_failed", "The game started, but Sakana could not record its launch history.", exception);
            }

            await PublishProcessStatusAsync(new MinecraftGameProcessStatus(
                profileId,
                gameProcess.VersionId,
                gameProcess.ProcessId,
                gameProcess.StartedAt,
                DateTimeOffset.UtcNow,
                MinecraftGameProcessState.Running,
                ExitCode: null));
            _ = ReleaseProcessWhenCompleteAsync(profileId, gameProcess, outputForwardTask, historyEntry.Id, effectiveProfile, plan);
            return gameProcess;
        }
        finally
        {
            _launchReservations.TryRemove(profileId, out _);
        }
    }

    public async Task StopGameAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        if (!_activeLaunches.TryGetValue(profileId, out var gameProcess))
        {
            return;
        }

        await gameProcess.StopAsync(cancellationToken);
    }

    public void CancelInstall(Guid profileId)
    {
        if (_activeInstalls.TryGetValue(profileId, out var cancellationSource))
        {
            try
            {
                cancellationSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task ReleaseProcessWhenCompleteAsync(
        Guid profileId,
        IMinecraftGameProcess gameProcess,
        Task outputForwardTask,
        Guid historyEntryId,
        InstanceProfile effectiveProfile,
        MinecraftLaunchPlan plan)
    {
        try
        {
            var exitCode = await gameProcess.Completion.ConfigureAwait(false);
            var endedAtUtc = DateTimeOffset.UtcNow;
            try
            {
                await store.CompleteLaunchHistoryAsync(historyEntryId, endedAtUtc, exitCode, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await TryLogErrorAsync("launch.history_complete_failed", "Sakana could not update the completed launch history entry.", exception).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(effectiveProfile.PostExitCommand))
            {
                try
                {
                    await RunLifecycleHookCommandAsync(effectiveProfile, plan, effectiveProfile.PostExitCommand, isPreLaunch: false, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await TryLogErrorAsync("launch.post_exit_hook_failed", "Post-exit hook command failed.", exception).ConfigureAwait(false);
                }
            }

            await PublishProcessStatusAsync(new MinecraftGameProcessStatus(
                gameProcess.InstanceId,
                gameProcess.VersionId,
                gameProcess.ProcessId,
                gameProcess.StartedAt,
                endedAtUtc,
                MinecraftGameProcessState.Exited,
                exitCode)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await TryLogErrorAsync("launch.process_completion_failed", "Sakana could not observe the game process exit.", exception).ConfigureAwait(false);
            await PublishProcessStatusAsync(new MinecraftGameProcessStatus(
                gameProcess.InstanceId,
                gameProcess.VersionId,
                gameProcess.ProcessId,
                gameProcess.StartedAt,
                DateTimeOffset.UtcNow,
                MinecraftGameProcessState.MonitoringFailed,
                ExitCode: null)).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                try { await outputForwardTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }

                try
                {
                    await FlushAndCloseInstanceLogWriterAsync(profileId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await TryLogErrorAsync("launch.log_close_failed", "Could not close the instance log after the game exited.", exception).ConfigureAwait(false);
                }

                try
                {
                    await gameProcess.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await TryLogErrorAsync("launch.process_release_failed", "Sakana could not release the completed game process handle.", exception).ConfigureAwait(false);
                }
            }
            finally
            {
                _activeLaunches.TryRemove(KeyValuePair.Create(profileId, gameProcess));
            }
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private async Task PublishProcessStatusAsync(MinecraftGameProcessStatus status)
    {
        if (GameProcessStatusChanged is not { } handlers) return;

        foreach (Action<MinecraftGameProcessStatus> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(status);
            }
            catch (Exception exception)
            {
                await TryLogErrorAsync("launch.status_subscriber_failed", "A launch status subscriber could not process a game state change.", exception).ConfigureAwait(false);
            }
        }
    }

    private async Task ForwardProcessOutputAsync(IMinecraftGameProcess gameProcess)
    {
        try
        {
            await foreach (var output in gameProcess.ReadOutputAsync().ConfigureAwait(false))
            {
                var entry = new MinecraftGameProcessOutput(gameProcess.InstanceId, gameProcess.VersionId, output);
                try
                {
                    await PersistGameOutputAsync(entry).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    await TryLogErrorAsync("launch.output_persist_failed", "Sakana could not save a line from the game console log.", exception).ConfigureAwait(false);
                }

                LogBuffer.RecordLiveOutput(entry);

                if (GameOutputReceived is not { } handlers) continue;

                foreach (Action<MinecraftGameProcessOutput> handler in handlers.GetInvocationList())
                {
                    try
                    {
                        handler(entry);
                    }
                    catch (Exception exception)
                    {
                        await TryLogErrorAsync("launch.output_subscriber_failed", "A process output subscriber failed.", exception).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            await TryLogErrorAsync("launch.output_reader_failed", "Sakana could not finish reading game process output.", exception).ConfigureAwait(false);
        }
    }
}
