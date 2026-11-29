using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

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
            AppLanguageService.ApplyToDialog(dialog);
            AppFontService.ApplyToDialog(dialog);
            dialog.XamlRoot = xamlRoot;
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
            AppLanguageService.ApplyToDialog(progressDialog);
            AppFontService.ApplyToDialog(progressDialog);
            progressDialog.XamlRoot = xamlRoot;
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

    private static async Task<bool> WaitGateAsync()
    {
        await Gate.WaitAsync();
        return true;
    }
}
