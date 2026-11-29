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

    public void ClearCompleted()
    {
        foreach (var pair in _tasks.ToArray())
        {
            if (pair.Value.State != LauncherDownloadTaskState.Running)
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

        if (_tasks.TryGetValue(taskId, out var task) && task.ProfileId is Guid profileId)
        {
            fallbackCancelProfileInstall(profileId);
            return true;
        }

        return false;
    }

    public void Upsert(LauncherDownloadTask task)
    {
        // Never allow a late asynchronous Running progress event to overwrite a terminal (Completed/Failed/Cancelled) task.
        if (task.State == LauncherDownloadTaskState.Running &&
            _tasks.TryGetValue(task.TaskId, out var current) &&
            current.State != LauncherDownloadTaskState.Running)
        {
            return;
        }

        _tasks[task.TaskId] = task;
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
