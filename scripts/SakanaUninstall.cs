using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal static class SakanaUninstall
{
    private const string Title = "Sakana Launcher";
    private const uint YesNo = 0x04;
    private const uint YesNoCancel = 0x03;
    private const uint DefaultNo = 0x100;
    private const uint Warning = 0x30;
    private const uint Information = 0x40;
    private const int Yes = 6;
    private const int No = 7;
    private static readonly bool Chinese = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";

    [STAThread]
    public static int Main(string[] args)
    {
        var quiet = args.Length == 2 && args[1] == "--silent";
        if (args.Length != 1 && !quiet) return 1;

        try
        {
            var root = SakanaInstallLifecycle.NormalizeRoot(args[0]);
            var keep = true;
            string retainedPath;
            using (SakanaInstallLifecycle.AcquireLock(root))
            {
                if (!SakanaInstallLifecycle.IsSakanaInstall(root))
                    throw new IOException(Text("找不到已安装的 Sakana Launcher。", "The Sakana Launcher installation was not found."));
                SakanaSetupData.RequireSafeCleanup(root);
                if (SakanaInstallLifecycle.HasActiveAndRetainedGames(root))
                    throw SakanaInstallLifecycle.DataConflict(root);

                if (!quiet)
                {
                    var choice = MessageBoxW(IntPtr.Zero,
                        Text("卸载 Sakana Launcher 时要保留游戏数据吗？\n\n选择“是”保留存档、模组和设置，重装后自动恢复。选择“否”可继续确认删除游戏数据。",
                            "Keep game data when uninstalling Sakana Launcher?\n\nSelect Yes to keep worlds, mods, and settings and restore them on reinstall. Select No to continue to the data deletion confirmation."),
                        Title, YesNoCancel | Information);
                    if (choice != Yes && choice != No) return 0;
                    if (choice == No)
                    {
                        if (MessageBoxW(IntPtr.Zero,
                            Text("要永久删除此安装目录里的游戏数据吗？\n\n" + SakanaInstallLifecycle.Games(root),
                                "Permanently delete the game data in this installation folder?\n\n" + SakanaInstallLifecycle.Games(root)),
                            Title, YesNo | DefaultNo | Warning) != Yes) return 0;
                        keep = false;
                    }
                }

                SakanaInstallLifecycle.RequireNoRunningProcessesUnderRoot(root);
                var movedGamesOut = false;
                if (keep)
                {
                    var hadActiveGames = SakanaInstallLifecycle.PlainDirectoryExists(SakanaInstallLifecycle.Games(root));
                    SakanaInstallLifecycle.RetainGames(root);
                    movedGamesOut = hadActiveGames;
                }
                else
                {
                    SakanaInstallLifecycle.RestoreGames(root);
                }

                retainedPath = SakanaInstallLifecycle.RetainedGames(root);

                try
                {
                    var info = new ProcessStartInfo(Path.Combine(root, "Update.exe"), "uninstall --silent")
                    {
                        UseShellExecute = false,
                        WorkingDirectory = SakanaInstallLifecycle.SupportDirectory(root),
                        CreateNoWindow = true
                    };
                    using (var updater = Process.Start(info))
                    {
                        if (updater == null) throw new IOException("Could not start the uninstaller.");
                        updater.WaitForExit();
                        if (updater.ExitCode != 0) throw new IOException("The Windows uninstaller returned exit code " + updater.ExitCode + ".");
                    }
                }
                catch (Exception uninstallError)
                {
                    if (movedGamesOut && SakanaInstallLifecycle.PlainDirectoryExists(retainedPath))
                    {
                        if (Directory.Exists(root) && !SakanaInstallLifecycle.PlainDirectoryExists(SakanaInstallLifecycle.Games(root)))
                        {
                            try { SakanaInstallLifecycle.RestoreGames(root); }
                            catch (IOException) { }
                        }

                        if (SakanaInstallLifecycle.PlainDirectoryExists(retainedPath))
                        {
                            throw new IOException(
                                uninstallError.Message + "\n\n" +
                                Text("游戏数据已安全保留在：\n", "Game data is safely preserved in:\n") + retainedPath,
                                uninstallError);
                        }
                    }

                    throw;
                }

                // The native updater schedules a final deletion after it exits. Keep the setup
                // lock until the original directory is gone so reinstall cannot race that cleanup.
                var wait = Stopwatch.StartNew();
                while (Directory.Exists(root) && wait.ElapsedMilliseconds < 10000) Thread.Sleep(125);
                if (Directory.Exists(root)) throw new IOException(Text("无法完全移除程序目录：\n", "Could not completely remove the program directory:\n") + root);
            }

            if (!keep && !Directory.Exists(retainedPath))
            {
                ScheduleSupportDirectorySelfCleanup(root);
            }

            if (!quiet && Directory.Exists(retainedPath))
                MessageBoxW(IntPtr.Zero, Text("已卸载，游戏数据保留在：\n", "Sakana Launcher was uninstalled. Game data was kept in:\n") + retainedPath, Title, Information);
            return 0;
        }
        catch (Exception exception)
        {
            if (!quiet) MessageBoxW(IntPtr.Zero, exception.Message, Title, 0x10);
            return 1;
        }
    }

    private static void ScheduleSupportDirectorySelfCleanup(string root)
    {
        try
        {
            var support = SakanaInstallLifecycle.SupportDirectory(root);
            if (!SakanaInstallLifecycle.PlainDirectoryExists(support)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(support))
            {
                var name = Path.GetFileName(entry);
                if (!string.Equals(name, "install.lock", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(name, SakanaInstallLifecycle.UninstallExeName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            var lockPath = Path.Combine(support, "install.lock");
            var exePath = Path.Combine(support, SakanaInstallLifecycle.UninstallExeName);
            var command = "/d /c \"ping -n 3 127.0.0.1 >nul & del /f /q " +
                SakanaInstallLifecycle.QuoteArgument(lockPath) + " " +
                SakanaInstallLifecycle.QuoteArgument(exePath) + " >nul 2>&1 & rmdir " +
                SakanaInstallLifecycle.QuoteArgument(support) + " >nul 2>&1\"";
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            };
            using (Process.Start(startInfo)) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static string Text(string chinese, string english) { return Chinese ? chinese : english; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
