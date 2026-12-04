namespace BlazorTelemetry.Core;

public sealed class BrevoOptions
{
    public string? ApiKey { get; set; }
    public string? From { get; set; }
    public string FromName { get; set; } = "BlazorTelemetry";
    public string[] Recipients { get; set; } = [];
}
