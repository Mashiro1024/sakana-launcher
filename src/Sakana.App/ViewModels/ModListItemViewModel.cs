using Microsoft.UI.Xaml;
using Sakana.App.Services;
using Sakana.Domain;

namespace Sakana.App.ViewModels;

public sealed class ModListItemViewModel : ViewModelBase
{
    private bool _isEnabled;
    private bool _isBusy;

    public ModListItemViewModel(
        MinecraftModFile mod,
        IReadOnlyList<string> missingDeps,
        IReadOnlyList<string> disabledDeps,
        ModrinthTrackedModInfo? trackedInfo,
        ModrinthModUpdate? availableUpdate,
        bool hasDuplicateModId = false)
    {
        Mod = mod;
        _isEnabled = mod.IsEnabled;
        TrackedInfo = trackedInfo;
        AvailableUpdate = availableUpdate;
        HasDuplicateModId = hasDuplicateModId;

        var title = string.IsNullOrWhiteSpace(mod.Version) ? mod.DisplayName : $"{mod.DisplayName}  v{mod.Version}";
        if (!string.IsNullOrWhiteSpace(mod.Authors))
        {
            title += $" · by {mod.Authors}";
        }
        TitleText = title;

        DescriptionText = mod.Description ?? string.Empty;
        DescriptionVisibility = string.IsNullOrWhiteSpace(mod.Description) ? Visibility.Collapsed : Visibility.Visible;

        DetailsText = string.IsNullOrWhiteSpace(mod.ModId)
            ? $"{mod.FileName} · {PlaytimeFormatter.FormatFileSize(mod.SizeBytes)}"
            : $"{mod.ModId} · {mod.FileName} · {PlaytimeFormatter.FormatFileSize(mod.SizeBytes)}";

        MissingDepsText = missingDeps.Count > 0 ? AppLanguageService.T($"缺少前置：{string.Join(", ", missingDeps.Take(2))}") : string.Empty;
        MissingDepsVisibility = missingDeps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        DisabledDepsText = disabledDeps.Count > 0 ? AppLanguageService.T($"前置已停用：{string.Join(", ", disabledDeps.Take(2))}") : string.Empty;
        DisabledDepsVisibility = disabledDeps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        DuplicateIdVisibility = hasDuplicateModId ? Visibility.Visible : Visibility.Collapsed;

        UpdateBadgeText = availableUpdate is not null ? AppLanguageService.T($"可更新至 {availableUpdate.AvailableRelease.VersionNumber}") : string.Empty;
        UpdateBadgeVisibility = availableUpdate is not null ? Visibility.Visible : Visibility.Collapsed;

        TrackedBadgeVisibility = availableUpdate is null && trackedInfo is not null ? Visibility.Visible : Visibility.Collapsed;

        ExternalUrl = trackedInfo is not null
            ? $"https://modrinth.com/mod/{Uri.EscapeDataString(trackedInfo.ProjectId)}"
            : mod.HomepageUrl;
        ExternalLinkLabel = trackedInfo is not null ? "Modrinth" : AppLanguageService.T("主页");
        ExternalLinkVisibility = !string.IsNullOrWhiteSpace(ExternalUrl) && Uri.TryCreate(ExternalUrl, UriKind.Absolute, out _)
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateButtonVisibility = availableUpdate is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    public MinecraftModFile Mod { get; }
    public ModrinthTrackedModInfo? TrackedInfo { get; }
    public ModrinthModUpdate? AvailableUpdate { get; }
    public bool HasDuplicateModId { get; }

    public string FileName => Mod.FileName;
    public string DisplayName => Mod.DisplayName;
    public string TitleText { get; }
    public string DescriptionText { get; }
    public Visibility DescriptionVisibility { get; }
    public string DetailsText { get; }

    public string MissingDepsText { get; }
    public Visibility MissingDepsVisibility { get; }

    public string DisabledDepsText { get; }
    public Visibility DisabledDepsVisibility { get; }

    public Visibility DuplicateIdVisibility { get; }

    public string UpdateBadgeText { get; }
    public Visibility UpdateBadgeVisibility { get; }
    public Visibility TrackedBadgeVisibility { get; }

    public string? ExternalUrl { get; }
    public string ExternalLinkLabel { get; }
    public Visibility ExternalLinkVisibility { get; }
    public Visibility UpdateButtonVisibility { get; }

    public double TitleOpacity => _isEnabled ? 1.0 : 0.58;

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(TitleOpacity));
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanInteract));
        }
    }

    public bool CanInteract => !_isBusy;
}
