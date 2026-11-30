using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.App.Services;

internal static class CurseForgeManualDownloadsDialog
{
    public static async Task ShowAsync(ILauncherService launcherService, Guid profileId, XamlRoot? xamlRoot)
    {
        if (xamlRoot is null) return;

        var pending = (await launcherService.GetPendingCurseForgeDownloadsAsync(profileId)).ToList();
        if (pending.Count == 0) return;

        using var dialogCancellation = new CancellationTokenSource();
        var cancellationToken = dialogCancellation.Token;
        const int pageSize = 50;
        var pageIndex = 0;
        var action = Task.CompletedTask;
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var error = new InfoBar { Severity = InfoBarSeverity.Error };
        var rows = new StackPanel { Spacing = 4 };
        var pageLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        var previous = new Button { Content = AppLanguageService.T("上一页") };
        var next = new Button { Content = AppLanguageService.T("下一页") };
        var pagination = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        pagination.Children.Add(previous);
        pagination.Children.Add(pageLabel);
        pagination.Children.Add(next);
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(description);
        content.Children.Add(error);
        content.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        content.Children.Add(pagination);
        var dialog = new ContentDialog
        {
            Title = "需要从 CurseForge 手动下载",
            Content = content,
            CloseButtonText = "稍后处理",
            DefaultButton = ContentDialogButton.Close
        };

        void RenderPage()
        {
            var pageCount = (pending.Count + pageSize - 1) / pageSize;
            pageIndex = Math.Min(pageIndex, pageCount - 1);
            rows.Children.Clear();
            foreach (var file in pending.Skip(pageIndex * pageSize).Take(pageSize))
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = AppLanguageService.Format("项目 {0} · 文件 {1} ↗", file.ProjectId, file.FileId);
                var open = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                var import = new Button { Content = AppLanguageService.T("导入 JAR") };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(import,
                    AppLanguageService.Format("导入项目 {0} 的文件 {1}", file.ProjectId, file.FileId));
                Grid.SetColumn(import, 1);
                row.Children.Add(open);
                row.Children.Add(import);
                rows.Children.Add(row);
                open.Click += (_, _) => StartAction(() => OpenFilePageAsync(file), "无法打开 CurseForge 页面");
                import.Click += (_, _) => StartAction(() => ImportFileAsync(file), "无法导入手动下载的模组");
            }

            description.Text = AppLanguageService.Format("还有 {0} 个模组需要手动下载。打开 CurseForge 文件页下载 JAR，再从对应的条目导入。", pending.Count);
            pageLabel.Text = AppLanguageService.Format("第 {0} / {1} 页 · 共 {2} 个文件", pageIndex + 1, pageCount, pending.Count);
            previous.IsEnabled = pageIndex > 0;
            next.IsEnabled = pageIndex + 1 < pageCount;
        }

        void StartAction(Func<Task> work, string errorTitle)
        {
            if (action.IsCompleted && !cancellationToken.IsCancellationRequested)
            {
                action = RunActionAsync(work, errorTitle);
            }
        }

        async Task RunActionAsync(Func<Task> work, string errorTitle)
        {
            error.IsOpen = false;
            rows.IsHitTestVisible = false;
            pagination.IsHitTestVisible = false;
            try
            {
                await work();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    error.Title = AppLanguageService.T(errorTitle);
                    error.Message = AppLanguageService.T(exception.Message);
                    error.IsOpen = true;
                }
                await App.CurrentApp.Logger.ErrorAsync("curseforge.manual_download_failed", errorTitle, exception);
            }
            finally
            {
                rows.IsHitTestVisible = true;
                pagination.IsHitTestVisible = true;
            }
        }

        async Task OpenFilePageAsync(CurseForgeManualDownload file)
        {
            var uri = await App.CurrentApp.CurseForgeFilePageResolver.ResolveAsync(file.ProjectId, file.FileId, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (uri is null) throw new InvalidOperationException("找不到 CurseForge 文件页");
            if (!await Windows.System.Launcher.LaunchUriAsync(uri))
            {
                throw new InvalidOperationException(AppLanguageService.Format("项目 {0} · 文件 {1}。请重试。", file.ProjectId, file.FileId));
            }
        }

        async Task ImportFileAsync(CurseForgeManualDownload file)
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(App.CurrentApp.WindowHandle);
            var picker = new FileOpenPicker(windowId) { CommitButtonText = AppLanguageService.T("导入到实例") };
            picker.FileTypeFilter.Add(".jar");
            var selected = await picker.PickSingleFileAsync();
            if (selected is null) return;

            cancellationToken.ThrowIfCancellationRequested();
            await launcherService.ImportCurseForgeManualDownloadAsync(profileId, file, selected.Path, cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;

            pending.Remove(file);
            if (pending.Count == 0)
            {
                dialog.Hide();
            }
            else
            {
                RenderPage();
            }
        }

        previous.Click += (_, _) => { if (action.IsCompleted) { pageIndex--; RenderPage(); } };
        next.Click += (_, _) => { if (action.IsCompleted) { pageIndex++; RenderPage(); } };
        RenderPage();
        dialog.Closed += (_, _) => dialogCancellation.Cancel();
        await DialogHelper.ShowSafeAsync(dialog, xamlRoot);
        dialogCancellation.Cancel();
        await action;
    }
}
