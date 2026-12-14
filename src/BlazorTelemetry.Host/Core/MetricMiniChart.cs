using System.Globalization;

namespace BlazorTelemetry.Core;

public static class MetricMiniChart
{
    public const double VIEW_BOX_WIDTH = 240d;
    public const double VIEW_BOX_HEIGHT = 48d;
    public const double BASELINE_Y = 47d;
    public const double TOP_PADDING = 4d;
    public const double MIN_BAR_HEIGHT = 2.5d;
    public const int DEFAULT_BUCKET_COUNT = 24;

    public static MetricChartKind ClassifyKind(TelemetryItem sample)
    {
        var type = sample.MetricType?.Trim().ToLowerInvariant();
        var result = type switch
        {
            "gauge" => MetricChartKind.Area,
            "sum" => sample.IsMonotonic == false ? MetricChartKind.Area : MetricChartKind.Bar,
            "histogram" or "exponential-histogram" or "summary" => MetricChartKind.Bar,
            _ => MetricChartKind.Area
        };
        return result;
    }

    public static IReadOnlyList<MetricMiniChartBar> BuildBars(IReadOnlyList<double?> buckets)
    {
        if (buckets.Count == 0)
        {
            return [];
        }

        var max = 0d;
        foreach (var bucket in buckets)
        {
            if (bucket is double value && double.IsFinite(value) && value > max)
            {
                max = value;
            }
        }

        if (max <= 0d)
        {
            return [];
        }

        var slotWidth = VIEW_BOX_WIDTH / buckets.Count;
        var barWidth = slotWidth * 0.7d;
        var inset = (slotWidth - barWidth) / 2d;
        var usableHeight = BASELINE_Y - TOP_PADDING - 0.5d;
        var bars = new List<MetricMiniChartBar>(buckets.Count);

        for (var index = 0; index < buckets.Count; index++)
        {
            if (buckets[index] is not double value || !double.IsFinite(value) || value <= 0d)
            {
                continue;
            }

            var height = Math.Max(MIN_BAR_HEIGHT, usableHeight * (value / max));
            var y = BASELINE_Y - 0.5d - height;
            var x = index * slotWidth + inset;
            bars.Add(new MetricMiniChartBar(x, y, barWidth, height));
        }

        IReadOnlyList<MetricMiniChartBar> result = bars;
        return result;
    }

    public static MetricMiniChartArea? BuildArea(IReadOnlyList<double?> buckets)
    {
        if (buckets.Count == 0)
        {
            return null;
        }

        var points = new List<(int Index, double Value)>(buckets.Count);
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;

        for (var index = 0; index < buckets.Count; index++)
        {
            if (buckets[index] is double value && double.IsFinite(value))
            {
                points.Add((index, value));
                if (value < min)
                {
                    min = value;
                }
                if (value > max)
                {
                    max = value;
                }
            }
        }

        if (points.Count == 0)
        {
            return null;
        }

        var yMin = Math.Min(0d, min);
        var yMax = max > 0d ? max * 1.18d : Math.Max(0d, max);
        var usableHeight = BASELINE_Y - TOP_PADDING - 0.5d;

        double MapY(double value)
        {
            if (yMax <= yMin)
            {
                return BASELINE_Y - 0.5d;
            }

            return BASELINE_Y - 0.5d - usableHeight * ((value - yMin) / (yMax - yMin));
        }

        MetricMiniChartArea result;
        if (points.Count == 1)
        {
            var y = FormatNumber(MapY(points[0].Value));
            var endX = FormatNumber(VIEW_BOX_WIDTH);
            var baseline = FormatNumber(BASELINE_Y);
            var linePath = $"M 0,{y} L {endX},{y}";
            var fillPath = $"M 0,{baseline} L 0,{y} L {endX},{y} L {endX},{baseline} Z";
            result = new MetricMiniChartArea(linePath, fillPath);
            return result;
        }

        var coordinates = new (string X, string Y)[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var x = buckets.Count > 1
                ? VIEW_BOX_WIDTH * point.Index / (buckets.Count - 1)
                : VIEW_BOX_WIDTH / 2d;
            coordinates[i] = (FormatNumber(x), FormatNumber(MapY(point.Value)));
        }

        var lineSegments = string.Join(" L ", coordinates.Select(coordinate => $"{coordinate.X},{coordinate.Y}"));
        var baselineY = FormatNumber(BASELINE_Y);
        var firstX = coordinates[0].X;
        var lastX = coordinates[^1].X;

        result = new MetricMiniChartArea(
            $"M {lineSegments}",
            $"M {firstX},{baselineY} L {lineSegments} L {lastX},{baselineY} Z");
        return result;
    }

    public static string FormatNumber(double value)
    {
        var result = value.ToString("0.##", CultureInfo.InvariantCulture);
        return result;
    }
}
