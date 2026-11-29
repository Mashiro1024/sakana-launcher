using Sakana.Application;

namespace Sakana.App.ViewModels;

public sealed class ActiveGameProcessViewModel(MinecraftGameProcessStatus status, string? instanceName = null) : ViewModelBase
{
    public Guid InstanceId { get; } = status.InstanceId;
    public DateTimeOffset StartedAtUtc { get; } = status.StartedAtUtc;
    public string TitleText { get; } = string.IsNullOrWhiteSpace(instanceName) ? $"Minecraft {status.VersionId}" : instanceName;
    public string VersionText { get; } = $"Minecraft {status.VersionId}";
    public string ProcessIdText => Services.AppLanguageService.T($"进程 ID {status.ProcessId}");
    public string StartedAtText => Services.AppLanguageService.T($"启动于 {status.StartedAtUtc.ToLocalTime():HH:mm}");
    public string ElapsedTimeText => Services.AppLanguageService.T($"已运行 {FormatElapsed(DateTimeOffset.UtcNow - StartedAtUtc)}");

    public void RefreshElapsed() => OnPropertyChanged(nameof(ElapsedTimeText));

    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        return elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
            : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
    }
}
