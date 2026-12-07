namespace Sakana.App.Services;

public sealed record InstanceDetailNavArgs(Guid ProfileId, string InitialTab = "overview")
{
    internal ClassicLibraryNavArgs? ClassicParent { get; init; }
}

public sealed record DiscoverNavArgs(Guid? TargetProfileId = null, string InitialCategory = "modpack");

internal sealed record ClassicLibraryNavArgs(string? GroupName)
{
    internal string? PendingAction { get; set; }
    internal ClassicLibraryViewState? ViewState { get; set; }
}

internal sealed record ClassicLibraryViewState(Guid? SelectedProfileId, double VerticalOffset, bool Icons);
