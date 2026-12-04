namespace BlazorTelemetry.Core;

public sealed class DailyDigestEmailOptions
{
    public bool Enabled { get; set; }
    public string SendTime { get; set; } = "08:00";
    public string? RecipientEmail { get; set; }
    public double SlowThresholdMs { get; set; } = 10000;
}
