using BlazorTelemetry.Core;

namespace BlazorTelemetry.Tests;

public sealed class MetricMiniChartTests
{
    [Theory]
    [InlineData("gauge", null, MetricChartKind.Area)]
    [InlineData("sum", true, MetricChartKind.Bar)]
    [InlineData("sum", null, MetricChartKind.Bar)]
    [InlineData("sum", false, MetricChartKind.Area)]
    [InlineData("histogram", null, MetricChartKind.Bar)]
    [InlineData("exponential-histogram", null, MetricChartKind.Bar)]
    [InlineData("summary", null, MetricChartKind.Bar)]
    [InlineData(null, null, MetricChartKind.Area)]
    public void ClassifyKindMapsMetricTypeAndMonotonicity(string? metricType, bool? isMonotonic, MetricChartKind expected)
    {
        var sample = new TelemetryItem
        {
            MetricType = metricType,
            IsMonotonic = isMonotonic
        };

        var actual = MetricMiniChart.ClassifyKind(sample);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void BuildBarsProducesProportionalBarsWithMinimumHeightAndSkipsZeroOrNull()
    {
        var bars = MetricMiniChart.BuildBars([null, 0d, 10d, 100d, double.NaN]);

        Assert.Equal(2, bars.Count);
        Assert.True(bars[0].Height >= MetricMiniChart.MIN_BAR_HEIGHT);
        Assert.True(bars[1].Height > bars[0].Height);
        Assert.True(bars[0].X < bars[1].X);
        Assert.All(bars, bar =>
        {
            Assert.True(bar.Width > 0d);
            Assert.InRange(bar.Y, MetricMiniChart.TOP_PADDING, MetricMiniChart.BASELINE_Y);
            Assert.Equal(MetricMiniChart.BASELINE_Y - 0.5d, bar.Y + bar.Height, 6);
        });
    }

    [Fact]
    public void BuildBarsReturnsEmptyWhenAllBucketsAreZeroOrNull()
    {
        Assert.Empty(MetricMiniChart.BuildBars([]));
        Assert.Empty(MetricMiniChart.BuildBars([null, 0d, -1d]));
    }

    [Fact]
    public void BuildAreaSpansFullWidthWhenOnlyOneBucketHasAValue()
    {
        var area = MetricMiniChart.BuildArea([null, null, 144d, null]);

        Assert.NotNull(area);
        Assert.StartsWith("M 0,", area.LinePath, StringComparison.Ordinal);
        Assert.Contains("L 240,", area.LinePath, StringComparison.Ordinal);
        Assert.StartsWith("M 0,47 L 0,", area.FillPath, StringComparison.Ordinal);
        Assert.EndsWith("240,47 Z", area.FillPath, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildAreaHandlesAllZeroAndMultiBucketSeriesWithInvariantFormatting()
    {
        var zeroArea = MetricMiniChart.BuildArea([0d, 0d, 0d]);
        Assert.NotNull(zeroArea);
        Assert.Equal("M 0,46.5 L 120,46.5 L 240,46.5", zeroArea.LinePath);

        var multiArea = MetricMiniChart.BuildArea([10d, null, 20d, -5d]);
        Assert.NotNull(multiArea);
        Assert.Equal(3, multiArea.LinePath.Count(character => character == ','));
        Assert.StartsWith("M 0,", multiArea.LinePath, StringComparison.Ordinal);
        Assert.Contains("L 240,", multiArea.LinePath, StringComparison.Ordinal);
        Assert.EndsWith("240,47 Z", multiArea.FillPath, StringComparison.Ordinal);
    }
}
