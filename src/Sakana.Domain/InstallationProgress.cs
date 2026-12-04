namespace Sakana.Domain;

public enum InstallationStage
{
    Resolving,
    Downloading,
    Verifying,
    Extracting,
    Completed
}

public enum InstallationDownloadKind
{
    GameFiles,
    JavaRuntime,
    LoaderFiles,
    ModpackFiles,
    Mods
}

public sealed record InstallationProgress(
    Guid InstanceId,
    InstallationStage Stage,
    long BytesDownloaded,
    long TotalBytes,
    int FilesCompleted,
    int FilesTotal,
    string? CurrentFile = null,
    InstallationDownloadKind DownloadKind = InstallationDownloadKind.GameFiles,
    int InstallFilesCompleted = 0,
    int InstallFilesTotal = 0,
    bool InstallFileTotalPending = false)
{
    public double OverallPercentComplete => InstallFileTotalPending ? 0d : InstallFilesTotal > 0
        ? (double)InstallFilesCompleted / InstallFilesTotal * 100d
        : PercentComplete;

    public string StageLabel => Stage switch
    {
        InstallationStage.Resolving when CurrentFile?.StartsWith("安装 ", StringComparison.Ordinal) == true => "正在运行安装器",
        InstallationStage.Resolving => "正在解析版本",
        InstallationStage.Verifying => "正在校验文件",
        InstallationStage.Extracting => CurrentFile is null ? "正在准备原生库" : "正在解压文件",
        InstallationStage.Completed => "安装完成",
        _ => DownloadKind switch
        {
            InstallationDownloadKind.JavaRuntime => "正在下载 Java 运行时",
            InstallationDownloadKind.LoaderFiles => "正在下载加载器文件",
            InstallationDownloadKind.Mods => "正在下载模组",
            InstallationDownloadKind.ModpackFiles => "正在下载整合包文件",
            _ => "正在下载游戏文件"
        }
    };

    public double PercentComplete => TotalBytes <= 0
        ? 0
        : Math.Clamp((double)BytesDownloaded / TotalBytes * 100d, 0d, 100d);
}
