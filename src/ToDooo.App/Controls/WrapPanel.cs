using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace ToDooo.Controls;

/// <summary>
/// 轻量流式换行面板：子元素横向排列，超出可用宽度时自动折到下一行。
/// </summary>
public sealed class WrapPanel : Panel
{
    public double HorizontalSpacing { get; set; }

    public double VerticalSpacing { get; set; }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width;
        double x = 0;
        double y = 0;
        double rowHeight = 0;
        double totalWidth = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            child.Measure(new Size(maxWidth, availableSize.Height));
            var desired = child.DesiredSize;

            if (x > 0 && x + HorizontalSpacing + desired.Width > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, x);
                y += rowHeight + VerticalSpacing;
                x = 0;
                rowHeight = 0;
            }

            if (x > 0)
            {
                x += HorizontalSpacing;
            }

            x += desired.Width;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        totalWidth = Math.Max(totalWidth, x);
        var totalHeight = y + rowHeight;
        return new Size(
            double.IsInfinity(availableSize.Width) ? totalWidth : Math.Min(totalWidth, availableSize.Width),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = finalSize.Width;
        double x = 0;
        double y = 0;
        double rowHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                continue;
            }

            var desired = child.DesiredSize;
            if (x > 0 && x + HorizontalSpacing + desired.Width > maxWidth)
            {
                y += rowHeight + VerticalSpacing;
                x = 0;
                rowHeight = 0;
            }

            if (x > 0)
            {
                x += HorizontalSpacing;
            }

            child.Arrange(new Rect(x, y, desired.Width, desired.Height));
            x += desired.Width;
            rowHeight = Math.Max(rowHeight, desired.Height);
        }

        return new Size(finalSize.Width, Math.Max(finalSize.Height, y + rowHeight));
    }
}
