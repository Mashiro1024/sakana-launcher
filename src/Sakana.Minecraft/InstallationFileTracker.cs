using Sakana.Domain;

namespace Sakana.Minecraft;

// Tracks unique destinations across batches as manifests and installers are resolved.
internal sealed class InstallationFileTracker(IProgress<InstallationProgress>? progress) : IProgress<InstallationProgress>
{
    private readonly object _gate = new();
    private readonly HashSet<string> _planned = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _completed = new(StringComparer.OrdinalIgnoreCase);
    private bool _totalPending = true;

    public void Plan(string rootDirectory, IEnumerable<InstallArtifact> artifacts)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        Plan(artifacts.Select(artifact => Path.GetFullPath(artifact.RelativePath, fullRoot)));
    }

    public void Plan(IEnumerable<string> keys)
    {
        lock (_gate)
        {
            var previousCount = _planned.Count;
            _planned.UnionWith(keys);
            if (_planned.Count != previousCount) _totalPending = true;
        }
    }

    public void CompletePlanning()
    {
        lock (_gate)
        {
            _totalPending = false;
        }
    }

    public void Complete(string key)
    {
        lock (_gate)
        {
            if (_planned.Contains(key)) _completed.Add(key);
        }
    }

    public void Report(InstallationProgress update)
    {
        if (progress is null)
        {
            return;
        }

        int completed;
        int total;
        bool pending;
        lock (_gate)
        {
            completed = _completed.Count;
            total = _planned.Count;
            pending = _totalPending;
        }

        progress.Report(update with
        {
            InstallFilesCompleted = completed,
            InstallFilesTotal = total,
            InstallFileTotalPending = pending
        });
    }
}
