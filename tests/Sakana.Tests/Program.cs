using Sakana.Tests;

if (args is ["-version"] && string.Equals(Path.GetFileName(Environment.ProcessPath), "java.exe", StringComparison.OrdinalIgnoreCase))
{
    return JavaRuntimeTests.ReportFixtureVersion();
}

var runner = new TestRunner();
await CoreLauncherTests.RunAllAsync(runner);
await DownloadConnectionTests.RunAllAsync(runner);
await McimRoutingTests.RunAllAsync(runner);
await WorldServerAndImportTests.RunAllAsync(runner);
await SecurityHardeningTests.RunAllAsync(runner);
await DataAuditTests.RunAsync(runner);
await StorageMigrationTests.RunAsync(runner);
await InstalledGameDataTests.RunAsync(runner);
await ClassicNavigationTests.RunAsync(runner);
await SkinPreviewTests.RunAsync(runner);
await JavaRuntimeTests.RunAsync(runner);
await Audit2614RegressionTests.RunAsync(runner);
await HomePresentationTests.RunAsync(runner);
await AppearancePresetTests.RunAsync(runner);
await LegacyForgeInstallerTests.RunAsync(runner);
await ModpackArchiveTests.RunAsync(runner);

Console.WriteLine($"SAKANA TEST SUITE SUMMARY: {runner.Passed} passed, {runner.Failed} failed.");
return runner.Failed == 0 ? 0 : 1;
