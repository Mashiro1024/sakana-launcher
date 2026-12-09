using System.Xml.Linq;
using Sakana.App.Controls;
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

        await runner.CheckAsync("ActionWrapPanel layout avoids spurious high-DPI wrap in ArrangeOverride while keeping finite measure/arrange aligned", () =>
        {
            // Simulate 3 buttons at 125% DPI in an Auto column (unconstrained measure) where fractional DIP widths
            // sum to 229.60000000000002 and Grid UseLayoutRounding / float32 passes finalSize.Width = 229.2.
            var measured = ActionWrapPanelLayout.ComputeMeasuredWidth(229.60000000000002, double.PositiveInfinity);
            TestRunner.Assert(measured == 230.0, $"Auto-column measured width should ceiling to 230, got {measured}.");

            var arrangeWrapFloatDrift = ActionWrapPanelLayout.ShouldWrap(
                hasItemInRow: true,
                currentX: 74.4 + 6.0 + 68.8,
                spacing: 6.0,
                childWidth: 74.4,
                widthLimit: 229.2,
                allowArrangeTolerance: true);
            TestRunner.Assert(!arrangeWrapFloatDrift, "Sub-pixel DPI rounding drift (0.4 DIP) in Auto column must not wrap onto a clipped 2nd row.");

            var genuineNarrowWrap = ActionWrapPanelLayout.ShouldWrap(
                hasItemInRow: true,
                currentX: 74.4 + 6.0 + 68.8,
                spacing: 6.0,
                childWidth: 74.4,
                widthLimit: 200.0,
                allowArrangeTolerance: true);
            TestRunner.Assert(genuineNarrowWrap, "Narrow container (200 DIP < 229.6 DIP) must still wrap to a second row.");

            // Finite-width container: measure and arrange use identical tolerance (no 0.001 vs 1.0 mismatch).
            var finiteMeasureWrap = ActionWrapPanelLayout.ShouldWrap(true, 100.0, 6.0, 94.5, 200.0, allowArrangeTolerance: false);
            var finiteArrangeWrap = ActionWrapPanelLayout.ShouldWrap(true, 100.0, 6.0, 94.5, 200.0, allowArrangeTolerance: false);
            TestRunner.Assert(finiteMeasureWrap && finiteArrangeWrap,
                "Finite-width container exceeding limit by 0.5 DIP must wrap identically during measure and arrange.");

            // Zero-width container must wrap subsequent items instead of stacking at (0, 0).
            var zeroWidthWrap = ActionWrapPanelLayout.ShouldWrap(true, 0.0, 6.0, 40.0, 0.0, allowArrangeTolerance: false);
            TestRunner.Assert(zeroWidthWrap, "Zero-width container must wrap every item after the first.");

            // NaN / negative guards.
            TestRunner.Assert(ActionWrapPanelLayout.SanitizeSpacing(-4) == 0 && ActionWrapPanelLayout.SanitizeSpacing(double.NaN) == 0,
                "Negative or NaN spacing must sanitize to 0.");
            TestRunner.Assert(ActionWrapPanelLayout.ComputeMeasuredWidth(100, double.NaN) == 0 &&
                              ActionWrapPanelLayout.ComputeMeasuredWidth(199.7, 199.8) == 199.8,
                "Finite/NaN measured width clamping failed.");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("Classic XAML theme, chrome, and library polish regressions stay intact", () =>
        {
            var repoRoot = FindRepoRoot();
            var classicTheme = File.ReadAllText(Path.Combine(repoRoot, "src", "Sakana.App", "Themes", "ClassicContent.xaml"));
            TestRunner.Assert(classicTheme.Contains("ToggleSwitchFillOn", StringComparison.Ordinal) &&
                classicTheme.Contains("ToggleSwitchKnobFillOnPointerOver", StringComparison.Ordinal),
                "ClassicContent must override ToggleSwitch accent including HighContrast knob hover/pressed.");
            TestRunner.Assert(classicTheme.Contains("CheckBoxCheckBackgroundFillChecked", StringComparison.Ordinal), "ClassicContent must override CheckBox accent.");
            TestRunner.Assert(classicTheme.Contains("RadioButtonOuterEllipseCheckedFill", StringComparison.Ordinal), "ClassicContent must override RadioButton accent.");
            TestRunner.Assert(classicTheme.Contains("SliderTrackValueFill", StringComparison.Ordinal), "ClassicContent must override Slider accent.");
            TestRunner.Assert(classicTheme.Contains("ClassicPrimaryFaceBrush", StringComparison.Ordinal), "ClassicContent must distinguish SakanaPrimaryButtonStyle.");
            TestRunner.Assert(classicTheme.Contains("ComboBoxBackgroundBorderBrushFocused", StringComparison.Ordinal) &&
                !classicTheme.Contains("ComboBoxBorderBrushFocused", StringComparison.Ordinal),
                "ClassicContent must use WinUI 2.7.0 ComboBoxBackgroundBorderBrushFocused key.");
            TestRunner.Assert(classicTheme.Contains("ListViewItemSelectionIndicatorBrush", StringComparison.Ordinal) &&
                !classicTheme.Contains("ListViewItemSelectionIndicatorForeground", StringComparison.Ordinal),
                "ClassicContent must use WinUI 2.7.0 ListViewItemSelectionIndicatorBrush key.");

            var workspace = File.ReadAllText(Path.Combine(repoRoot, "src", "Sakana.App", "ClassicWorkspace.xaml"));
            TestRunner.Assert(workspace.Contains("TreeViewItemBackgroundSelected", StringComparison.Ordinal) &&
                workspace.Contains("TreeViewItemSelectionIndicatorForeground", StringComparison.Ordinal) &&
                workspace.Contains("ResourceDictionary.ThemeDictionaries", StringComparison.Ordinal),
                "ClassicWorkspace folder tree must define navy & HighContrast selection inside ThemeDictionaries without Win11 accent pill.");
            TestRunner.Assert(workspace.Contains("Loaded=\"FolderItem_Loaded\"", StringComparison.Ordinal),
                "ClassicWorkspace TreeViewItem template must hook Loaded so deferred child selection highlights reliably.");
            TestRunner.Assert(workspace.Contains("TargetType=\"MenuBarItem\"", StringComparison.Ordinal) &&
                workspace.Contains("Background=\"{TemplateBinding Background}\"", StringComparison.Ordinal),
                "ClassicWorkspace menu bar must use flat Win95 menu items with full clickable padding.");

            var library = File.ReadAllText(Path.Combine(repoRoot, "src", "Sakana.App", "Pages", "LibraryPage.xaml"));
            var classicLibraryIndex = library.IndexOf("x:Name=\"ClassicLibrary\"", StringComparison.Ordinal);
            TestRunner.Assert(classicLibraryIndex >= 0 &&
                library.IndexOf("controls:InstanceIconView", classicLibraryIndex, StringComparison.Ordinal) >= 0,
                "Classic library views must display InstanceIconView instead of generic folder glyphs.");
            TestRunner.Assert(!library.Contains("KeyboardAccelerator", StringComparison.Ordinal),
                "LibraryPage must keep no custom KeyboardAccelerator.");

            var screenshotsDoc = XDocument.Load(Path.Combine(repoRoot, "src", "Sakana.App", "Pages", "ScreenshotsPage.xaml"));
            var searchBox = screenshotsDoc.Descendants()
                .FirstOrDefault(e => e.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "ScreenshotSearchBox"));
            TestRunner.Assert(searchBox is not null &&
                string.Equals(searchBox.Attribute("HorizontalAlignment")?.Value, "Left", StringComparison.Ordinal),
                "ScreenshotSearchBox must specifically set HorizontalAlignment=\"Left\".");
            return Task.CompletedTask;
        });
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Sakana.sln")) ||
                Directory.Exists(Path.Combine(dir.FullName, "src", "Sakana.App")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Sakana repository root.");
    }
}
