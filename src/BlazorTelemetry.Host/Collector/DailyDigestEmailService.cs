using System.Globalization;
using BlazorTelemetry.Core;
using BlazorTelemetry.Host.ModelExtensions;
using Microsoft.Data.Sqlite;

namespace BlazorTelemetry.AspNetCore;

internal sealed class DailyDigestEmailService(
    IServiceScopeFactory scopeFactory,
    IHttpClientFactory httpClientFactory,
    BlazorTelemetryOptions options,
    TimeProvider timeProvider,
    IHostEnvironment hostEnvironment,
    ILogger<DailyDigestEmailService> logger) : BackgroundService
{
    private readonly string _stateFilePath = ResolveStateFilePath(options.ConnectionString);
    private DateOnly? _lastSentReportDate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), timeProvider);
        do
        {
            await TrySendIfDue(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task<bool> TrySendIfDue(CancellationToken cancellationToken)
    {
        var digestOptions = options.DailyDigestEmail;
        if (!digestOptions.Enabled)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(digestOptions.RecipientEmail)
            || string.IsNullOrWhiteSpace(options.Brevo.ApiKey)
            || string.IsNullOrWhiteSpace(options.Brevo.From))
        {
            return false;
        }

        if (!TimeOnly.TryParseExact(digestOptions.SendTime?.Trim() ?? string.Empty, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sendTime))
        {
            return false;
        }

        var localNow = timeProvider.GetLocalNow();
        var currentTime = TimeOnly.FromDateTime(localNow.DateTime);
        if (currentTime < sendTime)
        {
            return false;
        }

        var yesterday = DateOnly.FromDateTime(localNow.DateTime).AddDays(-1);
        if (HasAlreadySentFor(yesterday))
        {
            return false;
        }

        try
        {
            var localZone = timeProvider.LocalTimeZone;
            var localStart = yesterday.ToDateTime(TimeOnly.MinValue);
            var localNextStart = yesterday.AddDays(1).ToDateTime(TimeOnly.MinValue);
            var fromUtc = new DateTimeOffset(localStart, localZone.GetUtcOffset(localStart)).ToUniversalTime();
            var toUtc = new DateTimeOffset(localNextStart, localZone.GetUtcOffset(localNextStart)).AddTicks(-1).ToUniversalTime();

            using var scope = scopeFactory.CreateScope();
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            var report = await mediator.GetDailyDigest(
                fromUtc,
                toUtc,
                digestOptions.SlowThresholdMs,
                serviceName: null,
                excludedServiceName: hostEnvironment.ApplicationName,
                cancellationToken,
                includeDetails: true,
                cancellationTokenErrorThreshold: digestOptions.CancellationTokenErrorThreshold);

            if (report.TotalErrors == 0)
            {
                PersistLastSentDate(yesterday);
                logger.LogInformation("Daily digest email for {ReportDate} skipped because no errors were recorded.", yesterday);
                return false;
            }

            var (subject, textBody, htmlBody) = DailyDigestEmailFormatter.Format(report);
            var recipient = digestOptions.RecipientEmail.Trim();

            await BrevoEmail.Send(
                httpClientFactory,
                options.Brevo,
                subject,
                textBody,
                cancellationToken,
                htmlBody,
                [recipient]);

            PersistLastSentDate(yesterday);
            logger.LogInformation("Daily digest email for {ReportDate} sent via Brevo to {Recipient}.", yesterday, recipient);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Failed to send daily digest email for {ReportDate}.", yesterday);
            return false;
        }
    }

    private bool HasAlreadySentFor(DateOnly reportDate)
    {
        if (_lastSentReportDate == reportDate)
        {
            return true;
        }

        if (!File.Exists(_stateFilePath))
        {
            return false;
        }

        try
        {
            var content = File.ReadAllText(_stateFilePath).Trim();
            if (DateOnly.TryParseExact(content, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var persisted))
            {
                _lastSentReportDate = persisted;
                return persisted == reportDate;
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Unable to read daily digest state file {StateFilePath}.", _stateFilePath);
        }

        return false;
    }

    private void PersistLastSentDate(DateOnly reportDate)
    {
        _lastSentReportDate = reportDate;
        try
        {
            var directory = Path.GetDirectoryName(_stateFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(_stateFilePath, reportDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Unable to persist daily digest state file {StateFilePath}.", _stateFilePath);
        }
    }

    private static string ResolveStateFilePath(string connectionString)
    {
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        var fullPath = Path.GetFullPath(string.IsNullOrWhiteSpace(dataSource) ? "telemetry.db" : dataSource);
        var directory = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory;
        var result = Path.Combine(directory, "blazor-telemetry-daily-digest-state.txt");
        return result;
    }
}
