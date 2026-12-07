using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Sakana.Domain;

namespace Sakana.App.Services;

/// <summary>
/// Serializes WinUI 3 ContentDialog invocations across the window to prevent
/// concurrent ShowAsync() COMExceptions and null XamlRoot crashes after navigation.
/// </summary>
public static class DialogHelper
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<ContentDialogResult?> ShowSafeAsync(
        ContentDialog dialog,
        XamlRoot? xamlRoot,
        bool waitIfBusy = false)
    {
        if (xamlRoot is null)
        {
            return null;
        }

        var acquired = waitIfBusy
            ? await WaitGateAsync()
            : await Gate.WaitAsync(0);
        if (!acquired)
        {
            return null;
        }

        try
        {
            PrepareDialog(dialog, xamlRoot);
            return await dialog.ShowAsync();
        }
        catch (COMException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<bool> ShowInstanceNameFormAsync(
        ContentDialog form,
        FrameworkElement owner,
        TextBox nameInput,
        bool validateUntrimmedName = false)
    {
        var returningFromError = false;
        void RestoreNameFocus(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            if (returningFromError)
            {
                nameInput.Focus(FocusState.Programmatic);
            }
        }

        form.Opened += RestoreNameFocus;
        try
        {
            while (await ShowSafeAsync(form, owner.XamlRoot, waitIfBusy: returningFromError) == ContentDialogResult.Primary)
            {
                var name = nameInput.Text;
                var error = validateUntrimmedName ? InstanceDirectoryName.GetNewNameValidationError(name) : null;
                error ??= InstanceDirectoryName.GetNewNameValidationError(name.Trim());
                if (error is null)
                {
                    return true;
                }

                // Only one ContentDialog can be open at a time. Reopen this same form after acknowledgement.
                var errorDialog = new ContentDialog
                {
                    Title = "实例名称无效",
                    Content = new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap },
                    CloseButtonText = "确定",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await ShowSafeAsync(errorDialog, owner.XamlRoot, waitIfBusy: true) is null)
                {
                    return false;
                }

                returningFromError = true;
            }

            return false;
        }
        finally
        {
            form.Opened -= RestoreNameFocus;
        }
    }

    public static async Task RunWithProgressDialogAsync(
        ContentDialog progressDialog,
        XamlRoot? xamlRoot,
        Func<Task> work)
    {
        if (xamlRoot is null)
        {
            await work();
            return;
        }

        await Gate.WaitAsync();
        Task<ContentDialogResult>? dialogTask = null;
        try
        {
            PrepareDialog(progressDialog, xamlRoot);
            dialogTask = progressDialog.ShowAsync().AsTask();
            await work();
        }
        finally
        {
            try { progressDialog.Hide(); } catch { }
            if (dialogTask is not null)
            {
                try { await dialogTask; } catch { }
            }

            Gate.Release();
        }
    }

    private static void PrepareDialog(ContentDialog dialog, XamlRoot xamlRoot)
    {
        if (xamlRoot.Content is FrameworkElement windowRoot)
        {
            // Popup dialogs do not inherit the window's theme override. Copying Default
            // leaves the dialog following Windows when the window does the same.
            dialog.RequestedTheme = App.CurrentApp.IsClassicLayout ? ElementTheme.Light : windowRoot.RequestedTheme;
        }

        if (App.CurrentApp.IsClassicLayout)
        {
            var classicButton = (Style)Microsoft.UI.Xaml.Application.Current.Resources["ClassicButtonStyle"];
            dialog.PrimaryButtonStyle ??= classicButton;
            dialog.SecondaryButtonStyle ??= classicButton;
            dialog.CloseButtonStyle ??= classicButton;
        }

        AppLanguageService.ApplyToDialog(dialog);
        AppFontService.ApplyToDialog(dialog);
        dialog.XamlRoot = xamlRoot;
    }

    private static async Task<bool> WaitGateAsync()
    {
        await Gate.WaitAsync();
        return true;
    }
}
