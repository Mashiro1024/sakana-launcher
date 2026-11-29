using Sakana.Application;
using Sakana.App.Services;
using Sakana.Domain;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Sakana.App.Pages;

public sealed partial class AccountsPage : Page
{
    private readonly IMinecraftAccountService _accountService;
    private CancellationTokenSource? _signInCancellation;
    private string _clientId = string.Empty;
    private string _accountStatus = "尚未连接账户";
    private bool _isConnected;
    private bool _isPkceWaiting;
    private bool _switchToDeviceCodeRequested;
    private Uri? _activePkceAuthorizeUri;

    public AccountsPage() : this(App.CurrentApp.MinecraftAccountService)
    {
    }

    public AccountsPage(IMinecraftAccountService accountService)
    {
        _accountService = accountService;
        InitializeComponent();
        Loaded += Page_Loaded;
        Unloaded += Page_Unloaded;
        ActualThemeChanged += Page_ActualThemeChanged;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshAccountStateAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e)
    {
        _signInCancellation?.Cancel();
        ActualThemeChanged -= Page_ActualThemeChanged;
    }

    private async void Page_ActualThemeChanged(FrameworkElement sender, object args)
    {
        try
        {
            AccountStatusDot.Fill = ThemeBrushHelper.GetBrush(this, _isConnected ? "SakanaSuccessBrush" : "SakanaMutedBrush");
            await RefreshSavedAccountsAsync();
        }
        catch
        {
        }
    }

    private async Task RefreshAccountStateAsync()
    {
        try
        {
            _clientId = LauncherSettings.MicrosoftOAuthClientId;
            await RefreshSavedAccountsAsync();
            var session = await _accountService.GetCurrentSessionAsync(_clientId);
            if (session is null)
            {
                await RefreshSavedAccountsAsync();
                SetDisconnected("尚未连接账户");
                ActiveAccountAvatarImage.Source = null;
                ActiveAccountAvatarImage.Visibility = Visibility.Collapsed;
                ActiveAccountFallbackIcon.Visibility = Visibility.Visible;
                return;
            }

            SetConnected(session.PlayerName);
            _ = LoadActiveAccountAvatarAsync(session.PlayerUuid, session.PlayerName);
            await RefreshSavedAccountsAsync();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.refresh_failed", "Could not refresh the connected Minecraft account.", exception);
            SetDisconnected("账户状态无法验证", canSignOut: true);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "账户状态无法验证";
            AccountInfoBar.Message = exception.Message;
            AccountInfoBar.IsOpen = true;
            if (exception is MinecraftClientIdNotAuthorizedException)
            {
                ShowClientIdAuthorizationRequired();
            }
        }
    }

    private async Task LoadActiveAccountAvatarAsync(string playerUuid, string playerName)
    {
        try
        {
            var img = await App.CurrentApp.PlayerAvatarService.GetAvatarImageAsync(playerUuid, playerName);
            if (img is not null)
            {
                ActiveAccountAvatarImage.Source = img;
                ActiveAccountAvatarImage.Visibility = Visibility.Visible;
                ActiveAccountFallbackIcon.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
        }
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        if (SignInProgress.IsActive)
        {
            return;
        }

        _switchToDeviceCodeRequested = false;
        _activePkceAuthorizeUri = null;
        try
        {
            AccountInfoBar.ActionButton = null;
            AccountInfoBar.IsOpen = false;
            ClientIdApprovalLink.Visibility = Visibility.Collapsed;
            _clientId = LauncherSettings.MicrosoftOAuthClientId;

            _signInCancellation = new CancellationTokenSource();
            _isPkceWaiting = true;
            SetBusy(true, "正在系统浏览器中打开 Microsoft 安全登录（PKCE）…", allowDeviceCodeSwitch: true);

            var session = await _accountService.SignInWithBrowserPkceAsync(
                _clientId,
                uri =>
                {
                    _activePkceAuthorizeUri = uri;
                    _ = Windows.System.Launcher.LaunchUriAsync(uri);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_isPkceWaiting) return;
                        var reopenBtn = new Button { Content = AppLanguageService.T("重新打开授权页") };
                        reopenBtn.Click += (_, _) =>
                        {
                            if (_activePkceAuthorizeUri is { } targetUri)
                            {
                                _ = Windows.System.Launcher.LaunchUriAsync(targetUri);
                            }
                        };
                        AccountInfoBar.ActionButton = reopenBtn;
                        AccountInfoBar.Severity = InfoBarSeverity.Informational;
                        AccountInfoBar.Title = "等待浏览器完成 Microsoft 授权…";
                        AccountInfoBar.Message = "完成后会自动回到本窗口。若浏览器提示 redirect_uri 无效，请确认 Entra ID「移动和桌面应用程序」已添加 http://localhost，或直接点击下方「改用设备代码登录」。";
                        AccountInfoBar.IsOpen = true;
                    });
                },
                _signInCancellation.Token);

            _isPkceWaiting = false;
            AccountInfoBar.ActionButton = null;
            App.CurrentApp.BringMainWindowToForeground();
            SetConnected(session.PlayerName);
            _ = LoadActiveAccountAvatarAsync(session.PlayerUuid, session.PlayerName);
            await RefreshSavedAccountsAsync();
            App.CurrentApp.NotifyAccountStateChanged();
            AccountInfoBar.Severity = InfoBarSeverity.Success;
            AccountInfoBar.Title = "账户已连接";
            AccountInfoBar.Message = AppLanguageService.Format("已通过浏览器安全授权（PKCE）验证 Minecraft Java Edition 资料：{0}。", session.PlayerName);
            AccountInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync("account.sign_in_succeeded", "A Minecraft Java Edition account was connected via OAuth PKCE.");
        }
        catch (OperationCanceledException)
        {
            _isPkceWaiting = false;
            AccountInfoBar.ActionButton = null;
            if (!_switchToDeviceCodeRequested)
            {
                AccountInfoBar.Severity = InfoBarSeverity.Informational;
                AccountInfoBar.Title = "登录已取消";
                AccountInfoBar.Message = "没有更改已保存的账户。如暂未配置 http://localhost 重定向 URI，可点击「设备代码登录（备用）」。";
                AccountInfoBar.IsOpen = true;
            }
        }
        catch (MinecraftClientIdNotAuthorizedException exception)
        {
            _isPkceWaiting = false;
            AccountInfoBar.ActionButton = null;
            await App.CurrentApp.Logger.ErrorAsync("account.client_id_not_authorized", "Minecraft Services rejected the configured Microsoft client ID.", exception);
            ShowClientIdAuthorizationRequired();
        }
        catch (Exception exception)
        {
            _isPkceWaiting = false;
            AccountInfoBar.ActionButton = null;
            await App.CurrentApp.Logger.ErrorAsync("account.sign_in_pkce_failed", "Microsoft/Minecraft PKCE browser sign-in failed.", exception);
            SetDisconnected("登录未完成", canSignOut: SavedAccountsListPanel.Children.Count > 0);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "浏览器安全登录失败";
            AccountInfoBar.Message = AppLanguageService.Format("{0}（也可点击「设备代码登录（备用）」完成登录）", exception.Message);
            AccountInfoBar.IsOpen = true;
        }
        finally
        {
            _isPkceWaiting = false;
            _activePkceAuthorizeUri = null;
            SetBusy(false, string.Empty);
            _signInCancellation?.Dispose();
            _signInCancellation = null;
        }

        if (_switchToDeviceCodeRequested)
        {
            _switchToDeviceCodeRequested = false;
            await StartDeviceCodeSignInAsync();
        }
    }

    private async void SignInDeviceCode_Click(object sender, RoutedEventArgs e)
    {
        if (SignInProgress.IsActive)
        {
            if (_isPkceWaiting)
            {
                _switchToDeviceCodeRequested = true;
                try { _signInCancellation?.Cancel(); } catch { }
            }

            return;
        }

        await StartDeviceCodeSignInAsync();
    }

    private async Task StartDeviceCodeSignInAsync()
    {
        try
        {
            AccountInfoBar.ActionButton = null;
            AccountInfoBar.IsOpen = false;
            ClientIdApprovalLink.Visibility = Visibility.Collapsed;
            _clientId = LauncherSettings.MicrosoftOAuthClientId;

            _signInCancellation = new CancellationTokenSource();
            SetBusy(true, "正在向 Microsoft 请求设备登录代码…");
            var prompt = await _accountService.BeginSignInAsync(_clientId, _signInCancellation.Token);

            var codeBox = new TextBox
            {
                Text = prompt.UserCode,
                IsReadOnly = true,
                FontSize = 24,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var copyButton = new Button { Content = "复制代码", HorizontalAlignment = HorizontalAlignment.Left };
            copyButton.Click += (_, _) =>
            {
                var package = new DataPackage();
                package.SetText(prompt.UserCode);
                Clipboard.SetContent(package);
                AccountInfoBar.Severity = InfoBarSeverity.Success;
                AccountInfoBar.Message = "登录代码已复制。";
                AccountInfoBar.IsOpen = true;
            };
            var dialogContent = new StackPanel { Spacing = 12, Width = 420 };
            dialogContent.Children.Add(new TextBlock
            {
                Text = "在浏览器中打开 Microsoft 登录页面，输入以下一次性代码并完成账户授权。",
                TextWrapping = TextWrapping.Wrap
            });
            dialogContent.Children.Add(new HyperlinkButton
            {
                Content = prompt.VerificationUri,
                NavigateUri = new Uri(prompt.VerificationUri),
                Padding = new Thickness(0)
            });
            dialogContent.Children.Add(codeBox);
            dialogContent.Children.Add(copyButton);
            dialogContent.Children.Add(new TextBlock
            {
                Text = $"代码约 {Math.Max(1, prompt.ExpiresInSeconds / 60)} 分钟后过期。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });

            SetBusy(false, string.Empty);
            var dialog = new ContentDialog
            {
                Title = "设备代码登录（备用）",
                Content = dialogContent,
                PrimaryButtonText = "我已完成授权",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot
            };

            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
            {
                return;
            }

            AccountInfoBar.IsOpen = false;
            SetBusy(true, "正在验证 Microsoft 与 Minecraft 账户…");
            var session = await _accountService.CompleteSignInAsync(_clientId, prompt, _signInCancellation.Token);
            SetConnected(session.PlayerName);
            _ = LoadActiveAccountAvatarAsync(session.PlayerUuid, session.PlayerName);
            await RefreshSavedAccountsAsync();
            App.CurrentApp.NotifyAccountStateChanged();
            AccountInfoBar.Severity = InfoBarSeverity.Success;
            AccountInfoBar.Title = "账户已连接";
            AccountInfoBar.Message = AppLanguageService.Format("已通过设备代码验证 Minecraft Java Edition 资料：{0}。", session.PlayerName);
            AccountInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync("account.sign_in_succeeded", "A Minecraft Java Edition account was connected via device code.");
        }
        catch (OperationCanceledException)
        {
            AccountInfoBar.Severity = InfoBarSeverity.Informational;
            AccountInfoBar.Title = "登录已取消";
            AccountInfoBar.Message = "没有更改已保存的账户。";
            AccountInfoBar.IsOpen = true;
        }
        catch (MinecraftClientIdNotAuthorizedException exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.client_id_not_authorized", "Minecraft Services rejected the configured Microsoft client ID.", exception);
            ShowClientIdAuthorizationRequired();
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.sign_in_failed", "Microsoft/Minecraft device-code sign-in failed.", exception);
            SetDisconnected("登录未完成", canSignOut: SavedAccountsListPanel.Children.Count > 0);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "账户登录失败";
            AccountInfoBar.Message = exception.Message;
            AccountInfoBar.IsOpen = true;
        }
        finally
        {
            SetBusy(false, string.Empty);
            _signInCancellation?.Dispose();
            _signInCancellation = null;
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _accountService.SignOutAsync();
            await RefreshAccountStateAsync();
            App.CurrentApp.NotifyAccountStateChanged();
            AccountInfoBar.Severity = InfoBarSeverity.Success;
            AccountInfoBar.Title = "已退出当前账户";
            AccountInfoBar.Message = "当前账户凭据已从此设备移除；如果还有其他已保存账户，Sakana 已自动切换。";
            AccountInfoBar.IsOpen = true;
            await App.CurrentApp.Logger.InformationAsync("account.sign_out_succeeded", "The active Microsoft account credential was removed.");
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.sign_out_failed", "Could not clear Microsoft account credentials.", exception);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "无法退出登录";
            AccountInfoBar.Message = "请查看 Sakana 日志。";
            AccountInfoBar.IsOpen = true;
        }
    }

    private void CancelSignIn_Click(object sender, RoutedEventArgs e) => _signInCancellation?.Cancel();

    private void OpenSkinsPage_Click(object sender, RoutedEventArgs e) =>
        App.CurrentApp.RequestNavigation("skins");

    private async void ManageMinecraftSkin_Click(object sender, RoutedEventArgs e)
    {
        const string skinProfileUrl = "https://www.minecraft.net/en-us/msaprofile/mygames/editskin";
        try
        {
            var launched = await Windows.System.Launcher.LaunchUriAsync(new Uri(skinProfileUrl));
            if (!launched)
            {
                AccountInfoBar.Severity = InfoBarSeverity.Warning;
                AccountInfoBar.Title = "无法打开 Minecraft 账户页面";
                AccountInfoBar.Message = "请检查 Windows 的默认浏览器设置，然后重试。";
                AccountInfoBar.IsOpen = true;
            }
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.open_skin_profile_failed", "Could not open the official Minecraft Java skin profile page.", exception);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "无法打开 Minecraft 账户页面";
            AccountInfoBar.Message = exception.Message;
            AccountInfoBar.IsOpen = true;
        }
    }

    private async Task RefreshSavedAccountsAsync()
    {
        var accounts = await _accountService.GetAccountsAsync(_clientId);
        SavedAccountsListPanel.Children.Clear();
        SavedAccountsCard.Visibility = accounts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        AccountsEmptyText.Visibility = accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var account in accounts)
        {
            var rowGrid = new Grid { ColumnSpacing = 14, VerticalAlignment = VerticalAlignment.Center };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(12),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaAccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(account.PlayerName) ? "M" : account.PlayerName[..1].ToUpperInvariant(),
                    FontSize = 15,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = ThemeBrushHelper.GetBrush(this, "SakanaAccentBrush")
                }
            };
            rowGrid.Children.Add(avatar);

            var identity = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            nameRow.Children.Add(new TextBlock
            {
                Text = account.PlayerName,
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (account.IsActive)
            {
                nameRow.Children.Add(new Border
                {
                    Padding = new Thickness(8, 2, 8, 2),
                    CornerRadius = new CornerRadius(10),
                    Background = ThemeBrushHelper.GetBrush(this, "SakanaSuccessSoftBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "当前使用",
                        FontSize = 11,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush")
                    }
                });
            }

            identity.Children.Add(nameRow);
            var uuidText = new TextBlock
            {
                Text = account.NeedsVerification
                    ? "需要重新验证账户资料"
                    : $"UUID {ShortenUuid(account.PlayerUuid)}",
                FontSize = 12,
                Foreground = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush")
            };
            if (!account.NeedsVerification && !string.IsNullOrWhiteSpace(account.PlayerUuid))
            {
                ToolTipService.SetToolTip(uuidText, account.PlayerUuid);
            }

            identity.Children.Add(uuidText);
            Grid.SetColumn(identity, 1);
            rowGrid.Children.Add(identity);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (!account.IsActive && !account.NeedsVerification)
            {
                var makeCurrentButton = new Button { Content = "设为当前", Tag = account.PlayerUuid };
                makeCurrentButton.Click += SetActiveAccount_Click;
                actions.Children.Add(makeCurrentButton);
            }

            if (!account.NeedsVerification && !string.IsNullOrWhiteSpace(account.PlayerUuid))
            {
                var copyUuidButton = new Button
                {
                    Content = "复制 UUID",
                    Tag = account.PlayerUuid
                };
                copyUuidButton.Click += (_, _) =>
                {
                    var package = new DataPackage();
                    package.SetText(account.PlayerUuid);
                    Clipboard.SetContent(package);
                    AccountInfoBar.Severity = InfoBarSeverity.Success;
                    AccountInfoBar.Title = "已复制";
                    AccountInfoBar.Message = AppLanguageService.Format("已复制 {0} 的 UUID。", account.PlayerName);
                    AccountInfoBar.IsOpen = true;
                };
                actions.Children.Add(copyUuidButton);
            }

            var removeButton = new Button { Content = "移除", Tag = account.PlayerUuid };
            removeButton.Click += RemoveSavedAccount_Click;
            actions.Children.Add(removeButton);
            Grid.SetColumn(actions, 2);
            rowGrid.Children.Add(actions);

            SavedAccountsListPanel.Children.Add(new Border
            {
                Padding = new Thickness(14, 11, 14, 11),
                CornerRadius = new CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, "SakanaSurfaceRaisedBrush"),
                Child = rowGrid
            });
        }

        AppLanguageService.ApplyToElementTree(SavedAccountsListPanel);
    }

    private static string ShortenUuid(string? uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid) || uuid.Length <= 16)
        {
            return uuid ?? string.Empty;
        }

        return $"{uuid[..8]}…{uuid[^6..]}";
    }

    private async void SetActiveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string playerUuid } || string.IsNullOrWhiteSpace(playerUuid))
        {
            return;
        }

        try
        {
            await _accountService.SetActiveAccountAsync(playerUuid);
            await RefreshAccountStateAsync();
            App.CurrentApp.NotifyAccountStateChanged();
            AccountInfoBar.Severity = InfoBarSeverity.Success;
            AccountInfoBar.Title = "已切换账户";
            AccountInfoBar.Message = "后续启动 Minecraft 时将使用此账户。";
            AccountInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.switch_failed", "Could not switch the active Minecraft account.", exception);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "无法切换账户";
            AccountInfoBar.Message = exception.Message;
            AccountInfoBar.IsOpen = true;
        }
    }

    private async void RemoveSavedAccount_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string playerUuid })
        {
            return;
        }

        try
        {
            var account = (await _accountService.GetAccountsAsync(_clientId))
                .FirstOrDefault(item => string.Equals(item.PlayerUuid, playerUuid, StringComparison.OrdinalIgnoreCase));
            var dialog = new ContentDialog
            {
                Title = "移除此账户？",
                Content = $"将从此设备移除“{account?.PlayerName ?? "待验证的账户"}”的加密登录凭据。之后仍可重新登录。",
                PrimaryButtonText = "移除账户",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };

            if (await DialogHelper.ShowSafeAsync(dialog, XamlRoot) != ContentDialogResult.Primary)
            {
                return;
            }

            await _accountService.RemoveAccountAsync(playerUuid);
            await RefreshAccountStateAsync();
            App.CurrentApp.NotifyAccountStateChanged();
            AccountInfoBar.Severity = InfoBarSeverity.Success;
            AccountInfoBar.Title = "账户已移除";
            AccountInfoBar.Message = "该账户的加密登录凭据已从此设备删除。";
            AccountInfoBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            await App.CurrentApp.Logger.ErrorAsync("account.remove_failed", "Could not remove a saved Minecraft account.", exception);
            AccountInfoBar.Severity = InfoBarSeverity.Error;
            AccountInfoBar.Title = "无法移除账户";
            AccountInfoBar.Message = exception.Message;
            AccountInfoBar.IsOpen = true;
        }
    }

    private void ShowClientIdAuthorizationRequired()
    {
        _isConnected = false;
        _accountStatus = "等待 Minecraft 应用授权";
        AccountStatusText.Text = _accountStatus;
        AccountStatusDot.Fill = ThemeBrushHelper.GetBrush(this, "SakanaWarningBrush");
        SignInButton.Visibility = Visibility.Visible;
        SignOutButton.Visibility = SavedAccountsListPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ClientIdApprovalLink.Visibility = Visibility.Visible;
        AccountInfoBar.Severity = InfoBarSeverity.Warning;
        AccountInfoBar.Title = "Minecraft 应用授权已获批";
        AccountInfoBar.Message = "Microsoft 与 Xbox 验证已通过，但 Minecraft Services 仍拒绝当前应用的 Client ID。Sakana 使用的应用已通过审核；请确认审核对应此版本使用的 Client ID，并稍后重试。";
        AccountInfoBar.IsOpen = true;
    }

    private void SetConnected(string playerName)
    {
        _isConnected = true;
        ClientIdApprovalLink.Visibility = Visibility.Collapsed;
        _accountStatus = AppLanguageService.T($"{playerName} · Microsoft 已就绪");
        AccountStatusText.Text = _accountStatus;
        AccountStatusDot.Fill = ThemeBrushHelper.GetBrush(this, "SakanaSuccessBrush");
        SignInButton.Content = AppLanguageService.T("添加账户（PKCE）");
        SignInButton.Visibility = Visibility.Visible;
        DeviceCodeSignInButton.Visibility = Visibility.Visible;
        SignOutButton.Visibility = Visibility.Visible;
    }

    private void SetDisconnected(string status, bool canSignOut = false)
    {
        _isConnected = false;
        ClientIdApprovalLink.Visibility = Visibility.Collapsed;
        _accountStatus = AppLanguageService.T(status);
        AccountStatusText.Text = _accountStatus;
        AccountStatusDot.Fill = ThemeBrushHelper.GetBrush(this, "SakanaMutedBrush");
        SignInButton.Content = AppLanguageService.T("浏览器安全登录（推荐）");
        SignInButton.Visibility = Visibility.Visible;
        DeviceCodeSignInButton.Visibility = Visibility.Visible;
        SignOutButton.Visibility = canSignOut ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool isBusy, string message, bool allowDeviceCodeSwitch = false)
    {
        SignInProgress.IsActive = isBusy;
        SignInProgress.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        SignInButton.IsEnabled = !isBusy;
        DeviceCodeSignInButton.IsEnabled = !isBusy || allowDeviceCodeSwitch;
        DeviceCodeSignInButton.Content = AppLanguageService.T(allowDeviceCodeSwitch ? "改用设备代码登录" : "设备代码登录（备用）");
        SignOutButton.IsEnabled = !isBusy;
        CancelSignInButton.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        AccountStatusText.Text = isBusy ? AppLanguageService.T(message) : _accountStatus;
    }
}
