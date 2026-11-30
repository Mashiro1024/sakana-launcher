using Sakana.Tests;

var runner = new TestRunner();
await CoreLauncherTests.RunAllAsync(runner);
await DownloadConnectionTests.RunAllAsync(runner);
await McimRoutingTests.RunAllAsync(runner);
await WorldServerAndImportTests.RunAllAsync(runner);
await SecurityHardeningTests.RunAllAsync(runner);
await DataAuditTests.RunAsync(runner);

Console.WriteLine($"SAKANA TEST SUITE SUMMARY: {runner.Passed} passed, {runner.Failed} failed.");
return runner.Failed == 0 ? 0 : 1;
