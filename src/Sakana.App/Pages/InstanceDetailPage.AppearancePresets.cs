using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sakana.App.Services;
using Sakana.Domain;

namespace Sakana.App.Pages;

public sealed partial class InstanceDetailPage
{
    private async void AppearancePresets_Click(object sender, RoutedEventArgs e)
    {
        if (_profile is null || sender is not FrameworkElement anchor) return;
        try
        {
            var catalog = await _launcherService.ListAppearancePresetsAsync(_profile.Id);
            if (_isUnloaded || _profile is null || anchor.Visibility != Visibility.Visible) return;

            var menu = new MenuFlyout();
            var save = new MenuFlyoutItem { Text = AppLanguageService.T("保存当前组合…") };
            save.Click += async (_, _) => await RunAppearanceActionAsync("保存装扮方案失败", () => SaveAppearancePresetAsync(catalog.Presets));
            menu.Items.Add(save);
            if (catalog.HasRestorePoint)
            {
                var restore = new MenuFlyoutItem { Text = AppLanguageService.T("恢复上次更改") };
                restore.Click += async (_, _) => await PreviewAndApplyAppearancePresetAsync(null, restore: true);
                menu.Items.Add(restore);
            }

            if (catalog.Presets.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var preset in catalog.Presets)
            {
                var apply = new MenuFlyoutItem { Text = preset.Name, Tag = "LangPreserve" };
                apply.Click += async (_, _) => await PreviewAndApplyAppearancePresetAsync(preset.Name, restore: false);
                menu.Items.Add(apply);
            }

            if (catalog.Presets.Count > 0)
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                var manage = new MenuFlyoutItem { Text = AppLanguageService.T("管理装扮方案…") };
                manage.Click += async (_, _) => await RunAppearanceActionAsync("删除装扮方案失败", () => ManageAppearancePresetsAsync(catalog.Presets));
                menu.Items.Add(manage);
            }

            menu.ShowAt(anchor, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions
            {
                Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight
            });
        }
        catch (Exception exception)
        {
            if (!_isUnloaded) ShowInfoBar(InfoBarSeverity.Error, "读取装扮方案失败", GetAppearanceErrorMessage(exception));
        }
    }

    private async Task RunAppearanceActionAsync(string errorTitle, Func<Task> action)
    {
        try { await action(); }
        catch (Exception exception)
        {
            if (!_isUnloaded) ShowInfoBar(InfoBarSeverity.Error, errorTitle, GetAppearanceErrorMessage(exception));
        }
    }

    private static string GetAppearanceErrorMessage(Exception exception) => exception switch
    {
        AppearancePreviewChangedException => AppLanguageService.T("装扮方案预览已过期，请重新预览后再应用。"),
        InvalidDataException => AppLanguageService.T("装扮方案数据损坏或无效，原文件未被覆盖。"),
        AggregateException => AppLanguageService.T("应用失败，部分内容可能未能回滚；请使用恢复入口检查并恢复先前状态。"),
        IOException => AppLanguageService.T("请检查文件是否被占用或已更改，然后重新预览。") + Environment.NewLine + exception.Message,
        InvalidOperationException when exception.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase) =>
            AppLanguageService.T("此装扮方案名称已存在。"),
        InvalidOperationException when exception.Message.Contains("up to", StringComparison.OrdinalIgnoreCase) =>
            AppLanguageService.Format("已保存 {0} 个方案，请先删除一个方案再保存。", InstanceAppearancePreset.MaximumCount),
        _ => exception.Message
    };

    private async Task SaveAppearancePresetAsync(IReadOnlyList<InstanceAppearancePreset> presets)
    {
        if (_profile is null || _isUnloaded) return;
        if (presets.Count >= InstanceAppearancePreset.MaximumCount)
        {
            ShowInfoBar(InfoBarSeverity.Warning, "装扮方案", AppLanguageService.Format(
                "已保存 {0} 个方案，请先删除一个方案再保存。", InstanceAppearancePreset.MaximumCount));
            return;
        }
        var existingNames = presets.Select(preset => preset.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nameInput = new TextBox
        {
            PlaceholderText = AppLanguageService.T("例如：清爽原版"),
            MaxLength = InstanceAppearancePreset.MaximumNameLength,
            Tag = "LangPreserve"
        };
        var nameError = new TextBlock
        {
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaWarningBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format("装扮方案只记录启用的资源包与光影包，不包含文件本身。最多保存 {0} 个方案。", InstanceAppearancePreset.MaximumCount),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(nameInput);
        body.Children.Add(nameError);

        var dialog = new ContentDialog
        {
            Title = AppLanguageService.T("保存当前装扮方案"),
            Content = body,
            PrimaryButtonText = AppLanguageService.T("保存"),
            CloseButtonText = AppLanguageService.T("取消"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false
        };

        void ValidateName()
        {
            var value = nameInput.Text.Trim();
            var isInvalid = value.Length == 0 || value.Any(char.IsControl);
            var duplicate = !isInvalid && existingNames.Contains(value);
            dialog.IsPrimaryButtonEnabled = !isInvalid && !duplicate;
            nameError.Text = isInvalid
                ? AppLanguageService.T("请输入有效的装扮方案名称。")
                : duplicate ? AppLanguageService.T("此装扮方案名称已存在。") : string.Empty;
            nameError.Visibility = (isInvalid && nameInput.Text.Length > 0) || duplicate ? Visibility.Visible : Visibility.Collapsed;
        }

        nameInput.TextChanged += (_, _) => ValidateName();
        ValidateName();
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary || _isUnloaded || _profile is null)
        {
            return;
        }

        var name = nameInput.Text.Trim();
        await _launcherService.SaveAppearancePresetAsync(_profile.Id, name);
        if (!_isUnloaded) ShowInfoBar(InfoBarSeverity.Success, "装扮方案已保存", AppLanguageService.Format("已保存方案“{0}”。", name));
    }

    private async Task PreviewAndApplyAppearancePresetAsync(string? name, bool restore)
    {
        if (_profile is null || _isUnloaded) return;
        try
        {
            var preview = restore
                ? await _launcherService.PreviewAppearancePresetRestoreAsync(_profile.Id)
                : await _launcherService.PreviewAppearancePresetAsync(_profile.Id, name!);
            if (preview is null || _isUnloaded || _profile is null) return;

            var result = await ShowAppearancePresetPreviewDialogAsync(preview, restore);
            if (result != ContentDialogResult.Primary || _isUnloaded || _profile is null) return;

            if (restore)
            {
                await _launcherService.RestoreAppearancePresetAsync(_profile.Id, preview);
                if (_isUnloaded) return;
                ShowInfoBar(InfoBarSeverity.Success, "已恢复上次装扮", "资源包与光影包状态已恢复；该恢复入口现在可切换回恢复前的状态。");
            }
            else
            {
                await _launcherService.ApplyAppearancePresetAsync(_profile.Id, name!, preview);
                if (_isUnloaded) return;
                ShowInfoBar(InfoBarSeverity.Success, "装扮方案已应用", AppLanguageService.Format("已应用方案“{0}”。", name));
            }

            await LoadPacksTabAsync();
        }
        catch (Exception exception)
        {
            if (!_isUnloaded)
            {
                var message = GetAppearanceErrorMessage(exception);
                await LoadPacksTabAsync();
                if (!_isUnloaded) ShowInfoBar(InfoBarSeverity.Error, "应用装扮方案失败", message);
            }
        }
    }

    private async Task<ContentDialogResult?> ShowAppearancePresetPreviewDialogAsync(
        InstanceAppearancePresetPreview preview,
        bool restore)
    {
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(new TextBlock
        {
            Text = restore
                ? AppLanguageService.T("将恢复应用方案前的启用状态。")
                : AppLanguageService.Format("方案：{0}", preview.Name),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        AddAppearancePreviewList(content, "资源包 · 将启用", preview.EnableResourcePacks, "＋ ", "SakanaSuccessBrush");
        AddAppearancePreviewList(content, "资源包 · 将禁用", preview.DisableResourcePacks, "− ", "SakanaMutedBrush");
        AddAppearancePreviewList(content, "资源包 · 当前实例中不存在（将跳过）", preview.MissingResourcePacks, "! ", "SakanaWarningBrush");
        AddAppearancePreviewList(content, "光影包 · 将启用", preview.EnableShaderPacks, "＋ ", "SakanaSuccessBrush");
        AddAppearancePreviewList(content, "光影包 · 将禁用", preview.DisableShaderPacks, "− ", "SakanaMutedBrush");
        AddAppearancePreviewList(content, "光影包 · 当前实例中不存在（将跳过）", preview.MissingShaderPacks, "! ", "SakanaWarningBrush");

        var hasChanges = preview.HasChanges;
        var hasMissing = preview.MissingResourcePacks.Count + preview.MissingShaderPacks.Count > 0;
        if (hasMissing)
        {
            content.Children.Add(new TextBlock
            {
                Text = AppLanguageService.T("若某类包全部缺失，将保留该类包当前的启用状态。"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else if (!hasChanges)
        {
            content.Children.Add(new TextBlock
            {
                Text = AppLanguageService.T("方案与当前可用的启用状态相同。"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T("只会切换实例中已有的资源包与光影包；不会删除或下载文件。应用前会保存当前状态，之后可以恢复。"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
        });

        var scroll = new ScrollViewer
        {
            Content = content,
            MaxHeight = 430,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var dialogContent = new StackPanel { Spacing = 10 };
        dialogContent.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T("预览即将进行的启用、禁用与缺失项，再确认是否继续。"),
            TextWrapping = TextWrapping.Wrap
        });
        dialogContent.Children.Add(scroll);

        var dialog = new ContentDialog
        {
            Title = restore ? AppLanguageService.T("恢复上次更改") : AppLanguageService.T("预览装扮方案"),
            Content = dialogContent,
            PrimaryButtonText = restore ? AppLanguageService.T("恢复") : AppLanguageService.T("应用方案"),
            CloseButtonText = AppLanguageService.T("取消"),
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = hasChanges
        };
        return await DialogHelper.ShowSafeAsync(dialog, XamlRoot);
    }

    private void AddAppearancePreviewList(
        Panel parent,
        string heading,
        IReadOnlyList<string> files,
        string prefix,
        string brushKey)
    {
        if (files.Count == 0) return;
        parent.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T(heading),
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            FontSize = 12
        });
        var text = new TextBlock
        {
            Text = string.Join(Environment.NewLine, files.Select(file => prefix + file)),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, brushKey),
            Tag = "LangPreserve"
        };
        parent.Children.Add(text);
    }

    private async Task DeleteAppearancePresetAsync(string name)
    {
        if (_profile is null || _isUnloaded) return;
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format("确定删除装扮方案“{0}”吗？", name),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T("这只会删除方案记录，不会删除任何资源包或光影文件。"),
            TextWrapping = TextWrapping.Wrap
        });
        var dialog = new ContentDialog
        {
            Title = AppLanguageService.T("删除装扮方案"),
            Content = content,
            PrimaryButtonText = AppLanguageService.T("删除方案"),
            CloseButtonText = AppLanguageService.T("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary || _isUnloaded || _profile is null) return;

        await _launcherService.DeleteAppearancePresetAsync(_profile.Id, name);
        if (!_isUnloaded) ShowInfoBar(InfoBarSeverity.Success, "装扮方案已删除", AppLanguageService.Format("已删除方案“{0}”，实例内容文件未更改。", name));
    }

    private async Task ManageAppearancePresetsAsync(IReadOnlyList<InstanceAppearancePreset> presets)
    {
        if (_profile is null || _isUnloaded || presets.Count == 0) return;
        var presetPicker = new ComboBox
        {
            ItemsSource = presets.Select(preset => preset.Name).ToArray(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Tag = "LangPreserve"
        };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.T("选择要删除的方案。删除只移除方案记录，不会删除资源包或光影文件。"),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(presetPicker);
        var dialog = new ContentDialog
        {
            Title = AppLanguageService.T("管理装扮方案"),
            Content = content,
            PrimaryButtonText = AppLanguageService.T("删除所选方案…"),
            CloseButtonText = AppLanguageService.T("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            _isUnloaded || _profile is null || presetPicker.SelectedItem is not string selectedName)
        {
            return;
        }

        await DeleteAppearancePresetAsync(selectedName);
    }
}
