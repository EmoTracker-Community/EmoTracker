using Avalonia;
using Avalonia.Controls;
using System;

namespace EmoTracker.UI.Controls
{
    /// <summary>
    /// Positions each child at <see cref="Canvas.Left"/> / <see cref="Canvas.Top"/>
    /// and reports a desired size from (0, 0) out to the far edge of those
    /// children. A <see cref="Canvas"/> reports no size for positioned children,
    /// so a parent viewbox would scale an empty box.
    /// </summary>
    public class ItemCanvasPanel : Panel
    {
        static ItemCanvasPanel()
        {
            // A coordinate change has to remeasure. Desired size runs out to
            // the far icon, and a stock panel does not watch Canvas.Left.
            AffectsParentMeasure<ItemCanvasPanel>(Canvas.LeftProperty, Canvas.TopProperty);
            AffectsParentArrange<ItemCanvasPanel>(Canvas.LeftProperty, Canvas.TopProperty);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            double right = 0;
            double bottom = 0;
            var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);

            foreach (Control child in Children)
            {
                child.Measure(unconstrained);
                double x = Coordinate(Canvas.GetLeft(child));
                double y = Coordinate(Canvas.GetTop(child));
                double width = Span(child.DesiredSize.Width);
                double height = Span(child.DesiredSize.Height);
                right = Math.Max(right, x + width);
                bottom = Math.Max(bottom, y + height);
            }

            return new Size(Math.Max(0, right), Math.Max(0, bottom));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (Control child in Children)
            {
                double x = Coordinate(Canvas.GetLeft(child));
                double y = Coordinate(Canvas.GetTop(child));
                double width = Span(child.DesiredSize.Width);
                double height = Span(child.DesiredSize.Height);
                child.Arrange(new Rect(x, y, width, height));
            }

            return finalSize;
        }

        static double Coordinate(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;
            return value;
        }

        static double Span(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
                return 0;
            return value;
        }
    }
}
