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
            foreach (UIElement child in InternalChildren) child.Measure(available);
            return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, 140);
        }

        protected override Size ArrangeOverride(Size size)
        {
            var weights = InternalChildren.Cast<FrameworkElement>()
                .Select(c => (double)((c.DataContext as FolderSizeResult)?.Size ?? 0)).ToArray();
            void Place(int first, int end, Rect rect)
            {
                if (end <= first) return;
                if (end == first + 1)
                {
                    InternalChildren[first].Arrange(rect);
                    return;
                }
                double total = 0;
                for (int i = first; i < end; i++) total += weights[i];
                double part = weights[first];
                int split = first + 1;
                while (split < end - 1 && part < total / 2) part += weights[split++];
                double fraction = total > 0 ? part / total : 0.5;
                var left = rect;
                var right = rect;
                if (rect.Width >= rect.Height)
                {
                    left.Width *= fraction;
                    right.X += left.Width;
                    right.Width = Math.Max(0, rect.Width - left.Width);
                }
                else
                {
                    left.Height *= fraction;
                    right.Y += left.Height;
                    right.Height = Math.Max(0, rect.Height - left.Height);
                }
                Place(first, split, left);
                Place(split, end, right);
            }
            Place(0, weights.Length, new Rect(size));
            return size;
        }
    }
}
