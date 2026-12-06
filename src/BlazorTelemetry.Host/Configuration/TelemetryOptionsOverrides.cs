using BlazorTelemetry.Core;

namespace BlazorTelemetry.Host.Configuration;

public sealed class TelemetryOptionsOverrides
{
    public int RawRetentionDays { get; set; }
    public int MetricRetentionDays { get; set; }
    public long MaximumDatabaseBytes { get; set; }
    public int QueueCapacity { get; set; }
    public int IngestionAcknowledgementTimeoutSeconds { get; set; }
    public int MaximumRequestBytes { get; set; }
    public int MaximumAttributes { get; set; }
    public int MaximumQueryRows { get; set; }
    public int MaximumDashboardMetricRows { get; set; }
    public int DashboardRefreshIntervalSeconds { get; set; }
    public int DbContextPoolSize { get; set; }
    public int EvaluationIntervalSeconds { get; set; }
    public bool RequireIngestionKey { get; set; }
    public string[] SensitiveAttributePatterns { get; set; } = [];
    public WebhookOptions Webhook { get; set; } = new();
    public BrevoOptions Brevo { get; set; } = new();
    public NtfyOptions Ntfy { get; set; } = new();
    public DailyDigestEmailOptions DailyDigestEmail { get; set; } = new();

    public static TelemetryOptionsOverrides From(BlazorTelemetryOptions options)
    {
        return new TelemetryOptionsOverrides
        {
            RawRetentionDays = options.RawRetentionDays,
            MetricRetentionDays = options.MetricRetentionDays,
            MaximumDatabaseBytes = options.MaximumDatabaseBytes,
            QueueCapacity = options.QueueCapacity,
            IngestionAcknowledgementTimeoutSeconds = options.IngestionAcknowledgementTimeoutSeconds,
            MaximumRequestBytes = options.MaximumRequestBytes,
            MaximumAttributes = options.MaximumAttributes,
            MaximumQueryRows = options.MaximumQueryRows,
            MaximumDashboardMetricRows = options.MaximumDashboardMetricRows,
            DashboardRefreshIntervalSeconds = options.DashboardRefreshIntervalSeconds,
            DbContextPoolSize = options.DbContextPoolSize,
            EvaluationIntervalSeconds = options.EvaluationIntervalSeconds,
            RequireIngestionKey = options.RequireIngestionKey,
            SensitiveAttributePatterns = [.. options.SensitiveAttributePatterns],
            Webhook = new WebhookOptions { Url = options.Webhook.Url },
            Brevo = new BrevoOptions
            {
                From = options.Brevo.From,
                FromName = options.Brevo.FromName,
                Recipients = [.. options.Brevo.Recipients]
            },
            Ntfy = new NtfyOptions { ServerUrl = options.Ntfy.ServerUrl, Topic = options.Ntfy.Topic },
            DailyDigestEmail = new DailyDigestEmailOptions
            {
                Enabled = options.DailyDigestEmail.Enabled,
                SendTime = options.DailyDigestEmail.SendTime,
                RecipientEmail = options.DailyDigestEmail.RecipientEmail,
                SlowThresholdMs = options.DailyDigestEmail.SlowThresholdMs,
                CancellationTokenErrorThreshold = options.DailyDigestEmail.CancellationTokenErrorThreshold
            }
        };
    }
}
