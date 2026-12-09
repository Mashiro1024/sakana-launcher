namespace Sakana.App.Controls;

internal static class ActionWrapPanelLayout
{
    // WinUI 3 passes Size across WinRT as 32-bit float and applies UseLayoutRounding at 125%/150% DPI.
    // When a panel was measured unconstrained (e.g. inside a Grid Auto column), a small arrange-pass
    // tolerance prevents sub-pixel rounding drift from forcing the trailing button onto a clipped 2nd row.
    internal const double MeasureRoundingTolerance = 0.001;
    internal const double ArrangeRoundingTolerance = 1.0;

    internal static double SanitizeSpacing(double spacing) =>
        double.IsFinite(spacing) && spacing > 0 ? spacing : 0d;

    internal static double SanitizeWidthLimit(double widthLimit)
    {
        if (double.IsNaN(widthLimit) || widthLimit < 0)
        {
            return 0d;
        }

        return widthLimit;
    }

    internal static bool ShouldWrap(
        bool hasItemInRow,
        double currentX,
        double spacing,
        double childWidth,
        double widthLimit,
        bool allowArrangeTolerance)
    {
        if (!hasItemInRow || double.IsInfinity(widthLimit))
        {
            return false;
        }

        var safeWidthLimit = SanitizeWidthLimit(widthLimit);
        var safeSpacing = SanitizeSpacing(spacing);
        var tolerance = allowArrangeTolerance ? ArrangeRoundingTolerance : MeasureRoundingTolerance;
        return currentX + safeSpacing + childWidth > safeWidthLimit + tolerance;
    }

    internal static double ComputeMeasuredWidth(double usedWidth, double widthLimit)
    {
        if (double.IsNaN(widthLimit) || widthLimit <= 0)
        {
            return 0d;
        }

        var safeUsed = double.IsFinite(usedWidth) && usedWidth > 0 ? usedWidth : 0d;
        var rounded = Math.Ceiling(safeUsed);
        return double.IsInfinity(widthLimit) ? rounded : Math.Min(widthLimit, rounded);
    }
}
