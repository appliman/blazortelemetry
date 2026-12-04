namespace BlazorTelemetry.Core;

public sealed record DailySlowdownGroup(
    string SourceKind,
    string MethodOrKind,
    string Operation,
    long Count,
    double AverageDurationMs,
    double P95DurationMs,
    double MaxDurationMs,
    DateTimeOffset LastSeenUtc,
    string? SlowestTraceId,
    string? SlowestSpanId,
    string? SampleUrl = null,
    int? SampleStatusCode = null);
