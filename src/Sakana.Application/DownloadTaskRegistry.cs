using System.Collections.Concurrent;
using Sakana.Domain;

namespace Sakana.Application;

/// <summary>
/// Thread-safe registry for active and recent launcher download/install tasks
/// with terminal-state immutability protection and cancellation routing.
/// </summary>
internal sealed class DownloadTaskRegistry
{
    private readonly ConcurrentDictionary<Guid, LauncherDownloadTask> _tasks = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _cancellations = new();

    public event Action<LauncherDownloadTask>? TaskChanged;

    public bool HasActiveCancellations => !_cancellations.IsEmpty;

    public IReadOnlyList<LauncherDownloadTask> GetAll() =>
        _tasks.Values
            .OrderByDescending(task => task.State == LauncherDownloadTaskState.Running)
            .ThenByDescending(task => task.StartedAtUtc)
            .ToArray();

    public void RegisterCancellation(Guid taskId, CancellationTokenSource cts) =>
        _cancellations[taskId] = cts;

    public void UnregisterCancellation(Guid taskId) =>
        _cancellations.TryRemove(taskId, out _);

    public void RemoveRetryableTasksForProfile(Guid profileId, LauncherDownloadTaskKind kind)
    {
        foreach (var oldTask in _tasks.Values.Where(t =>
                     t.ProfileId == profileId &&
                     t.Kind == kind &&
                     t.State is LauncherDownloadTaskState.Failed or LauncherDownloadTaskState.Cancelled).ToArray())
        {
            _tasks.TryRemove(oldTask.TaskId, out _);
        }
    }

    public void RemoveRecoveryTasksForProfile(Guid profileId)
    {
        foreach (var task in _tasks.Values.Where(task => task.ProfileId == profileId &&
                     task.State is LauncherDownloadTaskState.Resumable or LauncherDownloadTaskState.AwaitingManualDownloads))
        {
            _tasks.TryRemove(task.TaskId, out _);
        }
    }

    public void ClearCompleted()
    {
        foreach (var pair in _tasks.ToArray())
        {
            if (pair.Value.State.IsClearable())
            {
                _tasks.TryRemove(pair.Key, out _);
            }
        }
    }

    public bool TryCancelTask(Guid taskId, Action<Guid> fallbackCancelProfileInstall)
    {
        if (_cancellations.TryGetValue(taskId, out var cts))
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            return true;
        }

        if (_tasks.TryGetValue(taskId, out var task) && task is { State: LauncherDownloadTaskState.Running, CanCancel: true, ProfileId: Guid profileId })
        {
            fallbackCancelProfileInstall(profileId);
            return true;
        }

        return false;
    }

    public void Upsert(LauncherDownloadTask task)
    {
        var stored = _tasks.AddOrUpdate(task.TaskId, task, (_, current) =>
            task.State == LauncherDownloadTaskState.Running && current.State != LauncherDownloadTaskState.Running ? current : task);
        if (!ReferenceEquals(stored, task))
        {
            return;
        }

        if (TaskChanged is not { } handlers)
        {
            return;
        }

        foreach (Action<LauncherDownloadTask> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(task);
            }
            catch
            {
                // Ignore UI subscriber errors during background progress publishing.
            }
        }
    }
}
