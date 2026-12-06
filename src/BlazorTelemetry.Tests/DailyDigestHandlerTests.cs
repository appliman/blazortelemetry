using BlazorTelemetry.AspNetCore;
using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Contracts.Models.TelemetryItems;
using BlazorTelemetry.Host.Mcp;
using BlazorTelemetry.Host.ModelExtensions;
using BlazorTelemetry.Sqlite;
using ChannelMediator;
using ChannelMediator.InMemory;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlazorTelemetry.Tests;

public sealed class DailyDigestHandlerTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private ServiceProvider _provider = null!;
    private IMediator _mediator = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TelemetryDbContext>()
            .UseSqlite(_connection)
            .Options;

        await using (var context = new TelemetryDbContext(options))
        {
            await context.Database.MigrateAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(new TestDbContextFactory(options));
        services.AddSingleton(new BlazorTelemetryOptions());
        services.AddChannelMediator(
            configuration => configuration.UseChannelMediatorInMemory(),
            typeof(BlazorTelemetryServiceCollectionExtensions).Assembly);

        _provider = services.BuildServiceProvider();
        _mediator = _provider.GetRequiredService<IMediator>();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task DailyDigestGroupsErrorsAndExcludes4xx()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);

        var items = new List<TelemetryItem>
        {
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Orders.Api",
                Environment = "Production",
                ServiceVersion = "2.4.1",
                TimestampUtc = dayStart.AddHours(10),
                ObservedUtc = dayStart.AddHours(10),
                Name = "OrderError",
                ScopeName = "OrdersRepository",
                SeverityNumber = 21,
                SeverityText = "Critical",
                Body = "Timeout expired",
                AttributesJson = """{"exception.type":"Microsoft.Data.SqlClient.SqlException","exception.message":"Execution Timeout Expired","exception.stacktrace":"at OrdersRepository.Save()"}""",
                TraceId = "trace-log-1",
                SpanId = "span-log-1"
            },
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Orders.Api",
                Environment = "Production",
                ServiceVersion = "2.4.1",
                TimestampUtc = dayStart.AddHours(11),
                ObservedUtc = dayStart.AddHours(11),
                Name = "OrderError",
                ScopeName = "OrdersRepository",
                SeverityNumber = 21,
                SeverityText = "Critical",
                Body = "Timeout expired",
                AttributesJson = """{"exception.type":"Microsoft.Data.SqlClient.SqlException","exception.message":"Execution Timeout Expired","exception.stacktrace":"at OrdersRepository.Save()"}""",
                TraceId = "trace-log-2",
                SpanId = "span-log-2"
            },
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddHours(12),
                ObservedUtc = dayStart.AddHours(12),
                Name = "OrderInfo",
                SeverityNumber = 9,
                SeverityText = "Information",
                Body = "Order created"
            },
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddHours(13),
                ObservedUtc = dayStart.AddHours(13),
                Name = "POST /api/orders",
                HttpMethod = "POST",
                Route = "/api/orders",
                StatusCode = 500,
                DurationMs = 250,
                TraceId = "trace-http-500",
                SpanId = "span-http-500"
            },
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddHours(14),
                ObservedUtc = dayStart.AddHours(14),
                Name = "GET /api/orders/missing",
                HttpMethod = "GET",
                Route = "/api/orders/{id}",
                StatusCode = 404,
                DurationMs = 45,
                TraceId = "trace-http-404",
                SpanId = "span-http-404"
            },
            new()
            {
                Kind = TelemetryKind.Trace,
                ServiceName = "Billing.Api",
                TimestampUtc = dayStart.AddHours(9),
                ObservedUtc = dayStart.AddHours(9),
                Name = "Stripe.Charge",
                ScopeName = "StripeClient",
                StatusCode = 2,
                Body = "Rate limit exceeded",
                DurationMs = 400,
                TraceId = "trace-span-err",
                SpanId = "span-err-1"
            }
        };

        await _mediator.Store(items, CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, null, CancellationToken.None, includeDetails: true);

        Assert.Equal(2, digest.TotalApplications);
        Assert.Equal(2, digest.AffectedApplications);
        Assert.Equal(4, digest.TotalErrors);
        Assert.Equal(3, digest.TotalErrorGroups);
        Assert.Empty(digest.HealthyApplications);

        var ordersApp = digest.Applications[0];
        Assert.Equal("Orders.Api", ordersApp.ServiceName);
        Assert.Equal("Production", ordersApp.Environment);
        Assert.Equal("2.4.1", ordersApp.ServiceVersion);
        Assert.Equal(3, ordersApp.TotalErrors);
        Assert.Equal(2, ordersApp.Errors.Count);

        var criticalGroup = ordersApp.Errors[0];
        Assert.Equal("CRITICAL", criticalGroup.SeverityLabel);
        Assert.Equal("SqlException: Execution Timeout Expired", criticalGroup.Title);
        Assert.Equal(2, criticalGroup.Count);
        Assert.Equal("trace-log-2", criticalGroup.SampleTraceId);
        Assert.Equal("Microsoft.Data.SqlClient.SqlException", criticalGroup.ExceptionType);
        Assert.Equal("at OrdersRepository.Save()", criticalGroup.StackTrace);

        var httpGroup = ordersApp.Errors[1];
        Assert.Equal("HTTP 500", httpGroup.SeverityLabel);
        Assert.Equal("POST /api/orders", httpGroup.Title);
        Assert.Equal(1, httpGroup.Count);

        var billingApp = digest.Applications[1];
        Assert.Equal("Billing.Api", billingApp.ServiceName);
        var spanGroup = Assert.Single(billingApp.Errors);
        Assert.Equal("SPAN ERROR", spanGroup.SeverityLabel);
        Assert.Equal("Stripe.Charge: Rate limit exceeded", spanGroup.Title);
    }

    [Fact]
    public async Task DailyDigestCalculatesSlowdownStatsAndDeduplicatesHttpAndTraceSpans()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);

        var items = new List<TelemetryItem>
        {
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Catalog.Api",
                TimestampUtc = dayStart.AddHours(8),
                ObservedUtc = dayStart.AddHours(8),
                Name = "GET /api/products",
                HttpMethod = "GET",
                Route = "/api/products",
                StatusCode = 200,
                DurationMs = 3100,
                TraceId = "trace-slow-1",
                SpanId = "span-shared-1"
            },
            new()
            {
                Kind = TelemetryKind.Trace,
                ServiceName = "Catalog.Api",
                TimestampUtc = dayStart.AddHours(8),
                ObservedUtc = dayStart.AddHours(8),
                Name = "GET /api/products",
                StatusCode = 1,
                DurationMs = 3100,
                TraceId = "trace-slow-1",
                SpanId = "span-shared-1"
            },
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Catalog.Api",
                TimestampUtc = dayStart.AddHours(9),
                ObservedUtc = dayStart.AddHours(9),
                Name = "GET /api/products",
                HttpMethod = "GET",
                Route = "/api/products",
                StatusCode = 200,
                DurationMs = 4900,
                TraceId = "trace-slow-2",
                SpanId = "span-req-2"
            },
            new()
            {
                Kind = TelemetryKind.Request,
                ServiceName = "Catalog.Api",
                TimestampUtc = dayStart.AddHours(10),
                ObservedUtc = dayStart.AddHours(10),
                Name = "GET /api/products",
                HttpMethod = "GET",
                Route = "/api/products",
                StatusCode = 200,
                DurationMs = 2500,
                TraceId = "trace-fast",
                SpanId = "span-fast"
            },
            new()
            {
                Kind = TelemetryKind.Trace,
                ServiceName = "Catalog.Api",
                TimestampUtc = dayStart.AddHours(11),
                ObservedUtc = dayStart.AddHours(11),
                Name = "EF Core SELECT Products",
                StatusCode = 1,
                DurationMs = 3500,
                TraceId = "trace-db-1",
                SpanId = "span-db-1"
            }
        };

        await _mediator.Store(items, CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, null, CancellationToken.None);

        Assert.Equal(3, digest.TotalSlowdowns);
        Assert.Equal(2, digest.TotalSlowdownGroups);
        Assert.Equal(4900, digest.PeakLatencyMs);
        Assert.Equal("Catalog.Api", digest.PeakLatencyService);
        Assert.Equal("GET /api/products", digest.PeakLatencyOperation);

        var app = Assert.Single(digest.Applications);
        Assert.Equal(2, app.Slowdowns.Count);

        var httpSlow = app.Slowdowns[0];
        Assert.Equal("Http", httpSlow.SourceKind);
        Assert.Equal("GET", httpSlow.MethodOrKind);
        Assert.Equal("/api/products", httpSlow.Operation);
        Assert.Equal(2, httpSlow.Count);
        Assert.Equal(4000, httpSlow.AverageDurationMs);
        Assert.Equal(3100, httpSlow.P95DurationMs);
        Assert.Equal(4900, httpSlow.MaxDurationMs);
        Assert.Equal("trace-slow-2", httpSlow.SlowestTraceId);

        var spanSlow = app.Slowdowns[1];
        Assert.Equal("Trace", spanSlow.SourceKind);
        Assert.Equal("SPAN", spanSlow.MethodOrKind);
        Assert.Equal("EF Core SELECT Products", spanSlow.Operation);
        Assert.Equal(1, spanSlow.Count);
    }

    [Fact]
    public async Task DailyDigestRespectsDayBoundariesHealthyAppsAndExclusions()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);

        var items = new List<TelemetryItem>
        {
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Yesterday.Api",
                TimestampUtc = dayStart.AddMinutes(-5),
                ObservedUtc = dayStart.AddMinutes(-5),
                Name = "OldError",
                SeverityNumber = 17,
                Body = "Yesterday failure"
            },
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Identity.Service",
                TimestampUtc = dayStart.AddHours(8),
                ObservedUtc = dayStart.AddHours(8),
                Name = "LoginOk",
                SeverityNumber = 9,
                Body = "User signed in"
            },
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "BlazorTelemetry.Host",
                TimestampUtc = dayStart.AddHours(9),
                ObservedUtc = dayStart.AddHours(9),
                Name = "SelfError",
                SeverityNumber = 17,
                Body = "Host log"
            },
            new()
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Checkout.Api",
                TimestampUtc = dayStart.AddHours(10),
                ObservedUtc = dayStart.AddHours(10),
                Name = "Fail",
                SeverityNumber = 17,
                Body = "Payment failed"
            }
        };

        await _mediator.Store(items, CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, "BlazorTelemetry.Host", CancellationToken.None, includeDetails: false);

        Assert.Equal(2, digest.TotalApplications);
        Assert.Equal(1, digest.AffectedApplications);
        Assert.Single(digest.Applications);
        Assert.Equal("Checkout.Api", digest.Applications[0].ServiceName);
        Assert.Null(digest.Applications[0].Errors[0].SampleBody);
        var healthy = Assert.Single(digest.HealthyApplications);
        Assert.Equal("Identity.Service", healthy);
    }

    [Fact]
    public async Task McpToolGetDailyDigestReturnsDetailedReportAndValidatesArguments()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var localNoon = today.ToDateTime(new TimeOnly(12, 0));
        var noonUtc = new DateTimeOffset(localNoon, TimeZoneInfo.Local.GetUtcOffset(localNoon)).ToUniversalTime();

        await _mediator.Store(
            [
                new TelemetryItem
                {
                    Kind = TelemetryKind.Log,
                    ServiceName = "McpTest.Api",
                    TimestampUtc = noonUtc,
                    ObservedUtc = noonUtc,
                    Name = "Unhandled",
                    SeverityNumber = 17,
                    Body = "Boom",
                    AttributesJson = """{"exception.type":"System.InvalidOperationException","exception.message":"Bad state","exception.stacktrace":"at McpTest.Run()"}""",
                    TraceId = "mcp-trace-1",
                    SpanId = "mcp-span-1"
                }
            ],
            CancellationToken.None);

        var mcpTools = new TelemetryMcpTools(_mediator);

        var report = await mcpTools.GetDailyDigest(date: today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(10000, report.SlowThresholdMs);
        var app = Assert.Single(report.Applications);
        Assert.Equal("McpTest.Api", app.ServiceName);
        var error = Assert.Single(app.Errors);
        Assert.Equal("System.InvalidOperationException", error.ExceptionType);
        Assert.Equal("at McpTest.Run()", error.StackTrace);

        await Assert.ThrowsAsync<ArgumentException>(() => mcpTools.GetDailyDigest(date: "invalid-date"));
        await Assert.ThrowsAsync<ArgumentException>(() => mcpTools.GetDailyDigest(slowThresholdMs: -1));
    }

    [Fact]
    public async Task DailyDigestReturnsBrokenRulesOnStorageFailure()
    {
        var missingDatabase = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-digest-missing-{Guid.NewGuid():N}.db");
        var invalidOptions = new DbContextOptionsBuilder<TelemetryDbContext>().UseSqlite($"Data Source={missingDatabase}").Options;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(new TestDbContextFactory(invalidOptions));
        services.AddSingleton(new BlazorTelemetryOptions());
        services.AddChannelMediator(
            configuration => configuration.UseChannelMediatorInMemory(),
            typeof(BlazorTelemetryServiceCollectionExtensions).Assembly);
        await using var provider = services.BuildServiceProvider();

        var fromUtc = DateTimeOffset.UtcNow.AddHours(-1);
        var toUtc = DateTimeOffset.UtcNow;
        var result = await provider.GetRequiredService<IMediator>()
            .Send(new GetDailyDigestRequest(fromUtc, toUtc), CancellationToken.None);

        Assert.True(result.HasError);
        Assert.NotEmpty(result.BrokenRules);
    }

    [Fact]
    public async Task DailyDigestReadsExceptionStackTraceFromTraceEvents()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);

        await _mediator.Store(
            [
                new TelemetryItem
                {
                    Kind = TelemetryKind.Trace,
                    ServiceName = "ApplimanPresentation",
                    TimestampUtc = dayStart.AddHours(9),
                    ObservedUtc = dayStart.AddHours(9),
                    Name = "GET",
                    ScopeName = "System.Net.Http",
                    StatusCode = 2,
                    AttributesJson = """{"error.type":"System.Threading.Tasks.TaskCanceledException","url.full":"https://www.microsoft.com/download"}""",
                    TraceId = "trace-event-1",
                    SpanId = "span-event-1",
                    Events =
                    [
                        new TelemetryTraceEvent
                        {
                            Ordinal = 0,
                            TimestampUtc = dayStart.AddHours(9),
                            Name = "exception",
                            AttributesJson = """{"exception.message":"The operation was canceled.","exception.stacktrace":"System.Threading.Tasks.TaskCanceledException: The operation was canceled.\n   at System.Net.Http.HttpClient.SendAsync()"}"""
                        }
                    ]
                }
            ],
            CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, null, CancellationToken.None, includeDetails: true);

        var app = Assert.Single(digest.Applications);
        var error = Assert.Single(app.Errors);
        Assert.Equal("TaskCanceledException: The operation was canceled.", error.Title);
        Assert.Equal("The operation was canceled.", error.ExceptionMessage);
        Assert.Contains("at System.Net.Http.HttpClient.SendAsync()", error.StackTrace);
    }

    [Fact]
    public async Task DailyDigestIgnoresCancellationTokenErrorsBelowThreshold()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);
        var items = new List<TelemetryItem>();

        for (var i = 0; i < 19; i++)
        {
            var variant = i % 4;
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddMinutes(i + 1),
                ObservedUtc = dayStart.AddMinutes(i + 1),
                Name = variant == 1 ? "CancellationToken aborted" : "RequestCancelled",
                SeverityNumber = 17,
                Body = variant switch
                {
                    1 => null,
                    3 => "Aborted due to cancellationtoken timeout",
                    _ => "Request aborted"
                },
                AttributesJson = variant switch
                {
                    0 => """{"exception.type":"MyApp.CustomCancellationTokenException","exception.message":"Aborted"}""",
                    2 => """{"exception.type":"System.Exception","exception.message":"Failure while observing CancellationToken"}""",
                    _ => "{}"
                }
            });
        }

        await _mediator.Store(items, CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, null, CancellationToken.None, includeDetails: true);

        Assert.Equal(1, digest.TotalApplications);
        Assert.Equal(0, digest.AffectedApplications);
        Assert.Equal(0, digest.TotalErrors);
        Assert.Equal(0, digest.TotalErrorGroups);
        Assert.Empty(digest.Applications);
        Assert.Equal(["Orders.Api"], digest.HealthyApplications);
    }

    [Fact]
    public async Task DailyDigestGroupsAllCancellationTokenErrorsWhenThresholdReachedPerApplication()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);
        var items = new List<TelemetryItem>();

        // 20 CancellationToken errors in Orders.Api across logs and traces => grouped into 1 group.
        for (var i = 0; i < 12; i++)
        {
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddMinutes(i + 1),
                ObservedUtc = dayStart.AddMinutes(i + 1),
                Name = "RequestAborted",
                SeverityNumber = 17,
                Body = "Client disconnected",
                AttributesJson = """{"exception.type":"MyApp.ClientCancellationTokenException","exception.message":"Aborted"}""",
                TraceId = $"trace-ct-log-{i}",
                SpanId = $"span-ct-log-{i}"
            });
        }

        for (var i = 0; i < 8; i++)
        {
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Trace,
                ServiceName = "Orders.Api",
                TimestampUtc = dayStart.AddMinutes(20 + i),
                ObservedUtc = dayStart.AddMinutes(20 + i),
                Name = "GET /api/orders",
                StatusCode = 2,
                Body = "Waiting for CancellationToken failed",
                TraceId = $"trace-ct-span-{i}",
                SpanId = $"span-ct-span-{i}"
            });
        }

        // 15 CancellationToken errors in Billing.Api (< 20 threshold) => ignored.
        for (var i = 0; i < 15; i++)
        {
            items.Add(new TelemetryItem
            {
                Kind = TelemetryKind.Log,
                ServiceName = "Billing.Api",
                TimestampUtc = dayStart.AddMinutes(i + 1),
                ObservedUtc = dayStart.AddMinutes(i + 1),
                Name = "BillingAborted",
                SeverityNumber = 17,
                Body = "CancellationToken triggered"
            });
        }

        await _mediator.Store(items, CancellationToken.None);

        var digest = await _mediator.GetDailyDigest(dayStart, dayEnd, 3000, null, null, CancellationToken.None, includeDetails: true);

        Assert.Equal(2, digest.TotalApplications);
        Assert.Equal(1, digest.AffectedApplications);
        Assert.Equal(20, digest.TotalErrors);
        Assert.Equal(1, digest.TotalErrorGroups);
        Assert.Equal(["Billing.Api"], digest.HealthyApplications);

        var ordersApp = Assert.Single(digest.Applications);
        Assert.Equal("Orders.Api", ordersApp.ServiceName);
        Assert.Equal(20, ordersApp.TotalErrors);
        var group = Assert.Single(ordersApp.Errors);
        Assert.Equal("CancellationToken errors", group.Title);
        Assert.Equal("Mixed", group.SourceKind);
        Assert.Equal(20, group.Count);
    }

    [Fact]
    public async Task DailyDigestRejectsNegativeCancellationTokenErrorThreshold()
    {
        var dayStart = new DateTimeOffset(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);
        var dayEnd = dayStart.AddDays(1).AddTicks(-1);

        var result = await _mediator.Send(
            new GetDailyDigestRequest(dayStart, dayEnd, CancellationTokenErrorThreshold: -1),
            CancellationToken.None);

        Assert.True(result.HasError);
        Assert.Contains(result.BrokenRules, rule => rule.PropertyName == nameof(GetDailyDigestRequest.CancellationTokenErrorThreshold));
    }
}
