using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace NtfyDesktop.Views;

/// <summary>Lays children out left to right and wraps to new lines (tag chips, action buttons).</summary>
public sealed partial class FlowPanel : Panel
{
    private const double Gap = 6;

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, arrange: false);

    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size Layout(double maxWidth, bool arrange)
    {
        double x = 0, y = 0, rowHeight = 0, width = 0;
        foreach (var child in Children)
        {
            if (!arrange)
            {
                child.Measure(new Size(maxWidth, double.PositiveInfinity));
            }
            var size = child.DesiredSize;
            // Half a pixel of slack: layout rounding must not cause an extra wrap.
            if (x > 0 && x + size.Width > maxWidth + 0.5)
            {
                x = 0;
                y += rowHeight + Gap;
                rowHeight = 0;
            }
            if (arrange)
            {
                child.Arrange(new Rect(x, y, size.Width, size.Height));
            }
            x += size.Width + Gap;
            width = Math.Max(width, x - Gap);
            rowHeight = Math.Max(rowHeight, size.Height);
        }
        return new Size(width, y + rowHeight);
    }
}
