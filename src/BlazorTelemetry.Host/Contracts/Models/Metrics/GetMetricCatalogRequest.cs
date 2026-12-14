using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Contracts.Results;
using ChannelMediator;

namespace BlazorTelemetry.Host.Contracts.Models.Metrics;

public sealed record GetMetricCatalogRequest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    string? ServiceName,
    string? Search = null,
    int BucketCount = MetricMiniChart.DEFAULT_BUCKET_COUNT) : IRequest<QueryResult<MetricCatalogPage>>;
