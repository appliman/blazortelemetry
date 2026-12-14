namespace BlazorTelemetry.Core;

public sealed record MetricCatalogInstrument(
    TelemetryItem LatestSample,
    MetricChartKind ChartKind,
    IReadOnlyList<double?> Buckets);
