namespace Sakana.Application;

/// <summary>Prevents two launcher processes from recovering or writing the same installation at once.</summary>
public static class InstanceInstallationLease
{
    public static FileStream? TryAcquire(string dataDirectory, Guid profileId)
    {
        var directory = Path.Combine(dataDirectory, "install-locks");
        Directory.CreateDirectory(directory);
        try
        {
            return new FileStream(Path.Combine(directory, $"{profileId:N}.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception) when ((exception.HResult & 0xffff) is 11 or 32 or 33)
        {
            return null;
        }
    }
}
