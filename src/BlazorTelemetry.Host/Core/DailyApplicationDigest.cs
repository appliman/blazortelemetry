namespace BlazorTelemetry.Core;

public sealed record DailyApplicationDigest(
    string ServiceName,
    string? Environment,
    string? ServiceVersion,
    long TotalErrors,
    long TotalSlowdowns,
    double? MaxDurationMs,
    IReadOnlyList<DailyErrorGroup> Errors,
    IReadOnlyList<DailySlowdownGroup> Slowdowns);
