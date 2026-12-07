using Sakana.App.Services;

namespace Sakana.Tests;

internal static class InstalledGameDataTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Classic layout is opt-in and its icon view does not change the modern library view", () =>
        {
            WithInstallRoot(root =>
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(Path.Combine(root, "ui-preferences.json"),
                    """{"LibraryViewMode":"list","InteractionSoundsEnabled":true,"AppLanguageId":"en-US"}""");
                var old = UiPreferencesStore.Load(root);
                TestRunner.Assert(!old.UseClassicLayout && !old.ClassicLibraryIcons && old.LibraryViewMode == "list",
                    "Older preference files should still open in the saved modern view.");
                UiPreferencesStore.Save(root, old with { UseClassicLayout = true, ClassicLibraryIcons = true });
                var updated = UiPreferencesStore.Load(root);
                TestRunner.Assert(updated.UseClassicLayout && updated.ClassicLibraryIcons && updated.LibraryViewMode == "list" &&
                    updated.AppLanguageId == "en-US" && updated.InteractionSoundsEnabled,
                    "The classic layout must preserve modern view, language, and sound preferences.");
            });
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Uninstall retention restores the same game data after a fresh setup", () =>
        {
            WithInstallRoot(root =>
            {
                var save = Path.Combine("instances", "First", "game", "saves", "World", "level.dat");
                var live = Path.Combine(SakanaInstallLifecycle.Games(root), save);
                Directory.CreateDirectory(Path.GetDirectoryName(live)!);
                File.WriteAllBytes(live, [1, 2, 3, 4]);
                var retained = Path.Combine(SakanaInstallLifecycle.RetainedGames(root), save);

                using (SakanaInstallLifecycle.AcquireLock(root))
                {
                    ExpectIOException(() => SakanaInstallLifecycle.AcquireLock(root).Dispose());
                    SakanaInstallLifecycle.RetainGames(root);
                    TestRunner.Assert(!File.Exists(live) && File.ReadAllBytes(retained).SequenceEqual(new byte[] { 1, 2, 3, 4 }),
                        "The save should survive outside the directory the native uninstaller will remove.");
                }

                Directory.Delete(root);
                Directory.CreateDirectory(root);
                using (SakanaInstallLifecycle.AcquireLock(root))
                {
                    SakanaInstallLifecycle.RestoreGames(root);
                }

                TestRunner.Assert(File.ReadAllBytes(live).SequenceEqual(new byte[] { 1, 2, 3, 4 }) && !File.Exists(retained),
                    "The save should return to the installed game's Games folder.");
            });
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Setup does not restore an unowned adjacent Games directory", () =>
        {
            WithInstallRoot(root =>
            {
                var retained = Directory.CreateDirectory(SakanaInstallLifecycle.RetainedGames(root)).FullName;
                var sentinel = Path.Combine(retained, "unrelated.dat");
                File.WriteAllText(sentinel, "must remain here");
                ExpectIOException(() => SakanaInstallLifecycle.HasActiveAndRetainedGames(root));
                ExpectIOException(() => SakanaInstallLifecycle.RestoreGames(root));
                TestRunner.Assert(!Directory.Exists(SakanaInstallLifecycle.Games(root)) &&
                    File.ReadAllText(sentinel) == "must remain here", "Unknown adjacent data must never be enrolled or moved.");
            });
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Installer refuses to replace either copy of existing game data", () =>
        {
            WithInstallRoot(root =>
            {
                var active = SakanaInstallLifecycle.Games(root);
                var retained = SakanaInstallLifecycle.RetainedGames(root);
                Directory.CreateDirectory(active);
                Directory.CreateDirectory(retained);
                File.WriteAllText(Path.Combine(active, "marker"), "live");
                File.WriteAllText(Path.Combine(retained, "marker"), "kept");

                ExpectIOException(() => SakanaInstallLifecycle.RetainGames(root));
                ExpectIOException(() => SakanaInstallLifecycle.RestoreGames(root));
                TestRunner.Assert(File.ReadAllText(Path.Combine(active, "marker")) == "live" &&
                    File.ReadAllText(Path.Combine(retained, "marker")) == "kept", "Both copies should remain intact.");
            });
            return Task.CompletedTask;
        });
    }

    private static void WithInstallRoot(Action<string> test)
    {
        var temporary = Directory.CreateTempSubdirectory("sakana-installed-data-");
        try
        {
            test(Path.Combine(temporary.FullName, "Sakana_Launcher"));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private static void ExpectIOException(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
            return;
        }

        throw new InvalidOperationException("Expected an IOException.");
    }
}
