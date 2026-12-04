using Sakana.App.Services;
using Sakana.App.ViewModels;
using Sakana.Application;
using Sakana.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Sakana.App.Pages;

public sealed partial class LibraryPage
{
    private void LibraryRoot_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "松开以自动识别并导入整合包、实例备份或 .jar 模组";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private async void LibraryRoot_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var files = items.OfType<StorageFile>().Select(f => f.Path).Where(File.Exists).ToArray();
            if (files.Length == 0)
            {
                return;
            }

            var jarFiles = files.Where(f => Path.GetExtension(f).Equals(".jar", StringComparison.OrdinalIgnoreCase)).ToArray();
            var packFile = files.FirstOrDefault(f =>
            {
                var ext = Path.GetExtension(f);
                return ext.Equals(".mrpack", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".sakanapack", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".zip", StringComparison.OrdinalIgnoreCase);
            });

            if (packFile is not null)
            {
                await ImportArchiveByExtensionAsync(packFile);
                return;
            }

            if (jarFiles.Length > 0)
            {
                await ImportDroppedModJarsAsync(jarFiles);
                return;
            }

            RepairInfoBar.Severity = InfoBarSeverity.Warning;
            RepairInfoBar.Title = "不支持的文件格式";
            RepairInfoBar.Message = "拖放导入支持 Modrinth .mrpack、CurseForge / MultiMC / Prism / 普通整合包 .zip、Sakana .sakanapack 备份以及 .jar 模组文件。";
            RepairInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.drag_drop_failed", "Drag-and-drop import failed.", exception);
            ShowError("拖放导入失败", "请检查文件格式与访问权限。", exception.Message);
        }
    }

    private async Task ImportArchiveByExtensionAsync(string archivePath)
    {
        LocalArchiveFormat format;
        try
        {
            format = await App.CurrentApp.LauncherService.DetectLocalArchiveFormatAsync(archivePath);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("modpack.format_detect_failed", "Could not inspect the selected archive format.", exception);
            ShowError("无法读取压缩包", "请确认所选文件是完整的 .zip、.mrpack 或 .sakanapack 压缩包。", exception.Message);
            return;
        }

        switch (format)
        {
            case LocalArchiveFormat.SakanaBackup:
                await ImportInstanceBackupArchiveAsync(archivePath);
                break;
            case LocalArchiveFormat.ModrinthMrpack:
                await ImportModrinthPackArchiveAsync(archivePath);
                break;
            case LocalArchiveFormat.CurseForgeZip:
                await ImportCurseForgePackArchiveAsync(archivePath);
                break;
            case LocalArchiveFormat.PrismMultiMcZip:
                await ImportPrismArchiveFromPathAsync(archivePath);
                break;
            case LocalArchiveFormat.GenericModpackZip:
                await ImportGenericModpackArchiveAsync(archivePath);
                break;
            default:
                ShowError(
                    "未识别的整合包格式",
                    "未能在此压缩包中识别出 Modrinth (.mrpack)、CurseForge (manifest.json)、MultiMC / Prism (mmc-pack.json / instance.cfg)、Sakana 备份或常见整合包目录结构（mods / config / saves / resourcepacks / shaderpacks）。",
                    Path.GetFileName(archivePath));
                break;
        }
    }

    private async Task ImportGenericModpackArchiveAsync(string archivePath)
    {
        GenericModpackArchiveDescription desc;
        try
        {
            desc = await App.CurrentApp.LauncherService.InspectGenericModpackArchiveAsync(archivePath);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("generic_modpack.inspect_failed", "The selected generic modpack ZIP could not be inspected.", exception);
            ShowError("无法解析普通整合包", "Sakana 无法识别这个 ZIP 整合包的目录结构或元数据。", exception.Message);
            return;
        }

        var contentTags = new List<string>();
        if (desc.ModJarCount > 0) contentTags.Add($"{desc.ModJarCount} 个模组");
        else if (desc.HasMods) contentTags.Add("模组目录");
        if (desc.HasConfig) contentTags.Add("配置文件");
        if (desc.HasWorlds) contentTags.Add("单人世界");
        if (desc.HasResourcePacks) contentTags.Add("资源包");
        if (desc.HasShaderPacks) contentTags.Add("光影包");

        var nameInput = new TextBox
        {
            Header = "实例名称",
            Text = InstanceDirectoryName.SuggestForModpack(desc.SuggestedName),
            MaxLength = InstanceDirectoryName.MaximumLength
        };

        var versionCombo = new ComboBox
        {
            Header = "Minecraft 版本",
            IsEditable = true,
            PlaceholderText = "选择或输入版本号（例如 1.20.1）",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxDropDownHeight = 320
        };
        if (!string.IsNullOrWhiteSpace(desc.DetectedMinecraftVersion))
        {
            versionCombo.Items.Add(desc.DetectedMinecraftVersion);
            versionCombo.Text = desc.DetectedMinecraftVersion;
            versionCombo.SelectedItem = desc.DetectedMinecraftVersion;
        }

        var versionHintText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(desc.DetectedMinecraftVersion)
                ? "正在加载 Minecraft 官方版本列表…"
                : $"已自动填入推断版本 {desc.DetectedMinecraftVersion}，可从下拉列表切换或直接输入。",
            FontSize = 12,
            Foreground = GetThemeBrush("SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap
        };

        var vanillaItem = new ComboBoxItem { Content = "原版（Vanilla）", Tag = MinecraftLoaderType.Vanilla };
        var fabricItem = new ComboBoxItem { Content = "Fabric", Tag = MinecraftLoaderType.Fabric };
        var quiltItem = new ComboBoxItem { Content = "Quilt", Tag = MinecraftLoaderType.Quilt };
        var forgeItem = new ComboBoxItem { Content = "Forge", Tag = MinecraftLoaderType.Forge };
        var neoForgeItem = new ComboBoxItem { Content = "NeoForge", Tag = MinecraftLoaderType.NeoForge };
        var loaderCombo = new ComboBox
        {
            Header = "模组加载器",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        loaderCombo.Items.Add(vanillaItem);
        loaderCombo.Items.Add(fabricItem);
        loaderCombo.Items.Add(quiltItem);
        loaderCombo.Items.Add(forgeItem);
        loaderCombo.Items.Add(neoForgeItem);
        loaderCombo.SelectedItem = desc.DetectedLoaderType switch
        {
            MinecraftLoaderType.Fabric => fabricItem,
            MinecraftLoaderType.Quilt => quiltItem,
            MinecraftLoaderType.Forge => forgeItem,
            MinecraftLoaderType.NeoForge => neoForgeItem,
            _ => vanillaItem
        };

        var loaderVersionCombo = new ComboBox
        {
            Header = "加载器版本",
            IsEditable = true,
            PlaceholderText = "自动匹配中，或直接输入加载器版本号",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxDropDownHeight = 280,
            Visibility = desc.DetectedLoaderType == MinecraftLoaderType.Vanilla ? Visibility.Collapsed : Visibility.Visible
        };
        if (!string.IsNullOrWhiteSpace(desc.DetectedLoaderVersion))
        {
            loaderVersionCombo.Items.Add(desc.DetectedLoaderVersion);
            loaderVersionCombo.Text = desc.DetectedLoaderVersion;
            loaderVersionCombo.SelectedItem = desc.DetectedLoaderVersion;
        }

        var loaderVersionStatus = new TextBlock
        {
            FontSize = 12,
            Foreground = GetThemeBrush("SakanaMutedBrush"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = desc.DetectedLoaderType == MinecraftLoaderType.Vanilla ? Visibility.Collapsed : Visibility.Visible
        };

        var validationBar = new InfoBar
        {
            IsOpen = false,
            Visibility = Visibility.Collapsed,
            IsClosable = false,
            Severity = InfoBarSeverity.Warning
        };

        var installNowCheck = new CheckBox
        {
            Content = "导入后立即补全官方游戏核心与加载器文件（推荐）",
            IsChecked = true
        };

        var loadingCts = new CancellationTokenSource();
        var loadingToken = loadingCts.Token;
        CancellationTokenSource? loaderRefreshCts = null;

        string GetSelectedMcVersion() =>
            (versionCombo.SelectedItem as string ?? versionCombo.Text ?? string.Empty).Trim();

        MinecraftLoaderType GetSelectedLoaderType() =>
            loaderCombo.SelectedItem is ComboBoxItem { Tag: MinecraftLoaderType lt } ? lt : MinecraftLoaderType.Vanilla;

        async Task RefreshLoaderVersionsForGenericAsync()
        {
            if (loadingToken.IsCancellationRequested) return;

            loaderRefreshCts?.Cancel();
            loaderRefreshCts?.Dispose();
            loaderRefreshCts = null;

            var loaderType = GetSelectedLoaderType();
            var mcVersion = GetSelectedMcVersion();
            var showLoader = loaderType != MinecraftLoaderType.Vanilla;
            loaderVersionCombo.Visibility = showLoader ? Visibility.Visible : Visibility.Collapsed;
            loaderVersionStatus.Visibility = showLoader ? Visibility.Visible : Visibility.Collapsed;
            if (!showLoader)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(mcVersion))
            {
                loaderVersionStatus.Text = "请先选择或输入 Minecraft 版本以加载对应的加载器版本。";
                return;
            }

            var currentText = (loaderVersionCombo.SelectedItem as string ?? loaderVersionCombo.Text ?? string.Empty).Trim();
            loaderRefreshCts = CancellationTokenSource.CreateLinkedTokenSource(loadingToken);
            var token = loaderRefreshCts.Token;
            loaderVersionStatus.Text = $"正在获取适用于 Minecraft {mcVersion} 的 {loaderType} 版本…";
            try
            {
                IReadOnlyList<MinecraftLoaderVersion> versions = loaderType switch
                {
                    MinecraftLoaderType.Fabric => await App.CurrentApp.LauncherService.GetFabricLoaderVersionsAsync(mcVersion, token),
                    MinecraftLoaderType.Quilt => await App.CurrentApp.LauncherService.GetQuiltLoaderVersionsAsync(mcVersion, token),
                    _ => await App.CurrentApp.LauncherService.GetForgeNeoForgeLoaderVersionsAsync(loaderType, mcVersion, token)
                };
                if (token.IsCancellationRequested) return;

                loaderVersionCombo.Items.Clear();
                foreach (var v in versions.Take(80))
                {
                    loaderVersionCombo.Items.Add(v.Version);
                }

                var preferred = (!string.IsNullOrWhiteSpace(desc.DetectedLoaderVersion) && loaderType == desc.DetectedLoaderType && versions.Any(v => string.Equals(v.Version, desc.DetectedLoaderVersion, StringComparison.OrdinalIgnoreCase)))
                    ? desc.DetectedLoaderVersion
                    : (!string.IsNullOrWhiteSpace(currentText) && versions.Any(v => string.Equals(v.Version, currentText, StringComparison.OrdinalIgnoreCase)))
                        ? currentText
                        : versions.FirstOrDefault(v => v.IsStable)?.Version ?? versions.FirstOrDefault()?.Version;

                if (!string.IsNullOrWhiteSpace(preferred))
                {
                    loaderVersionCombo.SelectedItem = preferred;
                    loaderVersionCombo.Text = preferred;
                    loaderVersionStatus.Text = $"已匹配 {versions.Count} 个兼容的 {loaderType} 版本（默认推荐稳定版）。";
                }
                else
                {
                    loaderVersionStatus.Text = $"未查到 Minecraft {mcVersion} 对应的 {loaderType} 版本，请核对游戏版本或手动输入加载器版本号。";
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    loaderVersionStatus.Text = AppLanguageService.Format("获取 {0} 版本列表失败（可手动输入版本号）：{1}", loaderType, ex.Message);
                }
            }
        }

        async Task LoadMcVersionsForGenericAsync()
        {
            if (loadingToken.IsCancellationRequested) return;

            try
            {
                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(loadingToken);
                attemptCts.CancelAfter(TimeSpan.FromSeconds(15));
                var versions = await App.CurrentApp.LauncherService.GetGameVersionsAsync(includeSnapshots: false, includeHistorical: false, attemptCts.Token);
                if (loadingToken.IsCancellationRequested) return;

                var existing = GetSelectedMcVersion();
                versionCombo.Items.Clear();
                if (!string.IsNullOrWhiteSpace(existing) && !versions.Any(v => string.Equals(v.Id, existing, StringComparison.OrdinalIgnoreCase)))
                {
                    versionCombo.Items.Add(existing);
                }

                foreach (var v in versions)
                {
                    versionCombo.Items.Add(v.Id);
                }

                var selected = !string.IsNullOrWhiteSpace(existing)
                    ? existing
                    : versions.FirstOrDefault(v => v.IsLatestRelease)?.Id ?? versions.FirstOrDefault()?.Id;
                if (!string.IsNullOrWhiteSpace(selected))
                {
                    versionCombo.SelectedItem = selected;
                    versionCombo.Text = selected;
                }

                versionHintText.Text = string.IsNullOrWhiteSpace(desc.DetectedMinecraftVersion)
                    ? $"已加载 {versions.Count} 个正式版本，也可直接输入快照版号。"
                    : $"已自动匹配推断版本 {desc.DetectedMinecraftVersion}，可从下拉列表更改。";
                await RefreshLoaderVersionsForGenericAsync();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!loadingToken.IsCancellationRequested)
                {
                    versionHintText.Text = AppLanguageService.Format("无法在线拉取版本列表（可直接输入版本号，例如 1.20.1）：{0}", ex.Message);
                }
            }
        }

        loaderCombo.SelectionChanged += async (_, _) => await RefreshLoaderVersionsForGenericAsync();
        versionCombo.SelectionChanged += async (_, _) => await RefreshLoaderVersionsForGenericAsync();
        versionCombo.LostFocus += async (_, _) => await RefreshLoaderVersionsForGenericAsync();

        var panel = new StackPanel { Spacing = 10, Width = 470 };
        panel.Children.Add(new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            Background = GetThemeBrush("SakanaSurfaceRaisedBrush"),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock
                    {
                        Text = desc.DetectionSummary,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock
                    {
                        Text = $"共 {desc.FileCount:N0} 个文件（约 {PlaytimeFormatter.FormatFileSize(desc.UncompressedBytes)}）" +
                               (contentTags.Count > 0 ? $" · 包含：{string.Join("、", contentTags)}" : string.Empty),
                        FontSize = 12,
                        Foreground = GetThemeBrush("SakanaMutedBrush"),
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }
        });
        panel.Children.Add(nameInput);
        panel.Children.Add(versionCombo);
        panel.Children.Add(versionHintText);
        panel.Children.Add(loaderCombo);
        panel.Children.Add(loaderVersionCombo);
        panel.Children.Add(loaderVersionStatus);
        panel.Children.Add(validationBar);
        panel.Children.Add(installNowCheck);

        var dialog = new ContentDialog
        {
            Title = "导入本地整合包 (ZIP)",
            Content = new ScrollViewer
            {
                Content = panel,
                MaxHeight = 520,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            },
            PrimaryButtonText = "创建独立实例",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        void LoadInitialVersionOptions(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            sender.Opened -= LoadInitialVersionOptions;
            _ = LoadMcVersionsForGenericAsync();
            if (!string.IsNullOrWhiteSpace(desc.DetectedMinecraftVersion) && desc.DetectedLoaderType != MinecraftLoaderType.Vanilla)
            {
                _ = RefreshLoaderVersionsForGenericAsync();
            }
        }

        dialog.Opened += LoadInitialVersionOptions;

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (InstanceDirectoryName.GetNewNameValidationError(nameInput.Text.Trim()) is not null)
            {
                // The shared form handles name errors in a separate dialog before other fields.
                return;
            }

            var chosenMc = GetSelectedMcVersion();
            var chosenLoader = GetSelectedLoaderType();
            var chosenLoaderVer = (loaderVersionCombo.SelectedItem as string ?? loaderVersionCombo.Text ?? string.Empty).Trim();

            string? errorMessage = null;
            if (string.IsNullOrWhiteSpace(chosenMc))
            {
                errorMessage = "请选择或输入整合包对应的 Minecraft 版本。";
            }
            else if (chosenLoader != MinecraftLoaderType.Vanilla && string.IsNullOrWhiteSpace(chosenLoaderVer))
            {
                errorMessage = AppLanguageService.Format("请等待 {0} 加载器版本加载完成，或手动输入加载器版本号。", chosenLoader);
            }

            if (errorMessage is not null)
            {
                args.Cancel = true;
                validationBar.Message = errorMessage;
                validationBar.IsOpen = true;
                validationBar.Visibility = Visibility.Visible;
            }
        };

        bool confirmed;
        try
        {
            confirmed = await DialogHelper.ShowInstanceNameFormAsync(dialog, this, nameInput);
        }
        finally
        {
            loadingCts.Cancel();
            loaderRefreshCts?.Cancel();
            loaderRefreshCts?.Dispose();
            loadingCts.Dispose();
        }

        if (!confirmed)
        {
            return;
        }

        var finalName = nameInput.Text.Trim();
        var finalMcVersion = GetSelectedMcVersion();
        var finalLoader = GetSelectedLoaderType();
        var finalLoaderVersion = finalLoader == MinecraftLoaderType.Vanilla
            ? null
            : (loaderVersionCombo.SelectedItem as string ?? loaderVersionCombo.Text ?? string.Empty).Trim();

        InstanceProfile created;
        using var importCts = new CancellationTokenSource();
        var transientId = ViewModel.BeginTransientImportCard(
            finalName,
            finalMcVersion,
            finalLoader,
            finalLoaderVersion,
            "正在解压本地整合包文件…",
            importCts);
        RefreshGroupFilterOptions();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
        ErrorInfoBar.IsOpen = false;
        try
        {
            created = await App.CurrentApp.LauncherService.ImportGenericModpackArchiveAsync(
                archivePath,
                finalName,
                finalMcVersion,
                finalLoader,
                finalLoaderVersion,
                importCts.Token);
            ViewModel.CommitTransientImportCard(transientId, created, keepInstallingState: installNowCheck.IsChecked == true);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            await App.CurrentApp.Logger.InformationAsync("generic_modpack.imported", $"Imported generic modpack ZIP as {created.Name} ({created.VersionId} / {created.LoaderType}).");
        }
        catch (OperationCanceledException) when (importCts.IsCancellationRequested)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            return;
        }
        catch (ProfileNameInUseException)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ShowError("实例名称已存在", "请为这个整合包输入一个不同的实例名称。", string.Empty);
            return;
        }
        catch (Exception exception)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            await App.CurrentApp.Logger.ErrorAsync("generic_modpack.import_failed", "Could not import generic modpack ZIP.", exception);
            ShowError("导入本地整合包失败", "无法创建独立实例或解压整合包内容。", exception.Message);
            return;
        }

        if (installNowCheck.IsChecked == true)
        {
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "本地整合包已导入";
            RepairInfoBar.Message = AppLanguageService.Format("独立实例「{0}」已创建，正在自动安装游戏核心与加载器…", created.Name);
            RepairInfoBar.IsOpen = true;
            try
            {
                await ViewModel.InstallProfileAsync(created.Id);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                await App.CurrentApp.Logger.ErrorAsync("generic_modpack.install_failed", "Imported generic modpack installation failed.", exception);
                ShowError("核心文件安装失败", "整合包内容已导入到实例库，可稍后点击安装重试。", exception.Message);
            }
        }
        else
        {
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "本地整合包已导入";
            RepairInfoBar.Message = AppLanguageService.Format("已创建独立实例「{0}」，点击卡片上的「安装」即可补全游戏核心与加载器。", created.Name);
            RepairInfoBar.IsOpen = true;
        }
    }

    private async Task ImportDroppedModJarsAsync(IReadOnlyCollection<string> jarPaths)
    {
        var eligible = ViewModel.Profiles
            .Where(p => p.ProfileState == InstanceProfileState.Installed && p.SupportsModManagement && !p.IsRunning && !p.IsLaunching)
            .ToArray();
        if (eligible.Length == 0)
        {
            ShowError("没有可安装模组的实例", "请先安装一个 Fabric、Quilt、Forge 或 NeoForge 实例（且未处于运行状态），再拖放 .jar 模组。", string.Empty);
            return;
        }

        var picker = new ComboBox
        {
            Header = "选择目标实例",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var instance in eligible)
        {
            picker.Items.Add(new ComboBoxItem { Content = $"{instance.Name}（{instance.VersionLabel}）", Tag = instance });
        }
        picker.SelectedIndex = 0;

        var filePreview = string.Join("\n", jarPaths.Take(8).Select(Path.GetFileName));
        if (jarPaths.Count > 8)
        {
            filePreview += $"\n…等共 {jarPaths.Count} 个 JAR 文件";
        }

        var content = new StackPanel { Spacing = 10, Width = 440 };
        content.Children.Add(new TextBlock
        {
            Text = AppLanguageService.Format("将导入 {0} 个本地模组文件到所选实例的 mods 目录：", jarPaths.Count),
            TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new Border
        {
            Padding = new Thickness(10),
            CornerRadius = new CornerRadius(8),
            Background = GetThemeBrush("SakanaSurfaceRaisedBrush"),
            Child = new TextBlock { Text = filePreview, FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = GetThemeBrush("SakanaMutedBrush") }
        });
        content.Children.Add(picker);

        var dialog = new ContentDialog
        {
            Title = "拖放安装本地模组",
            Content = content,
            PrimaryButtonText = "安装到实例",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary ||
            picker.SelectedItem is not ComboBoxItem { Tag: InstanceCardViewModel target })
        {
            return;
        }

        var result = await ViewModel.ImportLocalModsAsync(target.Id, jarPaths);
        RepairInfoBar.Severity = InfoBarSeverity.Success;
        RepairInfoBar.Title = "模组已导入";
        RepairInfoBar.Message = result.SkippedDuplicateCount > 0
            ? AppLanguageService.Format("已向「{0}」导入 {1} 个模组（跳过 {2} 个重复文件）。", target.Name, result.ImportedCount, result.SkippedDuplicateCount)
            : AppLanguageService.Format("已向「{0}」导入 {1} 个模组。", target.Name, result.ImportedCount);
        RepairInfoBar.IsOpen = true;
    }

    private async Task ImportInstanceBackupArchiveAsync(string archivePath)
    {
        InstanceBackupDescription description;
        try
        {
            description = await ViewModel.InspectInstanceArchiveAsync(archivePath);
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("instance.backup_inspect_failed", "Could not inspect instance archive.", exception);
            ShowError("无法读取实例备份", "此压缩包可能已损坏或不是有效的 Sakana 实例备份。", exception.Message);
            return;
        }

        var nameInput = new TextBox
        {
            Header = "导入后的实例名称",
            Text = description.Name.Length > 64 ? description.Name[..64] : description.Name,
            MaxLength = 64
        };
        var includedParts = new List<string>();
        if (description.IncludesMods) includedParts.Add("模组");
        if (description.IncludesWorlds) includedParts.Add("世界存档");
        if (description.IncludesResourcePacks) includedParts.Add("资源包");
        if (description.IncludesShaderPacks) includedParts.Add("光影包");
        var contentSummary = includedParts.Count > 0 ? string.Join("、", includedParts) : "基础配置文件";

        var panel = new StackPanel { Spacing = 10, Width = 440 };
        panel.Children.Add(nameInput);
        panel.Children.Add(new TextBlock
        {
            Text = $"Minecraft {description.MinecraftVersion} · {GetLoaderLabel(description.LoaderType)}" +
                   (string.IsNullOrWhiteSpace(description.LoaderVersion) ? string.Empty : $" {description.LoaderVersion}"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"包含 {description.FileCount:N0} 个文件（解压约 {FormatFileSize(description.UncompressedBytes)}），含：{contentSummary}。\n导入完成后点击「安装」即可自动补全对应游戏本体和 Java 运行时。",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = GetThemeBrush("SakanaMutedBrush")
        });

        var dialog = new ContentDialog
        {
            Title = "导入 Sakana 实例备份",
            Content = panel,
            PrimaryButtonText = "导入实例",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        using var importCts = new CancellationTokenSource();
        var transientId = ViewModel.BeginTransientImportCard(
            nameInput.Text,
            description.MinecraftVersion,
            description.LoaderType,
            description.LoaderVersion,
            "正在解压实例备份…",
            importCts);
        RefreshGroupFilterOptions();
        ApplyLibraryFilter();
        UpdateLibraryListVisibility();
        ErrorInfoBar.IsOpen = false;

        try
        {
            var created = await ViewModel.ImportInstanceArchiveAsync(archivePath, nameInput.Text, importCts.Token);
            ViewModel.CommitTransientImportCard(transientId, created, keepInstallingState: false);
            RefreshGroupFilterOptions();
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            ErrorInfoBar.IsOpen = false;
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "实例备份已导入";
            RepairInfoBar.Message = AppLanguageService.Format("已创建实例「{0}」，点击卡片上的「安装」即可校验并补全 Minecraft 与加载器文件。", created.Name);
            RepairInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync("instance.backup_imported", $"Imported instance archive as {created.Name}.");
        }
        catch (OperationCanceledException) when (importCts.IsCancellationRequested)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
        }
        catch (Exception exception)
        {
            ViewModel.RollbackTransientImportCard(transientId);
            ApplyLibraryFilter();
            UpdateLibraryListVisibility();
            await App.CurrentApp.Logger.ErrorAsync("instance.backup_import_failed", "Could not import instance archive.", exception);
            ShowError("导入实例备份失败", "请检查实例名称是否重名或磁盘空间是否充足。", exception.Message);
        }
    }

    private async void CreateDesktopShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid profileId }) return;
        var profile = ViewModel.Profiles.FirstOrDefault(item => item.Id == profileId);
        if (profile is null) return;

        try
        {
            var shortcutPath = DesktopShortcutService.CreateInstanceShortcut(profile.Id, profile.Name);
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "桌面快捷方式已创建";
            RepairInfoBar.Message = AppLanguageService.Format("双击桌面上的「{0}」即可直接启动「{1}」。", Path.GetFileName(shortcutPath), profile.Name);
            RepairInfoBar.IsOpen = true;
            ErrorInfoBar.IsOpen = false;
            await App.CurrentApp.Logger.InformationAsync("instance.shortcut_created", $"Created desktop shortcut for {profile.Name}.");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("instance.shortcut_failed", "Could not create desktop shortcut.", exception);
            ShowError("无法创建桌面快捷方式", "请检查桌面目录写入权限。", exception.Message);
        }
    }

    private async void RenameSavedLibraryView_Click(object sender, RoutedEventArgs e)
    {
        if (SavedLibraryViewComboBox.SelectedItem is not ComboBoxItem { Tag: LibraryViewPreset preset })
        {
            RepairInfoBar.Severity = InfoBarSeverity.Informational;
            RepairInfoBar.Title = "尚未选择视图";
            RepairInfoBar.Message = "先从“已保存的视图”列表中选择一个项目，再点重命名。";
            RepairInfoBar.IsOpen = true;
            return;
        }

        var nameInput = new TextBox { Header = "新的视图名称", Text = preset.Name, MaxLength = 50 };
        var dialog = new ContentDialog
        {
            Title = AppLanguageService.Format("重命名视图「{0}」", preset.Name),
            Content = nameInput,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary) return;

        var newName = nameInput.Text.Trim();
        if (newName.Length == 0)
        {
            ShowError("需要视图名称", "视图名称不能为空。", string.Empty);
            return;
        }

        try
        {
            var updated = _savedLibraryViews
                .Select(item => string.Equals(item.Name, preset.Name, StringComparison.OrdinalIgnoreCase)
                    ? item with { Name = newName }
                    : item)
                .ToArray();
            await ViewModel.SaveLibraryViewPresetsAsync(updated);
            await RefreshSavedLibraryViewsAsync(newName);
            RepairInfoBar.Severity = InfoBarSeverity.Success;
            RepairInfoBar.Title = "视图已重命名";
            RepairInfoBar.Message = AppLanguageService.Format("已重命名为「{0}」。", newName);
            RepairInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("library.view_preset_rename_failed", "Could not rename library view preset.", exception);
            ShowError("无法重命名视图", "请检查名称是否重复或过长。", exception.Message);
        }
    }
}
