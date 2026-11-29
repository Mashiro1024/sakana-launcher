using Sakana.Domain;

namespace Sakana.Application;

public interface IMinecraftVersionCatalog
{
    Task<IReadOnlyList<MinecraftGameVersion>> GetReleaseVersionsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MinecraftGameVersion>> GetVersionsAsync(
        bool includeSnapshots = false,
        bool includeHistorical = false,
        CancellationToken cancellationToken = default);
}
