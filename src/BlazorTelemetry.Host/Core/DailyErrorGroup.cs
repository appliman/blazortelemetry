namespace BlazorTelemetry.Core;

public sealed record DailyErrorGroup(
    string SourceKind,
    string SeverityLabel,
    string Title,
    string? Scope,
    long Count,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    string? SampleTraceId,
    string? SampleSpanId,
    string? ExceptionType = null,
    string? ExceptionMessage = null,
    string? StackTrace = null,
    string? SampleBody = null,
    string? HttpMethod = null,
    string? Route = null,
    string? Url = null,
    int? StatusCode = null);
