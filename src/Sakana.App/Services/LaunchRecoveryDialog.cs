using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sakana.Application;
using Sakana.Domain;

namespace Sakana.App.Services;

internal static class LaunchRecoveryDialog
{
    // null lets the calling page present its usual error for an unrecognized failure.
    public static async Task<bool?> TryRecoverAsync(FrameworkElement owner, Guid profileId, string profileName, Exception failure)
    {
        var account = failure as MinecraftAccountRequiredException;
        var java = failure as MinecraftJavaUnavailableException;
        var repair = failure is MinecraftGameFilesMissingException || java?.CanRepair == true;
        var javaSettings = failure is MinecraftJavaConfigurationException || java is { CanInstall: false, CanRepair: false };
        var accountSetup = failure is MinecraftClientIdNotAuthorizedException;
        if (account is null && java is null && !repair && !javaSettings && !accountSetup) return null;
        if (!owner.IsLoaded || owner.XamlRoot is not { } root) return false;

        var app = App.CurrentApp;
        string title;
        string message;
        string action;
        if (account is not null)
        {
            title = "需要登录 Microsoft 账户";
            message = account.PlayerUuid is null
                ? AppLanguageService.T("请登录后重试启动。")
                : AppLanguageService.T("请使用此实例绑定的 Microsoft 账户重新登录。");
            action = account.PlayerUuid is null ? "登录" : "重新登录";
        }
        else if (accountSetup)
        {
            title = "需要登录 Microsoft 账户";
            message = AppLanguageService.T("请前往账户页查看 Microsoft 登录状态。");
            action = "前往账户页";
        }
        else if (repair)
        {
            title = "需要修复实例";
            message = java is null
                ? AppLanguageService.T("游戏缺少启动所需的文件。修复完成后可以重试启动。")
                : AppLanguageService.T("此实例的托管 Java 运行时不完整。修复完成后可以重试启动。");
            action = "修复实例";
        }
        else
        {
            var major = java?.MajorVersion ?? ((MinecraftJavaConfigurationException)failure).MajorVersion;
            title = "需要兼容的 Java";
            message = AppLanguageService.Format("此实例需要 Java {0}。", major);
            action = javaSettings ? "打开启动设置" : AppLanguageService.Format("安装推荐 Java {0}", major);
        }

        var dialog = CreateDialog(title, $"{profileName}\n\n{message}", action);
        if (account is not null)
            dialog.SecondaryButtonText = account.PlayerUuid is null ? "前往账户页" : "打开启动设置";
        var result = await DialogHelper.ShowSafeAsync(dialog, root);
        if (!owner.IsLoaded) return false;
        if (result == ContentDialogResult.Secondary && account?.PlayerUuid is not null)
        {
            app.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "settings"));
            return false;
        }
        if (result == ContentDialogResult.Secondary || (result == ContentDialogResult.Primary && accountSetup))
        {
            app.RequestNavigation("accounts");
            return false;
        }
        if (result != ContentDialogResult.Primary) return false;
        if (javaSettings)
        {
            app.RequestNavigation("instance-detail", new InstanceDetailNavArgs(profileId, "settings"));
            return false;
        }

        try
        {
            if (account is not null)
            {
                await RunCancellableAsync(owner, root, "正在等待浏览器完成 Microsoft 登录…", token =>
                    app.MinecraftAccountService.SignInWithBrowserPkceAsync(
                        LauncherSettings.MicrosoftOAuthClientId,
                        uri => _ = Windows.System.Launcher.LaunchUriAsync(uri),
                        token, expectedPlayerUuid: account.PlayerUuid));
                app.BringMainWindowToForeground();
            }
            else if (repair)
            {
                IReadOnlyList<CurseForgeManualDownload> pending = [];
                await RunCancellableAsync(owner, root, "正在校验并修复游戏文件…", async token =>
                {
                    pending = await app.LauncherService.RepairProfileAsync(profileId, token);
                });
                if (pending.Count > 0 && owner.IsLoaded)
                {
                    await CurseForgeManualDownloadsDialog.ShowAsync(app.LauncherService, profileId, root);
                    if ((await app.LauncherService.GetPendingCurseForgeDownloadsAsync(profileId)).Count > 0) return false;
                }
            }
            else
            {
                await RunCancellableAsync(owner, root, "正在下载 Java 运行时", token =>
                    app.LauncherService.InstallJavaRuntimeAsync(java!.MajorVersion, cancellationToken: token));
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (MinecraftAccountMismatchException)
        {
            if (!owner.IsLoaded) return false;
            app.BringMainWindowToForeground();
            await OfferAccountsPageAsync(owner, root, AppLanguageService.T("本次登录的账户与实例绑定的账户不同。"));
            return false;
        }
        catch (Exception exception)
        {
            await app.Logger.ErrorAsync("launch.recovery_failed", "The Minecraft launch recovery action failed.", exception);
            if (!owner.IsLoaded) return false;
            var details = SensitiveDataRedactor.Redact(exception.Message);
            if (account is not null)
            {
                await OfferAccountsPageAsync(owner, root, details);
            }
            else
            {
                await DialogHelper.ShowSafeAsync(CreateDialog(repair ? "修复失败" : "安装失败", details, null), root);
            }
            return false;
        }

        if (!owner.IsLoaded) return false;
        var retry = CreateDialog("可以重试启动", profileName, "重试启动");
        return await DialogHelper.ShowSafeAsync(retry, root) == ContentDialogResult.Primary && owner.IsLoaded;
    }

    private static async Task OfferAccountsPageAsync(FrameworkElement owner, XamlRoot root, string message)
    {
        if (owner.IsLoaded &&
            await DialogHelper.ShowSafeAsync(CreateDialog("需要登录 Microsoft 账户", message, "前往账户页"), root) == ContentDialogResult.Primary &&
            owner.IsLoaded)
        {
            App.CurrentApp.RequestNavigation("accounts");
        }
    }

    private static ContentDialog CreateDialog(string title, string message, string? action) =>
        new()
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action ?? string.Empty,
            CloseButtonText = action is null ? "关闭" : "取消",
            DefaultButton = ContentDialogButton.Close
        };

    private static async Task RunCancellableAsync(FrameworkElement owner, XamlRoot root, string title, Func<CancellationToken, Task> work)
    {
        using var cancellation = new CancellationTokenSource();
        var progress = new ContentDialog
        {
            Title = title,
            Content = new ProgressRing { IsActive = true, Width = 32, Height = 32, HorizontalAlignment = HorizontalAlignment.Left },
            CloseButtonText = "取消"
        };
        var working = true;
        progress.Closing += (_, args) =>
        {
            if (!working) return;
            args.Cancel = true;
            if (!cancellation.IsCancellationRequested) cancellation.Cancel();
        };
        void CancelOnUnload(object sender, RoutedEventArgs args) => cancellation.Cancel();
        owner.Unloaded += CancelOnUnload;
        try
        {
            await DialogHelper.RunWithProgressDialogAsync(progress, root, async () =>
            {
                try
                {
                    await work(cancellation.Token);
                }
                finally
                {
                    working = false;
                }
            });
        }
        finally
        {
            owner.Unloaded -= CancelOnUnload;
        }
    }
}
