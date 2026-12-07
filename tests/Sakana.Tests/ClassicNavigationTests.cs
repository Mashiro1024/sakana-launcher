using Sakana.App.Services;

namespace Sakana.Tests;

internal static class ClassicNavigationTests
{
    public static async Task RunAsync(TestRunner runner)
    {
        await runner.CheckAsync("Classic settings revisits subpages in order and discards the forward branch when starting a new path", () =>
        {
            var history = new ClassicSettingsHistory(null);
            TestRunner.Assert(history.Open("java-memory") && history.Open("java-runtimes"), "Settings subpages should record visits.");
            TestRunner.Assert(history.GoBack() && history.Section == "java-memory", "Back should reopen the launch settings.");
            TestRunner.Assert(history.GoBack() && history.Section == "home" && !history.CanGoBack, "Back should reach the current settings entry's root.");
            TestRunner.Assert(history.GoForward() && history.Section == "java-memory", "Forward should follow the original visit order.");
            TestRunner.Assert(history.GoForward() && history.Section == "java-runtimes", "Forward should restore Java runtimes.");
            TestRunner.Assert(history.GoBack() && !history.Open("game-window") && history.CanGoForward,
                "Opening an alias of the current page should keep Forward available.");
            TestRunner.Assert(history.Open("appearance") && !history.CanGoForward, "Choosing a different settings page should discard the old forward branch.");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Classic settings distinguishes the parent of a direct deep link from chronological history", () =>
        {
            var history = new ClassicSettingsHistory("java-runtimes");
            TestRunner.Assert(!history.GoBack() && history.ParentSection == "java-memory" &&
                history.PathLabels.SequenceEqual(["启动、Java 与窗口", "Java 运行时"]),
                "A direct link should show its ancestors while letting Back return to the previous top-level page.");
            TestRunner.Assert(history.Open(history.ParentSection) && history.Section == "java-memory" && history.ParentSection == "home",
                "Up should open the actual parent and record that visit.");
            TestRunner.Assert(history.GoBack() && history.Section == "java-runtimes", "Back should return to the direct link after going Up.");
            history.ClearForward();
            TestRunner.Assert(!history.GoForward(), "Leaving via a new route should discard the obsolete local forward entry.");
            return Task.CompletedTask;
        });
    }
}
