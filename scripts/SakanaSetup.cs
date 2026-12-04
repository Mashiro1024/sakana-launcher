using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

// Compiled against the Windows inbox .NET Framework so Setup.exe can run on a clean machine.
internal static class SakanaSetup
{
    [STAThread]
    public static int Main(string[] args)
    {
        var quiet = Array.IndexOf(args, "--silent") >= 0 || Array.IndexOf(args, "-s") >= 0;
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SakanaInstallLifecycle.AppId);
            var options = new List<string>();
            var launchArgs = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg == "--")
                {
                    for (var j = i + 1; j < args.Length; j++) launchArgs.Add(args[j]);
                    break;
                }

                var equals = arg.IndexOf('=');
                var option = equals < 0 ? arg : arg.Substring(0, equals);
                if (option == "--installto" || option == "-t")
                {
                    root = Path.GetFullPath(ReadOptionValue(args, ref i, arg, equals));
                }
                else if (option == "--log" || option == "-l")
                {
                    options.Add("--log");
                    options.Add(ReadOptionValue(args, ref i, arg, equals));
                }
                else if (arg == "--silent" || arg == "-s")
                {
                    quiet = true;
                }
                else if (arg == "--verbose" || arg == "-v")
                {
                    options.Add("--verbose");
                }
                else
                {
                    throw new ArgumentException("Unsupported Setup option: " + arg);
                }
            }

            root = SakanaInstallLifecycle.NormalizeRoot(root);
            var cleanupEmptySupport = false;
            try
            {
                using (SakanaInstallLifecycle.AcquireLock(root))
                {
                    var useInPlaceUpdate = SakanaInstallLifecycle.IsSakanaInstall(root);
                    if (SakanaInstallLifecycle.HasActiveAndRetainedGames(root))
                        throw SakanaInstallLifecycle.DataConflict(root);

                    if (!useInPlaceUpdate)
                    {
                        SakanaSetupData.RequireSafeCleanup(root);
                    }

                    SakanaInstallLifecycle.RequireNoRunningProcessesUnderRoot(root);

                    var retainedInSetup = false;
                    try
                    {
                        Install(root, useInPlaceUpdate, quiet, options, ref retainedInSetup);
                        var registered = false;
                        try
                        {
                            registered = SakanaInstallLifecycle.RegisterUninstaller(root);
                        }
                        finally
                        {
                            SakanaInstallLifecycle.RestoreGames(root);
                        }

                        if (!registered)
                            throw new IOException("Setup could not register the Sakana uninstaller.");
                    }
                    catch (Exception installError)
                    {
                        if (retainedInSetup)
                        {
                            var retained = SakanaInstallLifecycle.RetainedGames(root);
                            if (SakanaInstallLifecycle.PlainDirectoryExists(retained))
                            {
                                if (Directory.Exists(root) && !SakanaInstallLifecycle.PlainDirectoryExists(SakanaInstallLifecycle.Games(root)))
                                {
                                    try { SakanaInstallLifecycle.RestoreGames(root); }
                                    catch (IOException) { }
                                }

                                if (SakanaInstallLifecycle.PlainDirectoryExists(retained))
                                {
                                    throw new IOException(installError.Message + "\n\nGame data is safely preserved in:\n" + retained, installError);
                                }
                            }
                        }

                        throw;
                    }
                }
            }
            catch
            {
                cleanupEmptySupport = true;
                throw;
            }
            finally
            {
                if (cleanupEmptySupport)
                {
                    SakanaInstallLifecycle.TryCleanupEmptySupportDirectory(root);
                }
            }

            if (!quiet)
            {
                var current = Path.Combine(root, "current");
                using (Process.Start(new ProcessStartInfo(Path.Combine(current, "Sakana_Launcher.exe"),
                    string.Join(" ", launchArgs.ConvertAll(SakanaInstallLifecycle.QuoteArgument)))
                    { UseShellExecute = false, WorkingDirectory = current })) { }
            }

            return 0;
        }
        catch (Exception exception)
        {
            if (!quiet) MessageBoxW(IntPtr.Zero, exception.Message, "Sakana Launcher Setup", 0x10);
            return 1;
        }
    }

    private static void Install(string root, bool useInPlaceUpdate, bool quiet, List<string> options, ref bool retainedInSetup)
    {
        var scratch = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "SakanaSetup-" + Guid.NewGuid().ToString("N"))).FullName;
        var payloadPath = Path.Combine(scratch, useInPlaceUpdate ? "Sakana_Launcher-full.nupkg" : "VelopackSetup.exe");
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var payload = assembly.GetManifestResourceStream("VelopackSetup"))
            using (var output = new FileStream(payloadPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (useInPlaceUpdate)
                {
                    using (var sizeFile = new StreamReader(assembly.GetManifestResourceStream("FullPackageSize")))
                    {
                        var size = long.Parse(sizeFile.ReadToEnd(), CultureInfo.InvariantCulture);
                        payload.Seek(-size, SeekOrigin.End);
                    }
                }
                payload.CopyTo(output);
            }

            string installer;
            if (useInPlaceUpdate)
            {
                installer = Path.Combine(root, "Update.exe");
                if (quiet) options.Add("--silent");
                options.AddRange(new[] { "apply", "--package", payloadPath, "--norestart" });
            }
            else
            {
                // The native installer clears its destination. Move any remaining Games out
                // first. The outer setup restores data before a non-silent first launch.
                var hadActiveGames = SakanaInstallLifecycle.PlainDirectoryExists(SakanaInstallLifecycle.Games(root));
                SakanaInstallLifecycle.RetainGames(root);
                retainedInSetup = hadActiveGames;
                installer = payloadPath;
                options.AddRange(new[] { "--installto", root });
                if (quiet) options.Add("--silent");
            }

            var startInfo = new ProcessStartInfo(installer,
                string.Join(" ", options.ConvertAll(SakanaInstallLifecycle.QuoteArgument)))
                { UseShellExecute = false, WorkingDirectory = scratch };
            if (!useInPlaceUpdate && !quiet)
            {
                // Velopack 1.2.161 rejects trailing app arguments in Setup. Defer its
                // first-run launch until the outer installer has restored Games.
                startInfo.EnvironmentVariables[SakanaInstallLifecycle.DeferFirstRunEnvironmentVariable] = "1";
            }

            using (var process = Process.Start(startInfo))
            {
                if (process == null) throw new IOException("Could not start the Windows installer.");
                process.WaitForExit();
                if (process.ExitCode != 0) throw new IOException("The Windows installer returned exit code " + process.ExitCode + ".");
            }
        }
        finally
        {
            try
            {
                File.Delete(payloadPath);
                Directory.Delete(scratch);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ReadOptionValue(string[] args, ref int i, string arg, int equals)
    {
        if (equals >= 0) return arg.Substring(equals + 1);
        if (++i >= args.Length) throw new ArgumentException("Setup option requires a value: " + arg);
        return args[i];
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
