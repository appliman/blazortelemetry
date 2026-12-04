using BlazorTelemetry.Core;
using BlazorTelemetry.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ChannelMediator.InMemory;
using FluentValidation;
using BlazorTelemetry.Host.Configuration;
using BlazorTelemetry.Host.Validators;

namespace BlazorTelemetry.AspNetCore;

public static class BlazorTelemetryServiceCollectionExtensions
{
    public static IServiceCollection AddBlazorTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<BlazorTelemetryOptions>? configure = null)
    {
        services.AddOptions<BlazorTelemetryOptions>()
            .Bind(configuration.GetSection(BlazorTelemetryOptions.SECTION_NAME))
            .Validate(
                options => options.RawRetentionDays is > 0 and <= BlazorTelemetryOptions.MAX_RETENTION_DAYS
                    && options.MetricRetentionDays is > 0 and <= BlazorTelemetryOptions.MAX_RETENTION_DAYS,
                "Retention values must be between 1 and 7 days.")
            .Validate(options => options.QueueCapacity > 0, "The ingestion queue capacity must be positive.")
            .Validate(options => options.IngestionAcknowledgementTimeoutSeconds > 0, "The ingestion acknowledgement timeout must be positive.")
            .Validate(options => options.MaximumDashboardMetricRows > 0, "The dashboard metric row limit must be positive.")
            .Validate(options => options.DashboardRefreshIntervalSeconds > 0, "The dashboard refresh interval must be positive.")
            .Validate(options => options.DbContextPoolSize > 0, "The database context pool size must be positive.")
            .ValidateOnStart();

        if (configure is not null)
        {
            services.PostConfigure(configure);
        }

        var snapshot = new BlazorTelemetryOptions();
        configuration.GetSection(BlazorTelemetryOptions.SECTION_NAME).Bind(snapshot);
        configure?.Invoke(snapshot);
        EnsureDatabaseDirectory(snapshot.ConnectionString);

        services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<IOptions<BlazorTelemetryOptions>>().Value);
        services.AddBlazorTelemetrySqlite(snapshot.ConnectionString, snapshot.DbContextPoolSize);
        services.AddChannelMediator(configuration => configuration.UseChannelMediatorInMemory(), typeof(BlazorTelemetryServiceCollectionExtensions).Assembly);
        services.AddValidatorsFromAssemblyContaining<AlertRuleValidator>();
        services.AddRequestDecompression();
        services.AddGrpc(options => options.MaxReceiveMessageSize = snapshot.MaximumRequestBytes);
        services.AddSingleton<CollectorCounters>();
        services.AddSingleton<IngestionCoordinator>();
        services.AddSingleton<IngestionKeyAuthorizer>();
        services.AddSingleton<OtlpValueConverter>();
        services.AddSingleton<OtlpParser>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddHostedService<TelemetryRetentionService>();
        services.AddHostedService<AlertEvaluationService>();
        services.AddHostedService<NotificationDeliveryService>();
        services.AddHostedService<DailyDigestEmailService>();
        services.AddHttpClient();
        var destinationPolicy = new NotificationDestinationPolicy(configuration.GetSection("NotificationSecurity:AllowedPrivateHosts").Get<string[]>() ?? []);
        services.AddHttpClient(nameof(NotificationDeliveryService), client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(destinationPolicy.CreateHandler);
        services.AddHttpClient(BrevoEmail.HTTP_CLIENT_NAME, client =>
        {
            client.BaseAddress = new Uri("https://api.brevo.com/v3/");
            client.Timeout = TimeSpan.FromSeconds(15);
        })
        .RedactLoggedHeaders(["api-key"])
        .ConfigurePrimaryHttpMessageHandler(destinationPolicy.CreateHandler);
        return services;
    }

    private static void EnsureDatabaseDirectory(string connectionString)
    {
        var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connectionString);
        var fullPath = Path.GetFullPath(builder.DataSource);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
