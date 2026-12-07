using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Sakana.App.Controls;

public sealed class ActionWrapPanel : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(ActionWrapPanel),
        new PropertyMetadata(0d, (sender, _) => ((ActionWrapPanel)sender).InvalidateMeasure()));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => LayoutChildren(availableSize.Width, arrange: false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutChildren(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size LayoutChildren(double widthLimit, bool arrange)
    {
        var spacing = Spacing;
        var x = 0d;
        var y = 0d;
        var rowHeight = 0d;
        var usedWidth = 0d;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            if (!arrange) child.Measure(new Size(widthLimit, double.PositiveInfinity));

            var size = child.DesiredSize;
            if (x > 0 && x + spacing + size.Width > widthLimit)
            {
                y += rowHeight + spacing;
                x = 0;
                rowHeight = 0;
            }

            if (x > 0) x += spacing;
            var width = Math.Min(size.Width, widthLimit);
            if (arrange) child.Arrange(new Rect(x, y, width, size.Height));
            x += width;
            usedWidth = Math.Max(usedWidth, x);
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Size(usedWidth, y + rowHeight);
    }
}
