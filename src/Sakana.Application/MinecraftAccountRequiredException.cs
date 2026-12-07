namespace Sakana.Application;

public sealed class MinecraftAccountRequiredException(string message, string? playerUuid = null) : InvalidOperationException(message)
{
    public string? PlayerUuid { get; } = playerUuid;
}

public sealed class MinecraftAccountMismatchException() : InvalidOperationException("The signed-in Minecraft account does not match the account bound to this instance.");
