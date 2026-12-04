namespace BlazorTelemetry.Core;

public sealed record DailyDigestReport(
    DateOnly Date,
    DateTimeOffset FromUtc,
    DateTimeOffset ToUtc,
    double SlowThresholdMs,
    int TotalApplications,
    int AffectedApplications,
    long TotalErrors,
    int TotalErrorGroups,
    long TotalSlowdowns,
    int TotalSlowdownGroups,
    double? PeakLatencyMs,
    string? PeakLatencyService,
    string? PeakLatencyOperation,
    IReadOnlyList<DailyApplicationDigest> Applications,
    IReadOnlyList<string> HealthyApplications)
{
    public static DailyDigestReport Empty(DateOnly date, DateTimeOffset fromUtc, DateTimeOffset toUtc, double slowThresholdMs)
    {
        var result = new DailyDigestReport(
            date,
            fromUtc,
            toUtc,
            slowThresholdMs,
            0,
            0,
            0,
            0,
            0,
            0,
            null,
            null,
            null,
            [],
            []);
        return result;
    }
}
