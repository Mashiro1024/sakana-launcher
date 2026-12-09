using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Sakana.App.Controls;

public sealed class ActionWrapPanel : Panel
{
    private bool _lastMeasuredUnconstrained;

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(ActionWrapPanel),
        new PropertyMetadata(0d, (sender, _) => ((ActionWrapPanel)sender).InvalidateMeasure()));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var widthLimit = ActionWrapPanelLayout.SanitizeWidthLimit(availableSize.Width);
        _lastMeasuredUnconstrained = double.IsInfinity(widthLimit);
        return LayoutChildren(widthLimit, arrange: false, allowArrangeTolerance: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var widthLimit = ActionWrapPanelLayout.SanitizeWidthLimit(finalSize.Width);
        LayoutChildren(widthLimit, arrange: true, allowArrangeTolerance: _lastMeasuredUnconstrained);
        return finalSize;
    }

    private Size LayoutChildren(double widthLimit, bool arrange, bool allowArrangeTolerance)
    {
        var spacing = ActionWrapPanelLayout.SanitizeSpacing(Spacing);
        var x = 0d;
        var y = 0d;
        var rowHeight = 0d;
        var usedWidth = 0d;
        var hasItemInRow = false;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (!arrange) child.Measure(new Size(widthLimit, double.PositiveInfinity));

            var size = child.DesiredSize;
            if (ActionWrapPanelLayout.ShouldWrap(hasItemInRow, x, spacing, size.Width, widthLimit, allowArrangeTolerance))
            {
                y += rowHeight + spacing;
                x = 0;
                rowHeight = 0;
                hasItemInRow = false;
            }

            if (hasItemInRow) x += spacing;
            var maxSlotWidth = double.IsInfinity(widthLimit) || allowArrangeTolerance
                ? widthLimit
                : Math.Max(0, widthLimit - x);
            var width = Math.Min(size.Width, maxSlotWidth);
            if (arrange) child.Arrange(new Rect(x, y, width, size.Height));
            x += width;
            hasItemInRow = true;
            usedWidth = Math.Max(usedWidth, x);
            rowHeight = Math.Max(rowHeight, size.Height);
        }

        if (arrange)
        {
            return new Size(usedWidth, y + rowHeight);
        }

        return new Size(ActionWrapPanelLayout.ComputeMeasuredWidth(usedWidth, widthLimit), Math.Ceiling(y + rowHeight));
    }
}
