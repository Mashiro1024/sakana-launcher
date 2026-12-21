using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Sakana.App.Controls;
using Sakana.App.Services;
using Sakana.Domain;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Sakana.App.Pages;

public sealed partial class InstanceDetailPage
{
    // ---- TAB 2: Mods Manager ----
    private void SwitchToOverviewForLoader_Click(object sender, RoutedEventArgs e)
    {
        SelectInitialTab("overview");
    }

    private const double WideItemRowWidth = 540;

    private void ModRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid row && row.Children[^1] is ActionWrapPanel actions)
        {
            UpdateItemRowActions(actions, e.NewSize.Width, wideColumn: 2);
        }
    }

    private static void AddResponsiveItemActions(Grid row, ActionWrapPanel actions)
    {
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        const int actionColumn = 1;
        Grid.SetColumn(actions, actionColumn);
        row.Children.Add(actions);
        row.SizeChanged += (_, e) => UpdateItemRowActions(actions, e.NewSize.Width, actionColumn);
    }

    private static void UpdateItemRowActions(FrameworkElement actions, double width, int wideColumn)
    {
        if (width <= 0) return;
        var compact = width < WideItemRowWidth;
        var row = compact ? 1 : 0;
        if (Grid.GetRow(actions) == row) return;
        Grid.SetRow(actions, row);
        Grid.SetColumn(actions, compact ? 0 : wideColumn);
        Grid.SetColumnSpan(actions, compact ? wideColumn + 1 : 1);
        actions.Margin = compact ? new Thickness(0, 8, 0, 0) : new Thickness(0);
    }

    private async Task LoadModsTabAsync()
    {
        if (_profile is null) return;
        if (_profile.LoaderType == MinecraftLoaderType.Vanilla)
        {
            VanillaModsNoticePanel.Visibility = Visibility.Visible;
            ModdedContentPanel.Visibility = Visibility.Collapsed;
            return;
        }

        VanillaModsNoticePanel.Visibility = Visibility.Collapsed;
        ModdedContentPanel.Visibility = Visibility.Visible;
        if (_profile.State != InstanceProfileState.Installed)
        {
            _installedMods = [];
            FilteredMods.Clear();
            ModsHeaderText.Text = "已安装模组";
            ModsEmptyText.Text = "请先安装此实例的游戏核心文件，再管理或下载模组。";
            ModsEmptyText.Visibility = Visibility.Visible;
            DuplicateModsBar.IsOpen = false;
            MissingModDepsBar.IsOpen = false;
            return;
        }

        var generation = ++_modsLoadGeneration;
        var showSpinner = _installedMods.Count == 0;
        if (showSpinner)
        {
            ModsLoadingRing.IsActive = true;
            ModsLoadingPanel.Visibility = Visibility.Visible;
            ModsEmptyText.Visibility = Visibility.Collapsed;
        }

        try
        {
            var modsTask = _launcherService.ListLocalModsAsync(_profile.Id);
            var trackedTask = _launcherService.GetTrackedModrinthModsAsync(_profile.Id);
            await Task.WhenAll(modsTask, trackedTask);
            if (_isUnloaded || generation != _modsLoadGeneration)
            {
                return;
            }

            _installedMods = [.. modsTask.Result];
            _trackedModsByFile = trackedTask.Result.ToDictionary(t => t.FileName, StringComparer.OrdinalIgnoreCase);
            ModsEmptyText.Text = "暂无模组，可点击「下载模组」或拖放 .jar 文件到这里。";
            RenderModsList();
        }
        catch (Exception exception)
        {
            if (!_isUnloaded && generation == _modsLoadGeneration)
            {
                ShowInfoBar(InfoBarSeverity.Error, "读取模组列表失败", exception.Message);
            }
        }
        finally
        {
            if (generation == _modsLoadGeneration)
            {
                ModsLoadingRing.IsActive = false;
                ModsLoadingPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private HashSet<string> BuildInstalledEnabledModIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _installedMods.Where(x => x.IsEnabled))
        {
            AddModAndAliasIds(m, ids);
        }

        return ids;
    }

    private HashSet<string> BuildInstalledDisabledModIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _installedMods.Where(x => !x.IsEnabled))
        {
            AddModAndAliasIds(m, ids);
        }

        return ids;
    }

    private static void AddModAndAliasIds(MinecraftModFile m, HashSet<string> ids)
    {
        if (!string.IsNullOrWhiteSpace(m.ModId))
        {
            ids.Add(m.ModId);
            if (m.ModId.Equals("fabric-api", StringComparison.OrdinalIgnoreCase)) ids.Add("fabric");
            if (m.ModId.Equals("fabric", StringComparison.OrdinalIgnoreCase)) ids.Add("fabric-api");
            if (m.ModId.Equals("cloth-config", StringComparison.OrdinalIgnoreCase)) ids.Add("cloth-config2");
            if (m.ModId.Equals("cloth-config2", StringComparison.OrdinalIgnoreCase)) ids.Add("cloth-config");
        }

        if (m.ProvidedModIds is not null)
        {
            foreach (var provided in m.ProvidedModIds)
            {
                if (!string.IsNullOrWhiteSpace(provided))
                {
                    ids.Add(provided);
                }
            }
        }
    }

    private static (IReadOnlyList<string> Missing, IReadOnlyList<string> Disabled) AnalyzeModDependencies(
        MinecraftModFile mod,
        HashSet<string> enabledModIds,
        HashSet<string> disabledModIds)
    {
        if (!mod.IsEnabled || mod.RequiredDependencies is null || mod.RequiredDependencies.Count == 0)
        {
            return ([], []);
        }

        var missing = new List<string>();
        var disabled = new List<string>();
        foreach (var dep in mod.RequiredDependencies)
        {
            var isSatisfiedByEnabled = enabledModIds.Contains(dep) ||
                                       (dep.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase) && enabledModIds.Contains("fabric-api"));
            if (isSatisfiedByEnabled) continue;

            var isInstalledButDisabled = disabledModIds.Contains(dep) ||
                                         (dep.StartsWith("fabric-", StringComparison.OrdinalIgnoreCase) && disabledModIds.Contains("fabric-api"));
            if (isInstalledButDisabled) disabled.Add(dep);
            else missing.Add(dep);
        }

        return (missing, disabled);
    }

    private HashSet<string> FindDuplicateEnabledModIds()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in _installedMods)
        {
            if (!mod.IsEnabled || string.IsNullOrWhiteSpace(mod.ModId))
            {
                continue;
            }

            counts[mod.ModId] = counts.TryGetValue(mod.ModId, out var c) ? c + 1 : 1;
        }

        return counts.Where(kv => kv.Value > 1).Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void RenderModsList()
    {
        var query = ModsSearchBox.Text?.Trim() ?? string.Empty;
        var filterTag = (ModsFilterCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "all";
        var sortTag = (ModsSortCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "name";

        var enabledCount = _installedMods.Count(m => m.IsEnabled);
        var trackedCount = _installedMods.Count(m => _trackedModsByFile.ContainsKey(m.FileName));
        ModsHeaderText.Text = trackedCount > 0
            ? $"已安装模组（{enabledCount} 启用 / 共 {_installedMods.Count} 个 · 已追踪 {trackedCount} 个）"
            : $"已安装模组（{enabledCount} 启用 / 共 {_installedMods.Count} 个）";

        var duplicateIds = FindDuplicateEnabledModIds();
        if (duplicateIds.Count > 0)
        {
            DuplicateModsBar.Message = $"以下模组 ID 在已启用模组中重复出现：{string.Join("、", duplicateIds.OrderBy(id => id).Take(8))}" +
                (duplicateIds.Count > 8 ? $" 等共 {duplicateIds.Count} 项" : string.Empty) +
                "。建议筛选「前置或冲突」并停用或移除旧版本重复 JAR。";
            DuplicateModsBar.IsOpen = true;
        }
        else
        {
            DuplicateModsBar.IsOpen = false;
        }

        var enabledModIds = BuildInstalledEnabledModIds();
        var disabledModIds = BuildInstalledDisabledModIds();
        var allMissingDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allDisabledDeps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var depAnalysis = new Dictionary<string, (IReadOnlyList<string> Missing, IReadOnlyList<string> Disabled)>(_installedMods.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var m in _installedMods)
        {
            var analysis = AnalyzeModDependencies(m, enabledModIds, disabledModIds);
            depAnalysis[m.FileName] = analysis;
            foreach (var dep in analysis.Missing) allMissingDeps.Add(dep);
            foreach (var dep in analysis.Disabled) allDisabledDeps.Add(dep);
        }

        _currentUnmetDependencyIds = allMissingDeps.Concat(allDisabledDeps).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (_currentUnmetDependencyIds.Count > 0)
        {
            var segments = new List<string>();
            if (allMissingDeps.Count > 0)
            {
                segments.Add($"缺失 {allMissingDeps.Count} 项：{string.Join("、", allMissingDeps.Take(6))}" +
                    (allMissingDeps.Count > 6 ? " 等" : string.Empty));
            }

            if (allDisabledDeps.Count > 0)
            {
                segments.Add($"已安装但已停用 {allDisabledDeps.Count} 项：{string.Join("、", allDisabledDeps.Take(4))}" +
                    (allDisabledDeps.Count > 4 ? " 等" : string.Empty));
            }

            MissingModDepsBar.Message = string.Join("；", segments);
            AutoFixModDepsButton.Content = allMissingDeps.Count > 0
                ? (allDisabledDeps.Count > 0 ? "一键启用并补装前置" : "一键补装前置")
                : "一键启用前置";
            MissingModDepsBar.IsOpen = true;
        }
        else
        {
            MissingModDepsBar.IsOpen = false;
        }

        IEnumerable<MinecraftModFile> seq = _installedMods;
        if (!string.IsNullOrWhiteSpace(query))
        {
            seq = seq.Where(m =>
                m.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                m.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(m.ModId) && m.ModId.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(m.Authors) && m.Authors.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }

        seq = filterTag switch
        {
            "enabled" => seq.Where(m => m.IsEnabled),
            "disabled" => seq.Where(m => !m.IsEnabled),
            "updates" => seq.Where(m => _availableModUpdates.ContainsKey(m.FileName)),
            "issues" => seq.Where(m =>
                (m.IsEnabled && !string.IsNullOrWhiteSpace(m.ModId) && duplicateIds.Contains(m.ModId)) ||
                depAnalysis[m.FileName].Missing.Count > 0 ||
                depAnalysis[m.FileName].Disabled.Count > 0),
            _ => seq
        };

        seq = sortTag switch
        {
            "size" => seq.OrderByDescending(m => m.SizeBytes).ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            "status" => seq.OrderByDescending(m => m.IsEnabled)
                           .ThenByDescending(m => _availableModUpdates.ContainsKey(m.FileName))
                           .ThenBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            _ => seq.OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.FileName, StringComparer.CurrentCultureIgnoreCase)
        };

        var filtered = seq.ToArray();
        ModsEmptyText.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllModsButton.Visibility = _availableModUpdates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAllModsButton.Content = $"批量更新（{_availableModUpdates.Count}）…";

        FilteredMods.Clear();
        foreach (var mod in filtered)
        {
            var (missing, disabled) = depAnalysis[mod.FileName];
            _trackedModsByFile.TryGetValue(mod.FileName, out var trackedInfo);
            _availableModUpdates.TryGetValue(mod.FileName, out var update);
            var hasDuplicate = mod.IsEnabled && !string.IsNullOrWhiteSpace(mod.ModId) && duplicateIds.Contains(mod.ModId);
            FilteredMods.Add(new ViewModels.ModListItemViewModel(mod, missing, disabled, trackedInfo, update, hasDuplicate));
        }
    }

    private async void ModItemToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_profile is null || sender is not ToggleSwitch { Tag: ViewModels.ModListItemViewModel item } toggle)
        {
            return;
        }

        // Guard against container recycling firing Toggled when IsOn is synced to the recycled item's state.
        if (toggle.IsOn == item.IsEnabled)
        {
            return;
        }

        var targetEnabled = toggle.IsOn;
        item.IsBusy = true;
        try
        {
            await _launcherService.SetLocalModEnabledAsync(_profile.Id, item.FileName, targetEnabled);
            item.IsEnabled = targetEnabled;
            var idx = _installedMods.FindIndex(m => string.Equals(m.FileName, item.FileName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _installedMods[idx] = _installedMods[idx] with { IsEnabled = targetEnabled };
            }

            // Recompute header counts, conflicts & missing deps without re-scanning all JARs from disk.
            RenderModsList();
        }
        catch (Exception ex)
        {
            toggle.IsOn = item.IsEnabled;
            ShowInfoBar(InfoBarSeverity.Error, "切换模组状态失败", ex.Message);
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    private async void ModItemLink_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ViewModels.ModListItemViewModel { ExternalUrl: string url } } &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            try { await Windows.System.Launcher.LaunchUriAsync(uri); } catch { }
        }
    }

    private async void ModItemDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ViewModels.ModListItemViewModel item } || XamlRoot is null)
        {
            return;
        }

        var mod = item.Mod;
        var enabledModIds = BuildInstalledEnabledModIds();
        var disabledModIds = BuildInstalledDisabledModIds();
        var (missing, disabled) = AnalyzeModDependencies(mod, enabledModIds, disabledModIds);

        var body = new StackPanel { Spacing = 10, MinWidth = 420, MaxWidth = 540 };
        body.Children.Add(new TextBlock
        {
            Text = $"{mod.FileName} · {PlaytimeFormatter.FormatFileSize(mod.SizeBytes)} · {(mod.IsEnabled ? "已启用" : "已停用")}",
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap
        });

        var metaLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(mod.ModId)) metaLines.Add($"模组 ID：{mod.ModId}");
        if (!string.IsNullOrWhiteSpace(mod.Version)) metaLines.Add($"版本：{mod.Version}");
        if (!string.IsNullOrWhiteSpace(mod.Authors)) metaLines.Add($"作者：{mod.Authors}");
        if (item.TrackedInfo is not null) metaLines.Add($"Modrinth 项目 ID：{item.TrackedInfo.ProjectId}");
        if (metaLines.Count > 0)
        {
            body.Children.Add(new TextBlock { Text = string.Join("\n", metaLines), FontSize = 13, TextWrapping = TextWrapping.Wrap });
        }

        if (!string.IsNullOrWhiteSpace(mod.Description))
        {
            body.Children.Add(new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = ClassicAppearance.CornerRadius(8),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                Child = new TextBlock { Text = mod.Description, FontSize = 13, TextWrapping = TextWrapping.Wrap }
            });
        }

        if (mod.RequiredDependencies is { Count: > 0 })
        {
            var depSummary = mod.RequiredDependencies.Select(d =>
                missing.Contains(d, StringComparer.OrdinalIgnoreCase) ? $"✕ {d}（缺失）" :
                disabled.Contains(d, StringComparer.OrdinalIgnoreCase) ? $"⚠ {d}（已停用）" :
                $"✓ {d}");
            body.Children.Add(new TextBlock
            {
                Text = "必需前置：" + string.Join("，", depSummary),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushHelper.GetBrush(this, missing.Count > 0 || disabled.Count > 0 ? "SakanaWarningBrush" : "SakanaMutedBrush")
            });
        }

        if (mod.ProvidedModIds is { Count: > 0 })
        {
            body.Children.Add(new TextBlock
            {
                Text = $"内嵌提供 ID（Jar-in-Jar / Provides）：{string.Join(", ", mod.ProvidedModIds.Take(16))}" +
                       (mod.ProvidedModIds.Count > 16 ? $" 等共 {mod.ProvidedModIds.Count} 项" : string.Empty),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
            });
        }

        var dialog = new ContentDialog
        {
            Title = mod.DisplayName,
            Content = new ScrollViewer { Content = body, MaxHeight = 460 },
            CloseButtonText = "关闭"
        };
        if (!string.IsNullOrWhiteSpace(item.ExternalUrl) && Uri.TryCreate(item.ExternalUrl, UriKind.Absolute, out var extUri))
        {
            dialog.PrimaryButtonText = item.ExternalLinkLabel == "Modrinth" ? "打开 Modrinth 页面" : "打开项目主页";
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot, waitIfBusy: true) == ContentDialogResult.Primary)
            {
                try { await Windows.System.Launcher.LaunchUriAsync(extUri); } catch { }
            }
        }
        else
        {
            await DialogHelper.ShowSafeAsync(dialog, XamlRoot, waitIfBusy: true);
        }
    }

    private async void ModItemUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || sender is not Button { Tag: ViewModels.ModListItemViewModel { AvailableUpdate: ModrinthModUpdate modUpdate } item })
        {
            return;
        }

        item.IsBusy = true;
        try
        {
            await _launcherService.UpdateInstalledModAsync(_profile.Id, item.FileName, modUpdate.AvailableRelease.VersionId);
            _availableModUpdates.Remove(item.FileName);
            await LoadModsTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "模组已更新", AppLanguageService.Format("已将「{0}」更新至 {1}。", item.DisplayName, modUpdate.AvailableRelease.VersionNumber));
        }
        catch (Exception ex)
        {
            item.IsBusy = false;
            ShowInfoBar(InfoBarSeverity.Error, "更新模组失败", ex.Message);
        }
    }

    private async void ModItemRemove_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || sender is not Button { Tag: ViewModels.ModListItemViewModel item })
        {
            return;
        }

        item.IsBusy = true;
        try
        {
            await _launcherService.RemoveLocalModAsync(_profile.Id, item.FileName);
            _availableModUpdates.Remove(item.FileName);
            _installedMods.RemoveAll(m => string.Equals(m.FileName, item.FileName, StringComparison.OrdinalIgnoreCase));
            RenderModsList();
        }
        catch (Exception ex)
        {
            item.IsBusy = false;
            ShowInfoBar(InfoBarSeverity.Error, "移除模组失败", ex.Message);
        }
    }

    private void ModsSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _modsSearchDebounceTimer.Stop();
        _modsSearchDebounceTimer.Start();
    }

    private void ModsFilterOrSort_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && _profile is not null && ModsPanel.Visibility == Visibility.Visible)
        {
            RenderModsList();
        }
    }

    private void DiscoverModsForInstance_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is not null)
        {
            App.CurrentApp.RequestNavigation("discover", new DiscoverNavArgs(_profile.Id, "mod"));
        }
    }

    private async void ImportLocalMods_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".jar");
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            var result = await _launcherService.ImportLocalModsAsync(_profile.Id, files.Select(f => f.Path).ToArray());
            await LoadModsTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "本地模组导入完成", AppLanguageService.Format("成功导入 {0} 个，跳过重复 {1} 个。", result.ImportedCount, result.SkippedDuplicateCount));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导入模组失败", ex.Message);
        }
    }

    private void OpenModsFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var dir = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile), "game", "mods");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }

    private async void EnableAllMods_Click(object sender, RoutedEventArgs e) => await SetAllModsEnabledAsync(true);

    private async void DisableAllMods_Click(object sender, RoutedEventArgs e) => await SetAllModsEnabledAsync(false);

    private async Task SetAllModsEnabledAsync(bool enable)
    {
        if (_profile is null) return;
        var targets = _installedMods.Where(m => m.IsEnabled != enable).ToArray();
        if (targets.Length == 0) return;

        var changed = 0;
        foreach (var mod in targets)
        {
            try
            {
                await _launcherService.SetLocalModEnabledAsync(_profile.Id, mod.FileName, enable);
                changed++;
            }
            catch
            {
            }
        }

        await LoadModsTabAsync();
        ShowInfoBar(InfoBarSeverity.Success, enable ? "已批量启用模组" : "已批量停用模组", AppLanguageService.Format("共更新 {0} 个模组状态。", changed));
    }

    private async void IdentifyMods_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            IdentifyModsButton.IsEnabled = false;
            IdentifyModsButton.Content = "正在反查…";
            var res = await _launcherService.IdentifyLocalModsOnModrinthAsync(_profile.Id);
            await LoadModsTabAsync();
            if (res.ScannedCount == 0)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "没有可反查的本地模组", "当前 mods 目录为空。");
                return;
            }

            var severity = res.NewlyIdentifiedCount > 0 || res.AlreadyTrackedCount > 0
                ? InfoBarSeverity.Success
                : InfoBarSeverity.Informational;
            ShowInfoBar(
                severity,
                res.NewlyIdentifiedCount > 0
                    ? AppLanguageService.Format("已新识别 {0} 个 Modrinth 模组", res.NewlyIdentifiedCount)
                    : "本地模组 Modrinth 反查完成",
                AppLanguageService.Format("共扫描 {0} 个 JAR：已有追踪 {1} 个、本次新增追踪 {2} 个、未在 Modrinth 匹配 {3} 个。现可直接点击「检查更新」。", res.ScannedCount, res.AlreadyTrackedCount, res.NewlyIdentifiedCount, res.UnmatchedCount));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "反查 Modrinth 追踪失败", ex.Message);
        }
        finally
        {
            IdentifyModsButton.IsEnabled = true;
            IdentifyModsButton.Content = "反查追踪";
        }
    }

    private async void AutoFixModDeps_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _currentUnmetDependencyIds.Count == 0) return;
        var targets = _currentUnmetDependencyIds.ToArray();
        try
        {
            AutoFixModDepsButton.IsEnabled = false;
            AutoFixModDepsButton.Content = "正在补装前置…";
            var res = await _launcherService.ResolveAndInstallMissingModDependenciesAsync(_profile.Id, targets);
            await LoadModsTabAsync();

            var parts = new List<string>();
            if (res.InstalledFileNames.Count > 0)
            {
                parts.Add(AppLanguageService.Format("已从 Modrinth 安装 {0} 个前置文件", res.InstalledFileNames.Count));
            }

            if (res.EnabledFileNames.Count > 0)
            {
                parts.Add(AppLanguageService.Format("已自动启用 {0} 个停用前置", res.EnabledFileNames.Count));
            }

            if (res.Unresolved.Count > 0)
            {
                parts.Add(AppLanguageService.Format("仍有 {0} 项未自动匹配（{1}），可能为私有或非 Modrinth 模组", res.Unresolved.Count, string.Join(", ", res.Unresolved.Take(4).Select(u => u.ModId))));
            }

            var severity = res.Unresolved.Count == 0
                ? InfoBarSeverity.Success
                : (res.InstalledFileNames.Count + res.EnabledFileNames.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational);
            ShowInfoBar(
                severity,
                res.Unresolved.Count == 0 ? "前置模组已全部就绪" : "前置模组补装完成（部分需手动处理）",
                parts.Count > 0 ? string.Join(" · ", parts) : "未检测到需要改动的前置模组。");
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "一键补装前置失败", ex.Message);
        }
        finally
        {
            AutoFixModDepsButton.IsEnabled = true;
            if (AutoFixModDepsButton.Content as string == "正在补装前置…")
            {
                AutoFixModDepsButton.Content = "一键补装前置";
            }
        }
    }

    private async void CheckModUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            CheckModUpdatesButton.IsEnabled = false;
            CheckModUpdatesButton.Content = "正在检查…";
            var updates = await _launcherService.CheckInstalledModUpdatesAsync(_profile.Id);
            var tracked = await _launcherService.GetTrackedModrinthModsAsync(_profile.Id);
            _trackedModsByFile = tracked.ToDictionary(t => t.FileName, StringComparer.OrdinalIgnoreCase);
            _availableModUpdates.Clear();
            foreach (var u in updates)
            {
                _availableModUpdates[u.FileName] = u;
            }

            RenderModsList();
            ShowInfoBar(
                updates.Count > 0 ? InfoBarSeverity.Informational : InfoBarSeverity.Success,
                updates.Count > 0 ? AppLanguageService.Format("发现 {0} 个模组可更新", updates.Count) : "所有已追踪模组均为最新兼容版本",
                updates.Count > 0
                    ? AppLanguageService.Format("已追踪 {0} 个模组；可单独更新或点击「一键全部更新」。", _trackedModsByFile.Count)
                    : AppLanguageService.Format("已自动匹配并追踪 {0} 个模组，未在 Modrinth 上找到更新版本。", _trackedModsByFile.Count));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "检查更新失败", ex.Message);
        }
        finally
        {
            CheckModUpdatesButton.IsEnabled = true;
            CheckModUpdatesButton.Content = "检查更新";
        }
    }

    private async void UpdateAllMods_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _availableModUpdates.Count == 0 || XamlRoot is null) return;
        var candidates = _availableModUpdates.Values
            .OrderBy(u => u.FileName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        // Let the player preview version diffs and select which mods to update before touching disk.
        var listPanel = new StackPanel { Spacing = 6 };
        var checkMap = new List<(CheckBox Box, ModrinthModUpdate Update)>(candidates.Length);
        var modsByFile = _installedMods.ToDictionary(m => m.FileName, StringComparer.OrdinalIgnoreCase);
        foreach (var item in candidates)
        {
            modsByFile.TryGetValue(item.FileName, out var local);
            var displayName = local?.DisplayName ?? Path.GetFileNameWithoutExtension(item.FileName);
            var fromVersion = !string.IsNullOrWhiteSpace(item.CurrentVersionNumber)
                ? item.CurrentVersionNumber
                : (local?.Version ?? "当前版本");
            var cb = new CheckBox
            {
                IsChecked = true,
                Content = $"{displayName}（{fromVersion} → {item.AvailableRelease.VersionNumber}）",
                MinWidth = 0
            };
            checkMap.Add((cb, item));
            listPanel.Children.Add(cb);
        }

        var dialog = new ContentDialog
        {
            Title = $"选择要更新的模组（共 {candidates.Length} 个）",
            Content = new ScrollViewer
            {
                MaxHeight = 380,
                MinWidth = 440,
                Content = listPanel
            },
            PrimaryButtonText = "开始更新所选",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot, waitIfBusy: true) != ContentDialogResult.Primary)
        {
            return;
        }

        var selected = checkMap.Where(x => x.Box.IsChecked == true).Select(x => x.Update).ToArray();
        if (selected.Length == 0)
        {
            return;
        }

        try
        {
            UpdateAllModsButton.IsEnabled = false;
            var updated = 0;
            var failed = 0;
            foreach (var item in selected)
            {
                try
                {
                    await _launcherService.UpdateInstalledModAsync(_profile.Id, item.FileName, item.AvailableRelease.VersionId);
                    _availableModUpdates.Remove(item.FileName);
                    updated++;
                }
                catch
                {
                    failed++;
                }
            }

            await LoadModsTabAsync();
            ShowInfoBar(
                failed == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                "批量更新模组完成",
                failed == 0 ? AppLanguageService.Format("已成功更新 {0} 个模组。", updated) : AppLanguageService.Format("已更新 {0} 个模组，{1} 个失败。", updated, failed));
        }
        finally
        {
            UpdateAllModsButton.IsEnabled = true;
        }
    }

    private async void RefreshMods_Click(object sender, RoutedEventArgs e) => await LoadModsTabAsync();

    private void FilterDuplicateMods_Click(object sender, RoutedEventArgs e)
    {
        var issuesItem = ModsFilterCombo.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, "issues", StringComparison.Ordinal));
        if (issuesItem is not null)
        {
            ModsFilterCombo.SelectedItem = issuesItem;
        }
    }

    private async void ExportModList_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || _installedMods.Count == 0)
        {
            ShowInfoBar(InfoBarSeverity.Informational, "暂无可导出的模组", "当前实例尚未安装模组。");
            return;
        }

        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileSavePicker(windowId);
            picker.FileTypeChoices.Add("Markdown 模组清单", [".md"]);
            picker.FileTypeChoices.Add("纯文本模组清单", [".txt"]);
            picker.SuggestedFileName = $"{_profile.Name}-mods";
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var isMarkdown = file.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            var sb = new System.Text.StringBuilder();
            var enabled = _installedMods.Count(m => m.IsEnabled);
            if (isMarkdown)
            {
                sb.AppendLine($"# {_profile.Name} — 模组清单");
                sb.AppendLine();
                sb.AppendLine($"- **Minecraft**: {_profile.VersionId} ({_profile.LoaderType} {_profile.LoaderVersion})");
                sb.AppendLine($"- **统计**: {enabled} 启用 / 共 {_installedMods.Count} 个");
                sb.AppendLine($"- **导出时间**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
                sb.AppendLine();
                sb.AppendLine("| 状态 | 名称 | 版本 | Mod ID | 作者 | 文件名 |");
                sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
                foreach (var mod in _installedMods)
                {
                    var nameCell = _trackedModsByFile.TryGetValue(mod.FileName, out var tr)
                        ? $"[{mod.DisplayName}](https://modrinth.com/mod/{Uri.EscapeDataString(tr.ProjectId)})"
                        : mod.DisplayName;
                    sb.AppendLine($"| {(mod.IsEnabled ? "启用" : "停用")} | {nameCell.Replace("|", "\\|")} | {(mod.Version ?? "-").Replace("|", "\\|")} | {(mod.ModId ?? "-").Replace("|", "\\|")} | {(mod.Authors ?? "-").Replace("|", "\\|")} | `{mod.FileName}` |");
                }
            }
            else
            {
                sb.AppendLine($"{_profile.Name} ({_profile.VersionId} / {_profile.LoaderType} {_profile.LoaderVersion}) — {enabled}/{_installedMods.Count} enabled");
                sb.AppendLine(new string('-', 72));
                foreach (var mod in _installedMods)
                {
                    var state = mod.IsEnabled ? "[ON ]" : "[OFF]";
                    var ver = string.IsNullOrWhiteSpace(mod.Version) ? "" : $" v{mod.Version}";
                    var id = string.IsNullOrWhiteSpace(mod.ModId) ? "" : $" ({mod.ModId})";
                    sb.AppendLine($"{state} {mod.DisplayName}{ver}{id} — {mod.FileName}");
                }
            }

            await File.WriteAllTextAsync(file.Path, sb.ToString(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            ShowInfoBar(InfoBarSeverity.Success, "模组清单已导出", AppLanguageService.Format("已导出 {0} 条模组信息至 {1}。", _installedMods.Count, Path.GetFileName(file.Path)));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导出模组清单失败", ex.Message);
        }
    }

    private void ModsPanel_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "拖放 .jar 安装到此实例";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void ModsPanel_Drop(object sender, DragEventArgs e)
    {
        if (_profile is null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var jarPaths = items.OfType<StorageFile>()
                .Where(f => f.FileType.Equals(".jar", StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Path)
                .ToArray();
            if (jarPaths.Length == 0) return;

            var result = await _launcherService.ImportLocalModsAsync(_profile.Id, jarPaths);
            await LoadModsTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "拖放安装模组完成", AppLanguageService.Format("成功导入 {0} 个，跳过重复 {1} 个。", result.ImportedCount, result.SkippedDuplicateCount));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "拖放导入失败", ex.Message);
        }
    }

    // ---- TAB 3: Packs Manager ----
    private MinecraftLocalPackKind GetSelectedPackKind()
    {
        var tag = (PackKindComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "ResourcePack";
        return Enum.TryParse<MinecraftLocalPackKind>(tag, out var kind) ? kind : MinecraftLocalPackKind.ResourcePack;
    }

    private async Task LoadPacksTabAsync()
    {
        if (_profile is null || _isUnloaded) return;
        var generation = ++_packsLoadGeneration;
        var kind = GetSelectedPackKind();
        AppearancePresetsButton.Visibility = kind is MinecraftLocalPackKind.ResourcePack or MinecraftLocalPackKind.ShaderPack
            ? Visibility.Visible
            : Visibility.Collapsed;
        AppearancePresetsButton.IsEnabled = _profile.State == InstanceProfileState.Installed;
        PackWorldComboBox.Visibility = kind == MinecraftLocalPackKind.DataPack ? Visibility.Visible : Visibility.Collapsed;

        try
        {
            string? worldName = null;
            if (kind == MinecraftLocalPackKind.DataPack)
            {
                var worlds = await _launcherService.ListMinecraftWorldsAsync(_profile.Id);
                if (_isUnloaded || generation != _packsLoadGeneration) return;
                var currentWorld = PackWorldComboBox.SelectedItem as string;
                _suppressPackWorldSelection = true;
                try
                {
                    PackWorldComboBox.ItemsSource = worlds;
                    worldName = currentWorld is not null && worlds.Contains(currentWorld)
                        ? currentWorld
                        : worlds.FirstOrDefault();
                    PackWorldComboBox.SelectedItem = worldName;
                }
                finally
                {
                    _suppressPackWorldSelection = false;
                }

                if (worldName is null)
                {
                    PacksListPanel.Children.Clear();
                    PacksEmptyText.Text = AppLanguageService.T("需要先创建至少一个单人世界，才能管理世界数据包。");
                    PacksEmptyText.Visibility = Visibility.Visible;
                    return;
                }
            }

            var packs = await _launcherService.ListLocalPacksAsync(_profile.Id, kind, worldName);
            if (_isUnloaded || generation != _packsLoadGeneration) return;
            PacksListPanel.Children.Clear();
            PacksEmptyText.Text = AppLanguageService.T("暂无内容包，可点击「在线下载」或拖放 .zip 到此处。");
            PacksEmptyText.Visibility = packs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var pack in packs)
            {
                PacksListPanel.Children.Add(BuildPackRow(pack, kind, worldName));
            }
        }
        catch (Exception ex)
        {
            if (_isUnloaded || generation != _packsLoadGeneration) return;
            PacksListPanel.Children.Clear();
            PacksEmptyText.Visibility = Visibility.Collapsed;
            ShowInfoBar(InfoBarSeverity.Error, "读取内容包失败", ex.Message);
        }
    }

    private Border BuildPackRow(MinecraftLocalPack pack, MinecraftLocalPackKind kind, string? worldName)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var toggle = new ToggleSwitch { IsOn = pack.IsEnabled, OnContent = string.Empty, OffContent = string.Empty, MinWidth = 44 };
        toggle.Toggled += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                await _launcherService.SetLocalPackEnabledAsync(_profile.Id, kind, pack.FileName, toggle.IsOn, worldName);
                await LoadPacksTabAsync();
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "切换内容包失败", ex.Message);
                await LoadPacksTabAsync();
            }
        };
        grid.Children.Add(toggle);

        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock { Text = pack.DisplayName, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush") });
        info.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(pack.Details)
                ? $"{pack.FileName} · {PlaytimeFormatter.FormatFileSize(pack.SizeBytes)}"
                : $"{pack.Details} · {PlaytimeFormatter.FormatFileSize(pack.SizeBytes)}",
            FontSize = 11,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var removeBtn = new Button { Content = AppLanguageService.T("移除"), MinWidth = 64, Height = 32, Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        removeBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                await _launcherService.RemoveLocalPackAsync(_profile.Id, kind, pack.FileName, worldName);
                await LoadPacksTabAsync();
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "移除内容包失败", ex.Message);
            }
        };
        Grid.SetColumn(removeBtn, 2);
        grid.Children.Add(removeBtn);

        return new Border
        {
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            Child = grid
        };
    }

    private async void PackKindComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && PacksPanel.Visibility == Visibility.Visible)
        {
            await LoadPacksTabAsync();
        }
    }

    private async void PackWorldComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded && !_suppressPackWorldSelection && PacksPanel.Visibility == Visibility.Visible)
        {
            await LoadPacksTabAsync();
        }
    }

    private void DiscoverPacksForInstance_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var cat = GetSelectedPackKind() switch
        {
            MinecraftLocalPackKind.ShaderPack => "shader",
            MinecraftLocalPackKind.DataPack => "datapack",
            _ => "resourcepack"
        };
        App.CurrentApp.RequestNavigation("discover", new DiscoverNavArgs(_profile.Id, cat));
    }

    private async void ImportLocalPacks_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var kind = GetSelectedPackKind();
            var worldName = kind == MinecraftLocalPackKind.DataPack ? PackWorldComboBox.SelectedItem as string : null;
            if (kind == MinecraftLocalPackKind.DataPack && string.IsNullOrWhiteSpace(worldName))
            {
                ShowInfoBar(InfoBarSeverity.Warning, "暂无目标世界", "该实例尚未创建世界存档，请先进入游戏创建世界后再导入数据包。");
                return;
            }

            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".zip");
            var files = await picker.PickMultipleFilesAsync();
            if (files is null || files.Count == 0) return;

            var res = await _launcherService.ImportLocalPacksAsync(_profile.Id, kind, files.Select(f => f.Path).ToArray(), worldName);
            await LoadPacksTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "导入内容包完成", AppLanguageService.Format("成功导入 {0} 个，跳过重复 {1} 个。", res.ImportedCount, res.SkippedDuplicateCount));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导入内容包失败", ex.Message);
        }
    }

    private void OpenPacksFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var kind = GetSelectedPackKind();
        if (kind == MinecraftLocalPackKind.DataPack && string.IsNullOrWhiteSpace(PackWorldComboBox.SelectedItem as string))
        {
            ShowInfoBar(InfoBarSeverity.Warning, "暂无目标世界", "该实例尚未创建世界存档，没有可打开的数据包目录。");
            return;
        }

        var gameDir = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile), "game");
        var folder = kind switch
        {
            MinecraftLocalPackKind.ShaderPack => Path.Combine(gameDir, "shaderpacks"),
            MinecraftLocalPackKind.DataPack => Path.Combine(gameDir, "saves", (PackWorldComboBox.SelectedItem as string)!, "datapacks"),
            _ => Path.Combine(gameDir, "resourcepacks")
        };
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }

    private async void RefreshPacks_Click(object sender, RoutedEventArgs e) => await LoadPacksTabAsync();

    private void PacksPanel_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "拖放 .zip 导入内容包";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void PacksPanel_Drop(object sender, DragEventArgs e)
    {
        if (_profile is null || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>()
                .Where(f => f.FileType.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Path)
                .ToArray();
            if (paths.Length == 0) return;

            var kind = GetSelectedPackKind();
            var worldName = kind == MinecraftLocalPackKind.DataPack ? PackWorldComboBox.SelectedItem as string : null;
            var res = await _launcherService.ImportLocalPacksAsync(_profile.Id, kind, paths, worldName);
            await LoadPacksTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "拖放导入内容包完成", AppLanguageService.Format("成功导入 {0} 个，跳过重复 {1} 个。", res.ImportedCount, res.SkippedDuplicateCount));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "拖放导入失败", ex.Message);
        }
    }

    // ---- TAB 4: Worlds & Servers ----
    private async Task LoadWorldsAndServersTabAsync()
    {
        if (_profile is null) return;
        try
        {
            var worlds = await _launcherService.ListMinecraftWorldDetailsAsync(_profile.Id);
            WorldsListPanel.Children.Clear();
            WorldsEmptyText.Visibility = worlds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var world in worlds)
            {
                WorldsListPanel.Children.Add(BuildWorldRow(world));
            }

            var servers = await _launcherService.ListServerBookmarksAsync(_profile.Id);
            ServersListPanel.Children.Clear();
            ServersEmptyText.Visibility = servers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var srv in servers)
            {
                ServersListPanel.Children.Add(BuildServerRow(srv));
            }
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "读取世界与服务器失败", ex.Message);
        }
    }

    private Border BuildWorldRow(MinecraftWorldSummary world)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 3 };
        var title = world.IsHardcore ? $"{world.DisplayName}（极限模式）" : world.DisplayName;
        info.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush") });
        var subtitleParts = new List<string> { world.GameModeLabel, world.DifficultyLabel, PlaytimeFormatter.FormatFileSize(world.SizeBytes) };
        if (!string.IsNullOrWhiteSpace(world.MinecraftVersion)) subtitleParts.Add($"MC {world.MinecraftVersion}");
        if (world.LastPlayedUtc is not null) subtitleParts.Add($"上次游玩：{PlaytimeFormatter.FormatLastPlayed(world.LastPlayedUtc)}");
        info.Children.Add(new TextBlock { Text = string.Join(" · ", subtitleParts), TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") });
        grid.Children.Add(info);

        var actions = new ActionWrapPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (_supportsQuickPlay && _profile?.State == InstanceProfileState.Installed)
        {
            var playBtn = new Button { Content = "直连进入", Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SakanaPrimaryButtonStyle"] };
            playBtn.Click += async (_, _) => await LaunchWithQuickPlayAsync(new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.SingleplayerWorld, world.FolderName), world.DisplayName);
            actions.Children.Add(playBtn);
        }

        var backupBtn = new Button { Content = "立即备份" };
        backupBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                var infoResult = await _launcherService.CreateManagedWorldBackupAsync(_profile.Id, world.FolderName);
                ShowInfoBar(InfoBarSeverity.Success, "世界备份已创建", AppLanguageService.Format("已保存备份：{0}（{1}）。", infoResult.FileName, PlaytimeFormatter.FormatFileSize(infoResult.SizeBytes)));
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "备份失败", ex.Message);
            }
        };
        actions.Children.Add(backupBtn);

        var restoreBtn = new Button { Content = "备份历史" };
        restoreBtn.Click += async (_, _) => await ShowWorldBackupsDialogAsync(world);
        actions.Children.Add(restoreBtn);

        var deleteBtn = new Button { Content = "删除", Width = 58, Height = 32, Padding = new Thickness(0) };
        deleteBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                var confirm = new ContentDialog
                {
                    Title = "删除单人世界？",
                    Content = $"确定要永久删除世界「{world.DisplayName}」吗？建议删除前先创建备份。",
                    PrimaryButtonText = "永久删除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await DialogHelper.ShowSafeAsync(confirm, XamlRoot) != ContentDialogResult.Primary) return;

                await _launcherService.DeleteMinecraftWorldAsync(_profile.Id, world.FolderName);
                await LoadWorldsAndServersTabAsync();
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "删除世界失败", ex.Message);
            }
        };
        actions.Children.Add(deleteBtn);

        AddResponsiveItemActions(grid, actions);

        return new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            Child = grid
        };
    }

    private async Task ShowWorldBackupsDialogAsync(MinecraftWorldSummary world)
    {
        if (_profile is null) return;
        try
        {
            var backups = await _launcherService.ListManagedWorldBackupsAsync(_profile.Id, world.FolderName);
            var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
            if (backups.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = "该世界还没有创建过托管备份。", Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") });
            }
            else
            {
                var combo = new ComboBox { Header = "选择要恢复的备份点", HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var b in backups)
                {
                    combo.Items.Add(new ComboBoxItem
                    {
                        Content = $"{b.CreatedAtUtc.ToLocalTime():yyyy/MM/dd HH:mm:ss} · {PlaytimeFormatter.FormatFileSize(b.SizeBytes)}",
                        Tag = b
                    });
                }

                combo.SelectedIndex = 0;
                var safeBackupCheck = new CheckBox { Content = "恢复前自动先备份当前存档（推荐）", IsChecked = true };
                panel.Children.Add(combo);
                panel.Children.Add(safeBackupCheck);

                var dialog = new ContentDialog
                {
                    Title = $"恢复世界备份 · {world.DisplayName}",
                    Content = panel,
                    PrimaryButtonText = "恢复此备份",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) == ContentDialogResult.Primary &&
                    combo.SelectedItem is ComboBoxItem { Tag: MinecraftWorldBackupInfo selectedBackup })
                {
                    await _launcherService.RestoreManagedWorldBackupAsync(_profile.Id, selectedBackup.FileName, world.FolderName, safeBackupCheck.IsChecked == true);
                    await LoadWorldsAndServersTabAsync();
                    ShowInfoBar(InfoBarSeverity.Success, "世界已恢复", AppLanguageService.Format("已将「{0}」恢复至所选备份点。", world.DisplayName));
                }

                return;
            }

            var emptyDialog = new ContentDialog
            {
                Title = $"备份历史 · {world.DisplayName}",
                Content = panel,
                CloseButtonText = "关闭"
            };
            await DialogHelper.ShowSafeAsync(emptyDialog, XamlRoot);
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "读取或恢复世界备份失败", ex.Message);
        }
    }

    private Border BuildServerRow(MinecraftServerBookmark server)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var info = new StackPanel { Spacing = 2 };
        info.Children.Add(new TextBlock
        {
            Text = server.IsPinned ? $"★ {server.Name}" : server.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush")
        });
        var statusLine = new TextBlock { Text = server.Address, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush") };
        info.Children.Add(statusLine);
        grid.Children.Add(info);

        var actions = new ActionWrapPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (_supportsQuickPlay && _profile?.State == InstanceProfileState.Installed)
        {
            var joinBtn = new Button
            {
                Content = "直连加入",
                Width = 84,
                Height = 32,
                Padding = new Thickness(0),
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SakanaPrimaryButtonStyle"]
            };
            joinBtn.Click += async (_, _) => await LaunchWithQuickPlayAsync(new MinecraftQuickPlayTarget(MinecraftQuickPlayKind.MultiplayerServer, server.Address), server.Name);
            actions.Children.Add(joinBtn);
        }

        var pingBtn = new Button { Content = "测速", Width = 58, Height = 32, Padding = new Thickness(0) };
        pingBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            pingBtn.IsEnabled = false;
            statusLine.Text = $"{server.Address} · 正在查询状态…";
            try
            {
                var st = await _launcherService.GetServerBookmarkStatusAsync(_profile.Id, server.Id);
                statusLine.Text = st.IsOnline
                    ? $"{server.Address} · 在线 {st.OnlinePlayers}/{st.MaxPlayers} · {st.LatencyMilliseconds} ms"
                    : $"{server.Address} · 离线或不可达";
            }
            catch
            {
                statusLine.Text = $"{server.Address} · 状态查询失败";
            }
            finally
            {
                pingBtn.IsEnabled = true;
            }
        };
        actions.Children.Add(pingBtn);

        var pinBtn = new Button
        {
            Content = server.IsPinned ? "取消置顶" : "置顶",
            Width = 82,
            Height = 32,
            Padding = new Thickness(0)
        };
        pinBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                await _launcherService.SetServerBookmarkPinnedAsync(_profile.Id, server.Id, !server.IsPinned);
                await LoadWorldsAndServersTabAsync();
                await PopulateQuickPlayAsync();
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "更新置顶状态失败", ex.Message);
            }
        };
        actions.Children.Add(pinBtn);

        var delBtn = new Button { Content = "移除", Width = 58, Height = 32, Padding = new Thickness(0) };
        delBtn.Click += async (_, _) =>
        {
            if (_profile is null) return;
            try
            {
                await _launcherService.RemoveServerBookmarkAsync(_profile.Id, server.Id);
                await LoadWorldsAndServersTabAsync();
                await PopulateQuickPlayAsync();
            }
            catch (Exception ex)
            {
                ShowInfoBar(InfoBarSeverity.Error, "移除服务器失败", ex.Message);
            }
        };
        actions.Children.Add(delBtn);

        AddResponsiveItemActions(grid, actions);

        return new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = ClassicAppearance.CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
            Child = grid
        };
    }

    private async void ImportWorldZip_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId);
            picker.FileTypeFilter.Add(".zip");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var worldName = Path.GetFileNameWithoutExtension(file.Path);
            var imported = await _launcherService.ImportWorldBackupAsync(_profile.Id, file.Path, worldName);
            await LoadWorldsAndServersTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "存档已导入", AppLanguageService.Format("已导入世界「{0}」。", imported));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "导入存档失败", ex.Message);
        }
    }

    private void OpenSavesFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        var dir = Path.Combine(_launcherService.DataDirectory, "instances", InstanceDirectoryName.ForProfile(_profile), "game", "saves");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        InteractionSounds.PlayFolder();
    }

    private async void RefreshWorlds_Click(object sender, RoutedEventArgs e) => await LoadWorldsAndServersTabAsync();

    private async void AddServer_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var nameBox = new TextBox { Header = "服务器名称", PlaceholderText = "例如：我的联机服" };
            var addrBox = new TextBox { Header = "服务器地址", PlaceholderText = "例如：play.example.com:25565" };
            var panel = new StackPanel { Spacing = 10, Width = 380 };
            panel.Children.Add(nameBox);
            panel.Children.Add(addrBox);

            var dialog = new ContentDialog
            {
                Title = "添加服务器书签",
                Content = panel,
                PrimaryButtonText = "添加",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

            await _launcherService.AddServerBookmarkAsync(_profile.Id, nameBox.Text, addrBox.Text);
            await LoadWorldsAndServersTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "已添加服务器书签", AppLanguageService.Format("{0}（{1}）", nameBox.Text, addrBox.Text));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "添加服务器失败", ex.Message);
        }
    }

    private async void DiscoverServers_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null) return;
        try
        {
            var discovered = await _launcherService.DiscoverInstanceServersAsync(_profile.Id);
            if (discovered.Count == 0)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "未发现新服务器", "当前实例的 servers.dat 中没有可导入的新服务器条目。");
                return;
            }

            var toImport = discovered.Where(d => !d.AlreadyBookmarked).Select(d => (d.Name, d.Address)).ToArray();
            if (toImport.Length == 0)
            {
                ShowInfoBar(InfoBarSeverity.Informational, "所有服务器已在书签中", AppLanguageService.Format("共扫描到 {0} 个服务器，全部已存在。", discovered.Count));
                return;
            }

            var added = await _launcherService.ImportDiscoveredServersAsync(_profile.Id, toImport);
            await LoadWorldsAndServersTabAsync();
            ShowInfoBar(InfoBarSeverity.Success, "已导入游戏内服务器", AppLanguageService.Format("从 servers.dat 导入了 {0} 个服务器书签。", added));
        }
        catch (Exception ex)
        {
            ShowInfoBar(InfoBarSeverity.Error, "扫描 servers.dat 失败", ex.Message);
        }
    }
}
