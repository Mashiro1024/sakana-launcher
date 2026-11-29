using Sakana.App.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Sakana.App.ViewModels;

public sealed class GameOutputLineViewModel
{
    public GameOutputLineViewModel(FormattedLogLine line, FrameworkElement? themeContext)
    {
        Line = line;
        Text = line.FormattedText;
        Level = line.Level;
        ForegroundBrush = ResolveBrush(line.Level, themeContext);
    }

    public FormattedLogLine Line { get; }

    public string Text { get; }

    public MinecraftLogLevel Level { get; }

    public Brush ForegroundBrush { get; }

    private static Brush ResolveBrush(MinecraftLogLevel level, FrameworkElement? themeContext) => level switch
    {
        MinecraftLogLevel.Error => ThemeBrushHelper.GetBrush(themeContext, "SakanaErrorBrush"),
        MinecraftLogLevel.Warn => ThemeBrushHelper.GetBrush(themeContext, "SakanaWarningBrush"),
        MinecraftLogLevel.Info => ThemeBrushHelper.GetBrush(themeContext, "SakanaTextBrush"),
        _ => ThemeBrushHelper.GetBrush(themeContext, "SakanaMutedBrush")
    };
}
