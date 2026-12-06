namespace BlazorTelemetry.Core;

public sealed class DailyDigestEmailOptions
{
    public const int DEFAULT_CANCELLATION_TOKEN_ERROR_THRESHOLD = 20;

    public bool Enabled { get; set; }
    public string SendTime { get; set; } = "08:00";
    public string? RecipientEmail { get; set; }
    public double SlowThresholdMs { get; set; } = 10000;
    public int CancellationTokenErrorThreshold { get; set; } = DEFAULT_CANCELLATION_TOKEN_ERROR_THRESHOLD;
}
