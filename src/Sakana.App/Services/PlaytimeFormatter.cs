using Sakana.Domain;

namespace Sakana.App.Services;

public static class PlaytimeFormatter
{
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return AppLanguageService.T("尚未记录时长");
        }

        if (duration.TotalMinutes < 1)
        {
            return AppLanguageService.T("不足 1 分钟");
        }

        if (duration.TotalHours < 1)
        {
            return AppLanguageService.T($"{Math.Max(1, (int)Math.Round(duration.TotalMinutes))} 分钟");
        }

        if (duration.TotalHours < 100)
        {
            return AppLanguageService.T($"{duration.TotalHours:0.0} 小时");
        }

        return AppLanguageService.T($"{(int)Math.Round(duration.TotalHours):N0} 小时");
    }

    public static string FormatCompactChip(InstancePlaytimeStats? stats)
    {
        if (stats is null || stats.LaunchCount == 0)
        {
            return string.Empty;
        }

        if (stats.TotalPlaytime.TotalMinutes >= 1)
        {
            return AppLanguageService.T($"游玩 {FormatDurationRaw(stats.TotalPlaytime)}");
        }

        return AppLanguageService.T($"启动 {stats.LaunchCount} 次");
    }

    public static string FormatDurationRaw(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return "尚未记录时长";
        if (duration.TotalMinutes < 1) return "不足 1 分钟";
        if (duration.TotalHours < 1) return $"{Math.Max(1, (int)Math.Round(duration.TotalMinutes))} 分钟";
        if (duration.TotalHours < 100) return $"{duration.TotalHours:0.0} 小时";
        return $"{(int)Math.Round(duration.TotalHours):N0} 小时";
    }

    public static string FormatLastPlayed(DateTimeOffset? lastPlayedUtc)
    {
        if (lastPlayedUtc is null)
        {
            return AppLanguageService.T("从未游玩");
        }

        var local = lastPlayedUtc.Value.ToLocalTime();
        var delta = DateTimeOffset.Now - local;
        if (delta.TotalMinutes < 2) return AppLanguageService.T("刚刚");
        if (delta.TotalHours < 1) return AppLanguageService.T($"{(int)delta.TotalMinutes} 分钟前");
        if (delta.TotalDays < 1) return AppLanguageService.T($"{(int)delta.TotalHours} 小时前");
        if (delta.TotalDays < 7) return AppLanguageService.T($"{(int)delta.TotalDays} 天前");
        return local.ToString("yyyy/MM/dd HH:mm");
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }
}
