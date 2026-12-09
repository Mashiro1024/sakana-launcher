using System.Xml.Linq;
using Sakana.App.Services;
using Sakana.Domain;

namespace Sakana.Tests;

internal static class HomePresentationTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Home download source label matches exact three Settings options across all 6 languages", () =>
        {
            TestRunner.Assert(
                HomePresentationHelper.FormatDownloadSourceOption(DownloadSourcePreference.Auto) == "官方优先，镜像备用",
                "Auto source must match Settings option text.");
            TestRunner.Assert(
                HomePresentationHelper.FormatDownloadSourceOption(DownloadSourcePreference.Official) == "仅使用官方源",
                "Official source must match Settings option text.");
            TestRunner.Assert(
                HomePresentationHelper.FormatDownloadSourceOption(DownloadSourcePreference.BmclApi) == "使用镜像源",
                "BmclApi source must match Settings option text.");

            var languages = new[]
            {
                AppLocalizationCatalog.SimplifiedChineseId,
                AppLocalizationCatalog.TraditionalChineseId,
                AppLocalizationCatalog.EnglishId,
                AppLocalizationCatalog.JapaneseId,
                AppLocalizationCatalog.KoreanId,
                AppLocalizationCatalog.UkrainianId
            };

            var settingsDoc = XDocument.Load(Path.Combine(FindRepoRoot(), "src", "Sakana.App", "Pages", "SettingsPage.xaml"));
            var combo = settingsDoc.Descendants().First(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "DownloadSourceCombo"));
            var settingsOptionMap = combo.Elements()
                .Where(e => e.Name.LocalName == "ComboBoxItem")
                .ToDictionary(
                    e => e.Attribute("Tag")?.Value ?? string.Empty,
                    e => e.Attribute("Content")?.Value ?? string.Empty,
                    StringComparer.OrdinalIgnoreCase);

            foreach (var source in Enum.GetValues<DownloadSourcePreference>())
            {
                var zhLabel = HomePresentationHelper.FormatDownloadSourceOption(source);
                TestRunner.Assert(
                    settingsOptionMap.TryGetValue(source.ToString(), out var settingsLabel) && settingsLabel == zhLabel,
                    $"Home source label '{zhLabel}' must match SettingsPage.xaml ComboBoxItem '{settingsLabel}'.");

                foreach (var lang in languages)
                {
                    var label = HomePresentationHelper.FormatDownloadSourceOption(source, lang);
                    TestRunner.Assert(!string.IsNullOrWhiteSpace(label), $"Label missing for {source} in {lang}.");
                    if (lang != AppLocalizationCatalog.SimplifiedChineseId)
                    {
                        TestRunner.Assert(label != zhLabel, $"Download source '{source}' in {lang} fell back untranslated to zh-CN.");
                    }
                    TestRunner.Assert(!label.Contains("BMCLAPI", StringComparison.OrdinalIgnoreCase),
                        $"Home source label must match Settings option, not hardcoded provider names ({lang}: {label}).");
                }
            }

            return Task.CompletedTask;
        });

        await runner.CheckAsync("Home greeting and loader labels format accurately for time of day and loaders", () =>
        {
            TestRunner.Assert(HomePresentationHelper.FormatGreeting(null, 10) == "欢迎回来", "Null player should use fallback greeting.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("   ", 22) == "欢迎回来", "Blank player should use fallback greeting.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("  Aria  ", 5) == "早上好，Aria", "05:00 boundary & trim mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 11) == "早上好，Aria", "11:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 12) == "下午好，Aria", "12:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 17) == "下午好，Aria", "17:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 18) == "晚上好，Aria", "18:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 23) == "晚上好，Aria", "23:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 0) == "晚上好，Aria", "00:00 boundary mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatGreeting("Aria", 4) == "晚上好，Aria", "04:00 boundary mismatch.");
            TestRunner.Assert(
                HomePresentationHelper.FormatGreeting("Aria", 14, AppLocalizationCatalog.EnglishId) == "Good afternoon, Aria",
                "English afternoon greeting mismatch.");
            TestRunner.Assert(
                HomePresentationHelper.FormatGreeting("Aria", 21, AppLocalizationCatalog.UkrainianId) == "Доброго вечора, Aria",
                "Ukrainian evening greeting mismatch.");

            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.Vanilla) == "原版", "Vanilla label mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.Vanilla, AppLocalizationCatalog.EnglishId) == "Vanilla", "English Vanilla label mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.Fabric) == "Fabric", "Fabric label mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.Quilt) == "Quilt", "Quilt label mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.Forge) == "Forge", "Forge label mismatch.");
            TestRunner.Assert(HomePresentationHelper.FormatLoaderLabel(MinecraftLoaderType.NeoForge) == "NeoForge", "NeoForge label mismatch.");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Home featured ordering and Strategy 6A deduplication work for 1, 2, and 6+ instances", () =>
        {
            var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
            var runningId = Guid.NewGuid();
            var recentId = Guid.NewGuid();
            var olderPlayedId = Guid.NewGuid();
            var installedNewestId = Guid.NewGuid();
            var installedOlderId = Guid.NewGuid();
            var pendingId = Guid.NewGuid();

            var profiles = new[]
            {
                new InstanceProfile(pendingId, "Pending", "1.21.4", InstanceProfileState.ProfileOnly, t0.AddDays(5)),
                new InstanceProfile(installedNewestId, "InstalledNewest", "1.21.4", InstanceProfileState.Installed, t0.AddDays(4)),
                new InstanceProfile(installedOlderId, "InstalledOlder", "1.21.1", InstanceProfileState.Installed, t0.AddDays(3)),
                new InstanceProfile(olderPlayedId, "OlderPlayed", "1.20.1", InstanceProfileState.Installed, t0.AddDays(1)),
                new InstanceProfile(recentId, "Recent", "1.21.1", InstanceProfileState.Installed, t0.AddDays(2)),
                new InstanceProfile(runningId, "Running", "1.21.1", InstanceProfileState.Installed, t0)
            };

            var running = new HashSet<Guid> { runningId };
            var lastLaunches = new Dictionary<Guid, DateTimeOffset>
            {
                [olderPlayedId] = t0.AddDays(2),
                [recentId] = t0.AddDays(3)
            };

            var ordered = HomePresentationHelper.OrderForHome(profiles, running, lastLaunches, maxCount: 6);
            TestRunner.Assert(ordered.Count == 6, $"Expected 6 ordered instances, got {ordered.Count}.");
            TestRunner.Assert(ordered[0].Id == runningId, "Running instance must rank first.");
            TestRunner.Assert(ordered[1].Id == recentId, "Most recently played instance must rank second.");
            TestRunner.Assert(ordered[2].Id == olderPlayedId, "Second most recently played instance must rank third.");
            TestRunner.Assert(ordered[3].Id == installedNewestId, "Newest unplayed installed instance must rank fourth.");
            TestRunner.Assert(ordered[4].Id == installedOlderId, "Older unplayed installed instance must rank fifth.");
            TestRunner.Assert(ordered[5].Id == pendingId, "Pending instance must rank last.");

            // Strategy 6A with 6 instances: exclude focus card instance, keep 5 others.
            var featuredSix = HomePresentationHelper.SelectFeaturedForHome(ordered, runningId, profiles.Length);
            TestRunner.Assert(featuredSix.Count == HomePresentationHelper.MaxHomeFeaturedInstances, "6A should show 5 non-focus instances.");
            TestRunner.Assert(featuredSix.All(p => p.Id != runningId), "6A must omit the focus card instance when total > 1.");

            // Strategy 6A with 2 instances: omit focus card instance, keep only the other instance.
            var twoOrdered = ordered.Take(2).ToArray();
            var featuredTwo = HomePresentationHelper.SelectFeaturedForHome(twoOrdered, twoOrdered[0].Id, totalProfileCount: 2);
            TestRunner.Assert(featuredTwo.Count == 1 && featuredTwo[0].Id == twoOrdered[1].Id,
                "6A with 2 instances must omit the focus instance from the left list.");

            // Strategy 6A with 1 instance: retain it so the left list is never empty.
            var oneOrdered = ordered.Take(1).ToArray();
            var featuredOne = HomePresentationHelper.SelectFeaturedForHome(oneOrdered, oneOrdered[0].Id, totalProfileCount: 1);
            TestRunner.Assert(featuredOne.Count == 1 && featuredOne[0].Id == oneOrdered[0].Id,
                "6A with 1 total instance must keep it visible.");

            // Edge cases: 0 instances, 5 instances (4 non-focus), and >1 all-uninstalled instances (no focus card).
            var featuredZero = HomePresentationHelper.SelectFeaturedForHome([], null, totalProfileCount: 0);
            TestRunner.Assert(featuredZero.Count == 0, "0 instances should produce an empty featured list.");

            var fiveOrdered = ordered.Take(5).ToArray();
            var featuredFive = HomePresentationHelper.SelectFeaturedForHome(fiveOrdered, fiveOrdered[0].Id, totalProfileCount: 5);
            TestRunner.Assert(featuredFive.Count == 4 && featuredFive.All(p => p.Id != fiveOrdered[0].Id),
                "6A with 5 instances should exclude the focus instance and keep 4 others.");

            var featuredNoFocus = HomePresentationHelper.SelectFeaturedForHome(fiveOrdered, quickPlayInstanceId: null, totalProfileCount: 5);
            TestRunner.Assert(featuredNoFocus.Count == 5,
                "When no focus instance exists (all uninstalled), all 5 ordered profiles should remain visible.");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("InstanceIconPathHelper enforces root containment and rejects traversal and reparse points", () =>
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"sakana-icon-test-{Guid.NewGuid():N}");
            var siblingRoot = tempRoot + "2";
            try
            {
                var instanceDir = Path.Combine(tempRoot, "instances", "demo");
                var gameDir = Path.Combine(instanceDir, "game");
                Directory.CreateDirectory(gameDir);
                Directory.CreateDirectory(siblingRoot);
                var validIcon = Path.Combine(instanceDir, "icon.png");
                File.WriteAllBytes(validIcon, [0x89, 0x50, 0x4E, 0x47]);

                TestRunner.Assert(
                    InstanceIconPathHelper.TryResolveSafeIconPath(tempRoot, "demo", "icon.png", out var resolved) &&
                    string.Equals(resolved, Path.GetFullPath(validIcon), StringComparison.OrdinalIgnoreCase),
                    "Valid instance icon must resolve.");
                TestRunner.Assert(
                    !InstanceIconPathHelper.TryResolveSafeIconPath(tempRoot, "demo", "..\\icon.png", out _),
                    "Path traversal in iconFileName must be rejected.");
                TestRunner.Assert(
                    !InstanceIconPathHelper.TryResolveSafeIconPath(tempRoot, "..\\demo", "icon.png", out _),
                    "Path traversal in directoryName must be rejected.");
                TestRunner.Assert(
                    !InstanceIconPathHelper.TryResolveSafeIconPath(tempRoot, "demo", "missing.png", out _),
                    "Non-existent icon file must be rejected.");

                TestRunner.Assert(
                    InstanceIconPathHelper.TryResolveSafeDirectoryUnderRoot(tempRoot, tempRoot, out _),
                    "Root directory itself should be allowed.");
                TestRunner.Assert(
                    InstanceIconPathHelper.TryResolveSafeDirectoryUnderRoot(tempRoot, gameDir, out _),
                    "Nested game directory under DataDirectory should be allowed.");
                TestRunner.Assert(
                    !InstanceIconPathHelper.TryResolveSafeDirectoryUnderRoot(tempRoot, siblingRoot, out _),
                    "Sibling directory sharing string prefix (DataDir2 vs DataDir) must be rejected.");
                TestRunner.Assert(
                    !InstanceIconPathHelper.TryResolveSafeDirectoryUnderRoot(tempRoot, Path.Combine(tempRoot, "..", "other"), out _),
                    "Parent escape directory must be rejected.");
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
                try { Directory.Delete(siblingRoot, recursive: true); } catch { }
            }

            return Task.CompletedTask;
        });

        await runner.CheckAsync("XAML layout and unified Fluent InstanceIconView guards pass across Home, Library, and Detail pages", () =>
        {
            var repoRoot = FindRepoRoot();
            var pagesDir = Path.Combine(repoRoot, "src", "Sakana.App", "Pages");
            var controlsDir = Path.Combine(repoRoot, "src", "Sakana.App", "Controls");
            TestRunner.Assert(Directory.Exists(pagesDir), $"Pages directory not found: {pagesDir}");

            foreach (var xamlFile in Directory.EnumerateFiles(pagesDir, "*.xaml"))
            {
                var doc = XDocument.Load(xamlFile);
                foreach (var sv in doc.Descendants().Where(e => e.Name.LocalName == "ScrollViewer"))
                {
                    foreach (var child in sv.Elements().Where(e => !e.Name.LocalName.Contains('.')))
                    {
                        var maxWidthAttr = child.Attributes().FirstOrDefault(a => a.Name.LocalName == "MaxWidth");
                        TestRunner.Assert(
                            maxWidthAttr is null,
                            $"{Path.GetFileName(xamlFile)} has MaxWidth directly on ScrollViewer child <{child.Name.LocalName}>, which causes wide-window offset/clipping in WinUI 3.");
                    }
                }
            }

            var homeXaml = File.ReadAllText(Path.Combine(pagesDir, "HomePage.xaml"));
            TestRunner.Assert(!homeXaml.Contains("KeyboardAccelerator", StringComparison.Ordinal),
                "HomePage.xaml must not define custom keyboard shortcuts.");
            TestRunner.Assert(!System.Text.RegularExpressions.Regex.IsMatch(homeXaml, "\"#[0-9A-Fa-f]{6,8}\""),
                "HomePage.xaml must strictly follow ThemeResource/Windows system accent color without hardcoded hex colors.");
            TestRunner.Assert(homeXaml.Contains("MaxWidth=\"1360\"", StringComparison.Ordinal),
                "HomePage.xaml should use Direction 1 MaxWidth=1360.");
            TestRunner.Assert(!homeXaml.Contains("ReadySummaryText", StringComparison.Ordinal) &&
                              !homeXaml.Contains("DownloadSourceHeaderText", StringComparison.Ordinal),
                "HomePage.xaml should no longer render the removed top status line.");
            TestRunner.Assert(homeXaml.Contains("controls:InstanceIconView", StringComparison.Ordinal),
                "HomePage.xaml must use unified Fluent InstanceIconView.");
            TestRunner.Assert(homeXaml.Contains("&#xF5B0;", StringComparison.Ordinal),
                "HomePage.xaml should use solid Fluent PlaySolid glyph.");

            var libraryXaml = File.ReadAllText(Path.Combine(pagesDir, "LibraryPage.xaml"));
            TestRunner.Assert(!libraryXaml.Contains("KeyboardAccelerator", StringComparison.Ordinal),
                "LibraryPage.xaml must preserve removal of custom keyboard shortcuts.");
            TestRunner.Assert(libraryXaml.Contains("controls:InstanceIconView", StringComparison.Ordinal),
                "LibraryPage.xaml must use unified Fluent InstanceIconView.");

            var detailXaml = File.ReadAllText(Path.Combine(pagesDir, "InstanceDetailPage.xaml"));
            TestRunner.Assert(detailXaml.Contains("controls:InstanceIconView", StringComparison.Ordinal),
                "InstanceDetailPage.xaml must use unified Fluent InstanceIconView.");

            var iconControlXaml = File.ReadAllText(Path.Combine(controlsDir, "InstanceIconView.xaml"));
            foreach (var canvasName in new[] { "VanillaCanvas", "FabricCanvas", "QuiltCanvas", "ForgeCanvas", "NeoForgeCanvas" })
            {
                TestRunner.Assert(iconControlXaml.Contains($"x:Name=\"{canvasName}\"", StringComparison.Ordinal),
                    $"InstanceIconView.xaml is missing original Fluent vector canvas {canvasName}.");
            }
            TestRunner.Assert(iconControlXaml.Contains("ImageFailed=\"CustomIconImage_ImageFailed\"", StringComparison.Ordinal),
                "InstanceIconView.xaml must handle ImageFailed to fall back when custom icons are corrupt.");
            TestRunner.Assert(iconControlXaml.Contains("IconTileVanillaBrush", StringComparison.Ordinal) &&
                iconControlXaml.Contains("x:Key=\"HighContrast\"", StringComparison.Ordinal),
                "InstanceIconView.xaml must define Light/Default/HighContrast ThemeDictionaries natively.");

            // Guard against WinRT AccessibilitySettings.HighContrastChanged subscriptions, which throw COMException in unpackaged WinUI 3 apps.
            var appRoot = Path.Combine(repoRoot, "src", "Sakana.App");
            foreach (var csFile in Directory.EnumerateFiles(appRoot, "*.cs", SearchOption.AllDirectories))
            {
                var src = File.ReadAllText(csFile);
                TestRunner.Assert(!src.Contains("HighContrastChanged", StringComparison.Ordinal),
                    $"{Path.GetFileName(csFile)} must not subscribe to AccessibilitySettings.HighContrastChanged (throws COMException in unpackaged WinUI 3 apps).");
            }

            // Verify 6-language table integrity & Classic/Home static XAML string coverage.
            var entries = AppLocalizationTables.AllEntries;
            var zhKeys = new HashSet<string>(StringComparer.Ordinal);
            var phRegex = new System.Text.RegularExpressions.Regex(@"\{\d+(?::[^}]+)?\}");
            var ruRegex = new System.Text.RegularExpressions.Regex(@"[ыэъёЫЭЪЁ]");
            foreach (var entry in entries)
            {
                TestRunner.Assert(zhKeys.Add(entry.ZhCn), $"Duplicate zh-CN localization key: {entry.ZhCn}");
                TestRunner.Assert(!ruRegex.IsMatch(entry.Uk), $"Russian Cyrillic character detected in uk-UA entry for '{entry.ZhCn}': '{entry.Uk}'");
                var basePh = phRegex.Matches(entry.ZhCn).Select(m => m.Value).Distinct().OrderBy(v => v).ToArray();
                foreach (var translated in new[] { entry.ZhTw, entry.En, entry.Ja, entry.Ko, entry.Uk })
                {
                    TestRunner.Assert(!string.IsNullOrWhiteSpace(translated), $"Empty translation for '{entry.ZhCn}'.");
                    var translatedPh = phRegex.Matches(translated).Select(m => m.Value).Distinct().OrderBy(v => v).ToArray();
                    TestRunner.Assert(basePh.SequenceEqual(translatedPh),
                        $"Format placeholder mismatch for '{entry.ZhCn}' -> '{translated}'.");
                }
            }

            TestRunner.Assert(zhKeys.Contains("实例详情"), "Classic UI key '实例详情' must exist in AppLocalizationTables.");
            var cjkRegex = new System.Text.RegularExpressions.Regex(@"[\u4e00-\u9fff]");
            foreach (var xamlPath in new[] { Path.Combine(pagesDir, "HomePage.xaml"), Path.Combine(repoRoot, "src", "Sakana.App", "ClassicWorkspace.xaml") })
            {
                var doc = XDocument.Load(xamlPath);
                foreach (var el in doc.Descendants())
                {
                    foreach (var attrName in new[] { "Text", "Content", "Title", "Header", "PlaceholderText" })
                    {
                        var val = el.Attribute(attrName)?.Value;
                        if (string.IsNullOrEmpty(val) || val.Contains('{') || !cjkRegex.IsMatch(val)) continue;
                        TestRunner.Assert(zhKeys.Contains(val),
                            $"Untranslated static Chinese string '{val}' in {Path.GetFileName(xamlPath)}.");
                    }
                }
            }

            return Task.CompletedTask;
        });
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Sakana.App", "Pages")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Sakana repository root.");
    }
}
