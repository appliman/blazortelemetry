using System.Net;
using System.Text.Json;
using BlazorTelemetry.AspNetCore;
using BlazorTelemetry.Core;
using BlazorTelemetry.Host.ModelExtensions;
using BlazorTelemetry.Sqlite;
using ChannelMediator;
using ChannelMediator.InMemory;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlazorTelemetry.Tests;

public sealed class DailyDigestEmailTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-digest-email-{Guid.NewGuid():N}");
    private ServiceProvider _provider = null!;
    private IMediator _mediator = null!;
    private string _connectionString = string.Empty;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _connectionString = $"Data Source={Path.Combine(_directory, "telemetry.db")}";
        var dbOptions = new DbContextOptionsBuilder<TelemetryDbContext>()
            .UseSqlite(_connectionString)
            .Options;

        await using (var context = new TelemetryDbContext(dbOptions))
        {
            await context.Database.MigrateAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(new TestDbContextFactory(dbOptions));
        services.AddSingleton(new BlazorTelemetryOptions { ConnectionString = _connectionString });
        services.AddChannelMediator(
            configuration => configuration.UseChannelMediatorInMemory(),
            typeof(BlazorTelemetryServiceCollectionExtensions).Assembly);

        _provider = services.BuildServiceProvider();
        _mediator = _provider.GetRequiredService<IMediator>();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, true);
        }
    }

    [Fact]
    public void FormatterEncodesHtmlAndIncludesErrorsAndSlowdowns()
    {
        var report = new DailyDigestReport(
            Date: new DateOnly(2026, 12, 3),
            FromUtc: new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero),
            ToUtc: new DateTimeOffset(2026, 12, 3, 23, 59, 59, TimeSpan.Zero),
            SlowThresholdMs: 10000,
            TotalApplications: 2,
            AffectedApplications: 1,
            TotalErrors: 3,
            TotalErrorGroups: 1,
            TotalSlowdowns: 2,
            TotalSlowdownGroups: 1,
            PeakLatencyMs: 12500,
            PeakLatencyService: "Orders.Api",
            PeakLatencyOperation: "POST /api/orders",
            Applications:
            [
                new DailyApplicationDigest(
                    ServiceName: "Orders.Api",
                    Environment: "Production",
                    ServiceVersion: "1.0.0",
                    TotalErrors: 3,
                    TotalSlowdowns: 2,
                    MaxDurationMs: 12500,
                    Errors:
                    [
                        new DailyErrorGroup(
                            SourceKind: "Log",
                            SeverityLabel: "ERROR",
                            Title: "Failed <script>alert(1)</script>",
                            Scope: "OrdersService",
                            Count: 3,
                            FirstSeenUtc: new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero),
                            LastSeenUtc: new DateTimeOffset(2026, 12, 3, 11, 0, 0, TimeSpan.Zero),
                            SampleTraceId: "trace-123",
                            SampleSpanId: "span-123",
                            StackTrace: "at OrdersService.Submit()")
                    ],
                    Slowdowns:
                    [
                        new DailySlowdownGroup(
                            SourceKind: "Http",
                            MethodOrKind: "POST",
                            Operation: "/api/orders",
                            Count: 2,
                            AverageDurationMs: 11250,
                            P95DurationMs: 12500,
                            MaxDurationMs: 12500,
                            LastSeenUtc: new DateTimeOffset(2026, 12, 3, 11, 5, 0, TimeSpan.Zero),
                            SlowestTraceId: "trace-slow-1",
                            SlowestSpanId: "span-slow-1")
                    ])
            ],
            HealthyApplications: ["Identity.Service"]);

        var (subject, textBody, htmlBody) = DailyDigestEmailFormatter.Format(report);

        Assert.Contains("2026-12-03", subject);
        Assert.Contains("3 errors", subject);
        Assert.Contains("2 slowdowns", subject);
        Assert.Contains("Orders.Api", textBody);
        Assert.Contains("at OrdersService.Submit()", textBody);
        Assert.Contains("Identity.Service", textBody);
        Assert.DoesNotContain("<script>alert(1)</script>", htmlBody);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", htmlBody);
    }

    [Fact]
    public async Task ScheduledWorkerSendsYesterdayDigestOnceAfterConfiguredTime()
    {
        var yesterdayNoonLocal = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        await _mediator.Store(
            [
                new TelemetryItem
                {
                    Kind = TelemetryKind.Log,
                    ServiceName = "Billing.Api",
                    TimestampUtc = yesterdayNoonLocal,
                    ObservedUtc = yesterdayNoonLocal,
                    Name = "PaymentError",
                    SeverityNumber = 17,
                    Body = "Gateway timeout"
                }
            ],
            CancellationToken.None);

        var options = new BlazorTelemetryOptions
        {
            ConnectionString = _connectionString,
            Brevo = new BrevoOptions
            {
                ApiKey = "xkeysib-test-key",
                From = "alerts@appliman.test",
                FromName = "BlazorTelemetry"
            },
            DailyDigestEmail = new DailyDigestEmailOptions
            {
                Enabled = true,
                SendTime = "08:00",
                RecipientEmail = "ops@appliman.test",
                SlowThresholdMs = 10000
            }
        };

        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 4, 7, 59, 0, TimeSpan.Zero));
        var handler = new RecordingHttpHandler();
        var httpClientFactory = new StubHttpClientFactory(handler);
        var hostEnv = new StubHostEnvironment("BlazorTelemetry.Host");

        var service = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            options,
            fakeTime,
            hostEnv,
            NullLogger<DailyDigestEmailService>.Instance);

        // Before 08:00: should not send.
        Assert.False(await service.TrySendIfDue(CancellationToken.None));
        Assert.Empty(handler.Requests);

        // At 08:00: should send yesterday's report once.
        fakeTime.SetUtcNow(new DateTimeOffset(2026, 12, 4, 8, 0, 0, TimeSpan.Zero));
        Assert.True(await service.TrySendIfDue(CancellationToken.None));
        var sentRequest = Assert.Single(handler.Requests);
        Assert.Equal("xkeysib-test-key", sentRequest.ApiKey);

        using var payload = JsonDocument.Parse(sentRequest.Body);
        Assert.Equal("ops@appliman.test", payload.RootElement.GetProperty("to")[0].GetProperty("email").GetString());
        Assert.Contains("2026-12-03", payload.RootElement.GetProperty("subject").GetString());
        Assert.Contains("Billing.Api", payload.RootElement.GetProperty("textContent").GetString());
        Assert.Contains("Billing.Api", payload.RootElement.GetProperty("htmlContent").GetString());

        // Second tick on same day: should not duplicate.
        Assert.False(await service.TrySendIfDue(CancellationToken.None));
        Assert.Single(handler.Requests);

        // Restarted service instance on same day: persisted state prevents duplicate.
        var restartedService = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            options,
            fakeTime,
            hostEnv,
            NullLogger<DailyDigestEmailService>.Instance);
        Assert.False(await restartedService.TrySendIfDue(CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ScheduledWorkerSkipsWhenDisabledOrBrevoIncomplete()
    {
        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
        var handler = new RecordingHttpHandler();
        var options = new BlazorTelemetryOptions
        {
            ConnectionString = _connectionString,
            DailyDigestEmail = new DailyDigestEmailOptions
            {
                Enabled = false,
                SendTime = "08:00",
                RecipientEmail = "ops@appliman.test"
            }
        };

        var service = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new StubHttpClientFactory(handler),
            options,
            fakeTime,
            new StubHostEnvironment("BlazorTelemetry.Host"),
            NullLogger<DailyDigestEmailService>.Instance);

        Assert.False(await service.TrySendIfDue(CancellationToken.None));

        options.DailyDigestEmail.Enabled = true;
        Assert.False(await service.TrySendIfDue(CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ScheduledWorkerSkipsWhenZeroErrorsEvenWithSlowdownsAndSuppressedCancellationTokenErrors()
    {
        var yesterdayNoonLocal = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var items = new List<TelemetryItem>
        {
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Catalog.Api",
                TimestampUtc = yesterdayNoonLocal,
                ObservedUtc = yesterdayNoonLocal,
                Name = "GET /api/slow",
                HttpMethod = "GET",
                Route = "/api/slow",
                StatusCode = 200,
                DurationMs = 12000
            }
        };
        for (var i = 0; i < 5; i++)
        {
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Catalog.Api",
                TimestampUtc = yesterdayNoonLocal.AddMinutes(i),
                ObservedUtc = yesterdayNoonLocal.AddMinutes(i),
                Name = "Aborted",
                SeverityNumber = 17,
                Body = "CancellationToken cancelled"
            });
        }

        await _mediator.Store(items, CancellationToken.None);

        var options = new BlazorTelemetryOptions
        {
            ConnectionString = _connectionString,
            Brevo = new BrevoOptions
            {
                ApiKey = "xkeysib-test-key",
                From = "alerts@appliman.test",
                FromName = "BlazorTelemetry"
            },
            DailyDigestEmail = new DailyDigestEmailOptions
            {
                Enabled = true,
                SendTime = "08:00",
                RecipientEmail = "ops@appliman.test",
                SlowThresholdMs = 10000,
                CancellationTokenErrorThreshold = 20
            }
        };

        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 4, 8, 5, 0, TimeSpan.Zero));
        var handler = new RecordingHttpHandler();
        var httpClientFactory = new StubHttpClientFactory(handler);
        var hostEnv = new StubHostEnvironment("BlazorTelemetry.Host");

        var service = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            options,
            fakeTime,
            hostEnv,
            NullLogger<DailyDigestEmailService>.Instance);

        Assert.False(await service.TrySendIfDue(CancellationToken.None));
        Assert.Empty(handler.Requests);

        // State file should be persisted so subsequent ticks / restarts on the same day do not send either.
        var restartedService = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            httpClientFactory,
            options,
            fakeTime,
            hostEnv,
            NullLogger<DailyDigestEmailService>.Instance);
        Assert.False(await restartedService.TrySendIfDue(CancellationToken.None));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ScheduledWorkerSendsWhenCancellationTokenErrorsReachConfiguredThreshold()
    {
        var yesterdayNoonLocal = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var items = new List<TelemetryItem>();
        for (var i = 0; i < 3; i++)
        {
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Checkout.Api",
                TimestampUtc = yesterdayNoonLocal.AddMinutes(i),
                ObservedUtc = yesterdayNoonLocal.AddMinutes(i),
                Name = "RequestAborted",
                SeverityNumber = 17,
                Body = "CancellationToken cancelled"
            });
        }

        await _mediator.Store(items, CancellationToken.None);

        var options = new BlazorTelemetryOptions
        {
            ConnectionString = _connectionString,
            Brevo = new BrevoOptions
            {
                ApiKey = "xkeysib-test-key",
                From = "alerts@appliman.test",
                FromName = "BlazorTelemetry"
            },
            DailyDigestEmail = new DailyDigestEmailOptions
            {
                Enabled = true,
                SendTime = "08:00",
                RecipientEmail = "ops@appliman.test",
                SlowThresholdMs = 10000,
                CancellationTokenErrorThreshold = 3
            }
        };

        var fakeTime = new MutableTimeProvider(new DateTimeOffset(2026, 12, 4, 8, 5, 0, TimeSpan.Zero));
        var handler = new RecordingHttpHandler();
        var service = new DailyDigestEmailService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            new StubHttpClientFactory(handler),
            options,
            fakeTime,
            new StubHostEnvironment("BlazorTelemetry.Host"),
            NullLogger<DailyDigestEmailService>.Instance);

        Assert.True(await service.TrySendIfDue(CancellationToken.None));
        var sentRequest = Assert.Single(handler.Requests);
        using var payload = JsonDocument.Parse(sentRequest.Body);
        Assert.Contains("CancellationToken errors", payload.RootElement.GetProperty("textContent").GetString());
        Assert.Contains("CancellationToken errors", payload.RootElement.GetProperty("htmlContent").GetString());
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public void SetUtcNow(DateTimeOffset value) => _utcNow = value;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("https://api.brevo.com/v3/")
        };
    }

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        public List<(string? ApiKey, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var apiKey = request.Headers.TryGetValues("api-key", out var values) ? values.FirstOrDefault() : null;
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((apiKey, body));
            return new HttpResponseMessage(HttpStatusCode.Created);
        }
    }

    private sealed class StubHostEnvironment(string applicationName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = applicationName;
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
