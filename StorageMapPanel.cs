using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace SoftcurseVaultCleaner
{
    public sealed class StorageMapPanel : Panel
    {
        protected override Size MeasureOverride(Size available)
        {
            var size = new Size(double.IsFinite(available.Width) ? available.Width : 0,
                double.IsFinite(available.Height) ? available.Height : 180);
            Layout(size, true);
            return size;
        }

        protected override Size ArrangeOverride(Size size)
        {
            Layout(size, false);
            return size;
        }

        private void Layout(Size size, bool measure)
        {
            var areas = InternalChildren.Cast<FrameworkElement>()
                .Select(c => (double)((c.DataContext as FolderSizeResult)?.Size ?? 0)).ToArray();
            double total = areas.Sum();
            double scale = total > 0 ? size.Width * size.Height / total : 0;
            for (int i = 0; i < areas.Length; i++) areas[i] *= scale;
            var remaining = new Rect(size);
            for (int first = 0; first < areas.Length;)
            {
                double side = Math.Min(remaining.Width, remaining.Height);
                int end = first + 1;
                double sum = areas[first];
                double Aspect(double combined, double smallest) =>
                    Math.Max(side * side * areas[first] / (combined * combined),
                        combined * combined / (side * side * smallest));
                while (end < areas.Length && areas[end] > 0 &&
                    Aspect(sum + areas[end], areas[end]) <= Aspect(sum, areas[end - 1]))
                    sum += areas[end++];

                bool vertical = remaining.Width >= remaining.Height;
                double extent = vertical ? remaining.Width : remaining.Height;
                double thickness = side > 0 ? Math.Min(extent, sum / side) : 0;
                double offset = 0;
                for (int i = first; i < end; i++)
                {
                    double length = sum > 0 ? side * areas[i] / sum : 0;
                    var tile = vertical
                        ? new Rect(remaining.X, remaining.Y + offset, thickness, length)
                        : new Rect(remaining.X + offset, remaining.Y, length, thickness);
                    if (measure) InternalChildren[i].Measure(tile.Size);
                    else InternalChildren[i].Arrange(tile);
                    offset += length;
                }
                if (vertical) remaining = new Rect(remaining.X + thickness, remaining.Y, Math.Max(0, extent - thickness), remaining.Height);
                else remaining = new Rect(remaining.X, remaining.Y + thickness, remaining.Width, Math.Max(0, extent - thickness));
                first = end;
            }
        }
    }
}
