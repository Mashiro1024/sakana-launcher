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
        using var installCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (!TryReserveStorageActivity(() => _activeInstalls.TryAdd(profileId, installCancellation)))
        {
            throw new InvalidOperationException("This instance is already being installed or repaired.");
        }

        var stateChangedToInstalling = false;
        var downloadTaskId = Guid.NewGuid();
        var downloadStartedAt = DateTimeOffset.UtcNow;
        var taskKind = requireInstalled ? LauncherDownloadTaskKind.InstanceRepair : LauncherDownloadTaskKind.InstanceInstall;
        var taskTitle = "实例安装";
        var taskSubtitle = string.Empty;
        var downloadTaskCreated = false;
        try
        {
            if (_deletingProfiles.ContainsKey(profileId))
            {
                throw new InvalidOperationException("This instance is being deleted and cannot be installed or repaired.");
            }

            if (_contentReservations.ContainsKey(profileId) || _launchReservations.ContainsKey(profileId) ||
                (_activeLaunches.TryGetValue(profileId, out var runningProcess) && !runningProcess.HasExited))
            {
                throw new InvalidOperationException("Stop the running Minecraft game before installing or repairing this instance.");
            }

            var profile = await store.GetProfileAsync(profileId, installCancellation.Token)
                ?? throw new KeyNotFoundException("The selected instance profile no longer exists.");

            if (requireInstalled && profile.State != InstanceProfileState.Installed)
            {
                throw new InvalidOperationException("Only an installed instance can be checked and repaired.");
            }

            if (!requireInstalled && profile.State == InstanceProfileState.Installed)
            {
                return Array.Empty<CurseForgeManualDownload>();
            }

            if (_contentReservations.ContainsKey(profileId) || _launchReservations.ContainsKey(profileId) ||
                (_activeLaunches.TryGetValue(profileId, out runningProcess) && !runningProcess.HasExited))
            {
                throw new InvalidOperationException("Stop the running Minecraft game before installing or repairing this instance.");
            }

            taskTitle = requireInstalled ? $"校验 / 修复 · {profile.Name}" : profile.Name;
            taskSubtitle = profile.LoaderType == MinecraftLoaderType.Vanilla
                ? $"Minecraft {profile.VersionId}"
                : $"Minecraft {profile.VersionId} · {profile.LoaderType} {profile.LoaderVersion}";
            _downloadTaskRegistry.RegisterCancellation(downloadTaskId, installCancellation);
            downloadTaskCreated = true;
            _downloadTaskRegistry.RemoveRetryableTasksForProfile(profileId, taskKind);

            UpsertDownloadTask(new LauncherDownloadTask(
                downloadTaskId,
                profileId,
                taskKind,
                taskTitle,
                taskSubtitle,
                LauncherDownloadTaskState.Running,
                0,
                "正在解析清单…",
                null,
                null,
                downloadStartedAt,
                CanCancel: true));

            var taskFinished = 0;
            var lastProgressEmitTicks = 0L;
            var lastProgressStage = (InstallationStage)(-1);
            var progress = new SynchronousProgress<InstallationProgress>(update =>
            {
                var nowTicks = Environment.TickCount64;
                var stageChanged = update.Stage != lastProgressStage;
                var isFinalFile = update.FilesTotal > 0 && update.FilesCompleted >= update.FilesTotal;
                if (!stageChanged && !isFinalFile && update.Stage != InstallationStage.Completed &&
                    nowTicks - lastProgressEmitTicks < 100)
                {
                    return;
                }

                lastProgressEmitTicks = nowTicks;
                lastProgressStage = update.Stage;
                InstallationProgressChanged?.Invoke(update);
                if (Volatile.Read(ref taskFinished) != 0 || update.Stage == InstallationStage.Completed)
                {
                    return;
                }

                var stageLabel = update.Stage switch
                {
                    InstallationStage.Resolving when update.CurrentFile?.StartsWith("安装 ", StringComparison.Ordinal) == true => "正在运行安装器",
                    InstallationStage.Resolving => "正在解析版本",
                    InstallationStage.Verifying => $"正在校验 · {update.FilesCompleted}/{update.FilesTotal}",
                    InstallationStage.Extracting when update.FilesTotal > 0 && !string.IsNullOrWhiteSpace(update.CurrentFile) =>
                        $"正在解压文件 · {update.FilesCompleted}/{update.FilesTotal}",
                    InstallationStage.Extracting => "正在准备原生库",
                    InstallationStage.Completed => "安装完成",
                    _ => $"正在下载 · {update.FilesCompleted}/{update.FilesTotal}"
                };
                var isDownloading = update.Stage == InstallationStage.Downloading;
                var liveBps = isDownloading
                    ? (downloadConcurrencyOptions?.Telemetry.GetCurrentBytesPerSecond() ?? 0d)
                    : 0d;
                int? etaSec = isDownloading && liveBps > 512 && update.TotalBytes > update.BytesDownloaded
                    ? (int)Math.Clamp((update.TotalBytes - update.BytesDownloaded) / liveBps, 1, 86400)
                    : null;
                UpsertDownloadTask(new LauncherDownloadTask(
                    downloadTaskId,
                    profileId,
                    taskKind,
                    taskTitle,
                    taskSubtitle,
                    LauncherDownloadTaskState.Running,
                    update.PercentComplete,
                    stageLabel,
                    update.CurrentFile,
                    null,
                    downloadStartedAt,
                    CanCancel: true,
                    BytesDownloaded: isDownloading ? update.BytesDownloaded : 0,
                    TotalBytes: isDownloading ? update.TotalBytes : 0,
                    BytesPerSecond: liveBps,
                    EstimatedRemainingSeconds: etaSec));
            });

            var launchSettings = await store.GetSettingsAsync(installCancellation.Token);
            var effectiveProfile = profile.UseGlobalLaunchSettings
                ? InstanceLaunchSettingsValidator.ApplyGlobalSettings(profile, launchSettings.GlobalLaunchSettings)
                : profile;
            await store.SetProfileStateAsync(profileId, InstanceProfileState.Installing, error: null, cancellationToken: installCancellation.Token);
            stateChangedToInstalling = true;
            var manualDownloads = await installer.InstallAsync(effectiveProfile, progress, installCancellation.Token, forceRevalidation: requireInstalled);
            Interlocked.Exchange(ref taskFinished, 1);
            await store.SetProfileStateAsync(profileId, InstanceProfileState.Installed, error: null, cancellationToken: installCancellation.Token);
            UpsertDownloadTask(new LauncherDownloadTask(
                downloadTaskId,
                profileId,
                taskKind,
                taskTitle,
                taskSubtitle,
                LauncherDownloadTaskState.Completed,
                100,
                requireInstalled ? "校验与修复完成" : "游戏文件与 Java 已就绪",
                null,
                null,
                downloadStartedAt,
                DateTimeOffset.UtcNow));
            return manualDownloads;
        }
        catch (OperationCanceledException)
        {
            if (stateChangedToInstalling)
            {
                var restoredState = requireInstalled ? InstanceProfileState.Installed : InstanceProfileState.Cancelled;
                await store.SetProfileStateAsync(profileId, restoredState, error: null, cancellationToken: CancellationToken.None);
            }

            if (downloadTaskCreated)
            {
                UpsertDownloadTask(new LauncherDownloadTask(
                    downloadTaskId,
                    profileId,
                    taskKind,
                    taskTitle,
                    taskSubtitle,
                    LauncherDownloadTaskState.Cancelled,
                    0,
                    requireInstalled ? "校验修复已取消" : "安装已取消",
                    null,
                    null,
                    downloadStartedAt,
                    DateTimeOffset.UtcNow,
                    CanRetry: true));
            }

            throw;
        }
        catch (Exception exception)
        {
            if (stateChangedToInstalling)
            {
                var restoredState = requireInstalled ? InstanceProfileState.Installed : InstanceProfileState.Failed;
                await store.SetProfileStateAsync(profileId, restoredState, requireInstalled ? null : exception.Message, CancellationToken.None);
            }

            if (downloadTaskCreated)
            {
                UpsertDownloadTask(new LauncherDownloadTask(
                    downloadTaskId,
                    profileId,
                    taskKind,
                    taskTitle,
                    taskSubtitle,
                    LauncherDownloadTaskState.Failed,
                    0,
                    "安装失败",
                    null,
                    exception.Message,
                    downloadStartedAt,
                    DateTimeOffset.UtcNow,
                    CanRetry: true));
            }

            throw;
        }
        finally
        {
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
        MinecraftQuickPlayTarget? quickPlayTarget)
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

        var plan = await launchPlanner.CreatePlanAsync(profile, session, cancellationToken, quickPlayTarget);
        return (profile, plan);
    }

    public async Task<IMinecraftGameProcess> LaunchGameAsync(
        Guid profileId,
        MinecraftAccountSession session,
        CancellationToken cancellationToken = default,
        MinecraftQuickPlayTarget? quickPlayTarget = null)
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

            var (effectiveProfile, plan) = await ResolveAndCreateLaunchPlanAsync(profileId, session, cancellationToken, quickPlayTarget);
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
