using System.Windows;

namespace ZapretUI.Services;

internal static class WavePath
{
    // Uniform X spacing. Each accepted slope passes through the vertical
    // tolerance interval of every skipped sample since the previous anchor.
    internal static void Simplify(Point start, ReadOnlySpan<Point> samples, double tolerance, List<Point> result)
    {
        result.Clear();
        int anchor = -1;
        double low = double.NegativeInfinity, high = double.PositiveInfinity;
        for (int i = 0; i < samples.Length; i++)
        {
            double slope = (samples[i].Y - start.Y) / (i - anchor);
            if (slope < low || slope > high)
            {
                anchor = i - 1;
                start = samples[anchor];
                result.Add(start);
                low = double.NegativeInfinity;
                high = double.PositiveInfinity;
                slope = samples[i].Y - start.Y;
            }
            double range = tolerance / (i - anchor);
            low = Math.Max(low, slope - range);
            high = Math.Min(high, slope + range);
        }
        if (!samples.IsEmpty) result.Add(samples[^1]);
    }
}
