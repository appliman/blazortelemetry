namespace BlazorTelemetry.Core;

public sealed record MetricCatalogPage(
    IReadOnlyList<MetricCatalogInstrument> Instruments,
    int TotalSamples,
    bool IsTruncated);
