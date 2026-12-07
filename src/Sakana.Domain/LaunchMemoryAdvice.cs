namespace Sakana.Domain;

public readonly record struct SystemMemorySnapshot(long? TotalMb, long? AvailableMb);

/// <summary>One snapshot of memory pressure and the Java heap choices for this launch.</summary>
public sealed record LaunchMemoryAdvice(
    SystemMemorySnapshot SystemMemory,
    long AvailableHeapBudgetMb,
    int RecommendedMaxMemoryMb,
    int? ConfiguredMaxMemoryMb)
{
    public const int MinimumAutomaticHeapMb = 1024;

    public int PlannedMaxMemoryMb => ConfiguredMaxMemoryMb ?? RecommendedMaxMemoryMb;
    public bool IsLowOnMemory => SystemMemory.AvailableMb.HasValue && AvailableHeapBudgetMb < MinimumAutomaticHeapMb;
    public bool NeedsConfirmation => IsLowOnMemory ||
        (SystemMemory.AvailableMb.HasValue && ConfiguredMaxMemoryMb is int requested && requested > AvailableHeapBudgetMb);
    public bool CanUseRecommendation => NeedsConfirmation && !IsLowOnMemory &&
        RecommendedMaxMemoryMb < PlannedMaxMemoryMb;
}

public enum LaunchMemoryDecision
{
    Cancel,
    UseConfigured,
    UseRecommendation
}

public delegate Task<LaunchMemoryDecision> LaunchMemoryConfirmation(
    LaunchMemoryAdvice advice,
    CancellationToken cancellationToken);

public sealed class LaunchMemoryDeclinedException() : OperationCanceledException("The launch was canceled in the memory dialog.");
