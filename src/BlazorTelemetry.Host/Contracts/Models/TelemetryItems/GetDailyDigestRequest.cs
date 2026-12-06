using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Contracts.Results;
using ChannelMediator;

namespace BlazorTelemetry.Host.Contracts.Models.TelemetryItems;

public sealed record GetDailyDigestRequest(
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    double SlowThresholdMs = 10000,
    string? ServiceName = null,
    string? ExcludedServiceName = null,
    bool IncludeDetails = false,
    int MaxGroupsPerApplication = 50,
    int CancellationTokenErrorThreshold = DailyDigestEmailOptions.DEFAULT_CANCELLATION_TOKEN_ERROR_THRESHOLD) : IRequest<QueryResult<DailyDigestReport>>;
