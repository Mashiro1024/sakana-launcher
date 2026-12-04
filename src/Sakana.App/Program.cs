using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Velopack;

namespace Sakana.App;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Let Velopack process install / update / uninstall hooks before WinUI 3 initializes.
        // In Debug, Portable ZIP, and MSIX builds this returns immediately as a no-op.
        VelopackApp.Build()
            .OnAfterUpdateFastCallback(_ => EnsureUninstallRegistration())
            .Run();

        if (Environment.GetEnvironmentVariable(SakanaInstallLifecycle.DeferFirstRunEnvironmentVariable) == "1") return;
        if (!PrepareInstalledStartup()) return;

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }

    private static string? FindInstallerRoot()
    {
        var current = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (!string.Equals(Path.GetFileName(current), "current", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(current, SakanaInstallLifecycle.UninstallExeName))) return null;

        var root = Path.GetDirectoryName(current);
        return root is not null && SakanaInstallLifecycle.IsSakanaInstall(root) ? root : null;
    }

    private static bool PrepareInstalledStartup()
    {
        try
        {
            if (FindInstallerRoot() is not { } root) return true;
            using var installLock = SakanaInstallLifecycle.AcquireLock(root);
            SakanaInstallLifecycle.RestoreGames(root);
            EnsureUninstallRegistration();
            return true;
        }
        catch (Exception exception) when (IsInstallerStateException(exception))
        {
            MessageBoxW(IntPtr.Zero, exception.Message, "Sakana Launcher", 0x10);
            return false;
        }
    }

    private static void EnsureUninstallRegistration()
    {
        try
        {
            if (FindInstallerRoot() is { } root) SakanaInstallLifecycle.RegisterUninstaller(root);
        }
        catch (Exception exception) when (IsInstallerStateException(exception))
        {
            System.Diagnostics.Trace.TraceWarning("Could not register the Sakana uninstaller: {0}", exception.Message);
        }
    }

    private static bool IsInstallerStateException(Exception exception) => exception is
        IOException or UnauthorizedAccessException or System.Xml.XmlException or System.Security.SecurityException;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
