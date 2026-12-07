namespace Sakana.Application;

public sealed class MinecraftGameFilesMissingException(string message) : InvalidOperationException(message);

public sealed class MinecraftJavaUnavailableException(int majorVersion, bool canInstall, string message, string? fileName = null, bool canRepair = false)
    : FileNotFoundException(message, fileName)
{
    public int MajorVersion { get; } = majorVersion;
    public bool CanInstall { get; } = canInstall;
    public bool CanRepair { get; } = canRepair;
}

public sealed class MinecraftJavaConfigurationException(int majorVersion, string message) : InvalidOperationException(message)
{
    public int MajorVersion { get; } = majorVersion;
}
