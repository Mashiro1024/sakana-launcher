namespace Sakana.App.Services;

public sealed record InstanceDetailNavArgs(Guid ProfileId, string InitialTab = "overview");

public sealed record DiscoverNavArgs(Guid? TargetProfileId = null, string InitialCategory = "modpack");
