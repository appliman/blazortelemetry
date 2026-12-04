namespace BlazorTelemetry.Core;

public sealed class BlazorTelemetryOptions
{
    public const string SECTION_NAME = "BlazorTelemetry";
    public const int MAX_RETENTION_DAYS = 7;

    public string ConnectionString { get; set; } = "Data Source=blazor-telemetry.db";
    public int RawRetentionDays { get; set; } = 7;
    public int MetricRetentionDays { get; set; } = 7;
    public long MaximumDatabaseBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int QueueCapacity { get; set; } = 16;
    public int IngestionAcknowledgementTimeoutSeconds { get; set; } = 30;
    public int MaximumRequestBytes { get; set; } = 8 * 1024 * 1024;
    public int MaximumAttributes { get; set; } = 128;
    public int MaximumQueryRows { get; set; } = 500;
    public int MaximumDashboardMetricRows { get; set; } = 5_000;
    public int DashboardRefreshIntervalSeconds { get; set; } = 5;
    public int DbContextPoolSize { get; set; } = 16;
    public int EvaluationIntervalSeconds { get; set; } = 30;
    public string ReaderPolicy { get; set; } = "BlazorTelemetryReader";
    public string AdministratorPolicy { get; set; } = "BlazorTelemetryAdministrator";
    public bool RequireIngestionKey { get; set; } = true;
    public Dictionary<string, string> IngestionKeys { get; set; } = new(StringComparer.Ordinal);
    public string[] AutoLoginAllowedApplications { get; set; } = [];
    public string[] SensitiveAttributePatterns { get; set; } = ["password", "secret", "token", "authorization", "cookie"];
    public WebhookOptions Webhook { get; set; } = new();
    public BrevoOptions Brevo { get; set; } = new();
    public NtfyOptions Ntfy { get; set; } = new();
    public DailyDigestEmailOptions DailyDigestEmail { get; set; } = new();
}
