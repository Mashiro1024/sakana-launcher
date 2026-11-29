namespace Sakana.Domain;

/// <summary>Managed world ZIP snapshot stored under Sakana's backups directory.</summary>
public sealed record MinecraftWorldBackupInfo(
    string FileName,
    string WorldFolderName,
    string ArchivePath,
    DateTimeOffset CreatedAtUtc,
    long SizeBytes);
