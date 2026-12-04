using System.Net;
using System.Text.Json;
using BlazorTelemetry.AspNetCore;
using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Validators;
using BlazorTelemetry.Sqlite;
using ChannelMediator;
using ChannelMediator.InMemory;
using FluentValidation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlazorTelemetry.Tests;

public sealed class BrevoNotificationDeliveryTests
{
    [Theory]
    [InlineData(200)]
    [InlineData(201)]
    [InlineData(204)]
    public async Task SuccessfulBrevoResponseSendsPlainTextAndPersistsDelivery(int statusCode)
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("email");

        fixture.Transport.Respond = async (message, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("https://api.brevo.com/v3/smtp/email", message.RequestUri?.AbsoluteUri);
            Assert.Equal("unit-test-brevo-key", message.Headers.GetValues("api-key").Single());
            Assert.NotNull(message.Content);

            using var body = JsonDocument.Parse(await message.Content.ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;
            Assert.Equal("alerts@example.test", root.GetProperty("sender").GetProperty("email").GetString());
            Assert.Equal("BlazorTelemetry tests", root.GetProperty("sender").GetProperty("name").GetString());
            Assert.Equal(2, root.GetProperty("to").GetArrayLength());
            Assert.Equal("first@example.test", root.GetProperty("to")[0].GetProperty("email").GetString());
            Assert.Equal("second@example.test", root.GetProperty("to")[1].GetProperty("email").GetString());
            Assert.Equal("BlazorTelemetry · alert", root.GetProperty("subject").GetString());
            Assert.Equal(delivery.PayloadJson, root.GetProperty("textContent").GetString());
            Assert.False(root.TryGetProperty("htmlContent", out _));
            return new HttpResponseMessage((HttpStatusCode)statusCode);
        };

        await fixture.Dispatch();

        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("sent", persisted.Status);
        Assert.NotNull(persisted.SentUtc);
        Assert.Equal(0, persisted.Attempts);
        Assert.Null(persisted.LastError);
        Assert.Equal([BrevoEmail.HTTP_CLIENT_NAME], fixture.Http.ClientNames);
        Assert.False(fixture.Http.Client.DefaultRequestHeaders.Contains("api-key"));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task MissingBrevoConfigurationThrowsAndMakesNoHttpCalls(bool missingKey, bool missingFrom, bool missingRecipients)
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("email");

        if (missingKey)
        {
            fixture.Options.Brevo.ApiKey = null;
        }
        if (missingFrom)
        {
            fixture.Options.Brevo.From = null;
        }
        if (missingRecipients)
        {
            fixture.Options.Brevo.Recipients = [];
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            BrevoEmail.Send(fixture.Http, fixture.Options.Brevo, "Subject", "Body", CancellationToken.None));
        Assert.Equal(0, fixture.Transport.Calls);

        await fixture.Dispatch();
        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("pending", persisted.Status);
        Assert.Null(persisted.SentUtc);
        Assert.Equal(1, persisted.Attempts);
        Assert.Equal("Brevo email configuration is incomplete.", persisted.LastError);
        Assert.Equal(0, fixture.Transport.Calls);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(400)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task NonSuccessBrevoResponseThrowsHttpRequestExceptionAndRecordsFailure(int statusCode)
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("email");
        fixture.Transport.Respond = (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode));

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            BrevoEmail.Send(fixture.Http, fixture.Options.Brevo, "Subject", "Body", CancellationToken.None));

        await fixture.Dispatch();

        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("pending", persisted.Status);
        Assert.Null(persisted.SentUtc);
        Assert.Equal(1, persisted.Attempts);
        Assert.NotNull(persisted.LastError);
        Assert.Equal(2, fixture.Transport.Calls);
    }

    [Fact]
    public async Task HttpTimeoutRecordsFailureWithoutCancellingWorker()
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("email");
        fixture.Transport.Respond = (_, _) => Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated HTTP timeout."));

        await fixture.Dispatch();

        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("pending", persisted.Status);
        Assert.Null(persisted.SentUtc);
        Assert.Equal(1, persisted.Attempts);
        Assert.Equal("Simulated HTTP timeout.", persisted.LastError);
    }

    [Fact]
    public async Task CancellationDuringBrevoRequestPropagatesAndPreservesPendingDelivery()
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("email");
        using var cancellation = new CancellationTokenSource();

        fixture.Transport.Respond = (_, token) =>
        {
            Assert.True(token.CanBeCanceled);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Dispatch(cancellation.Token));

        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("pending", persisted.Status);
        Assert.Null(persisted.SentUtc);
        Assert.Equal(0, persisted.Attempts);
        Assert.Null(persisted.LastError);
        Assert.Equal(1, fixture.Transport.Calls);
    }

    [Fact]
    public async Task WebhookDeliveryNeverReceivesBrevoApiKeyHeader()
    {
        await using var fixture = new Fixture();
        await fixture.Initialize();
        var delivery = await fixture.Enqueue("webhook");

        fixture.Transport.Respond = async (message, cancellationToken) =>
        {
            Assert.Equal("https://example.test/hook", message.RequestUri?.AbsoluteUri);
            Assert.False(message.Headers.Contains("api-key"));
            Assert.NotNull(message.Content);
            var body = await message.Content.ReadAsStringAsync(cancellationToken);
            Assert.Equal(delivery.PayloadJson, body);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        };

        await fixture.Dispatch();

        var persisted = await fixture.ReadDelivery(delivery.Id);
        Assert.Equal("sent", persisted.Status);
        Assert.NotNull(persisted.SentUtc);
        Assert.Equal([nameof(NotificationDeliveryService)], fixture.Http.ClientNames);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-brevo-{Guid.NewGuid():N}.db");
        private readonly DbContextOptions<TelemetryDbContext> _dbOptions;
        private ServiceProvider _serviceProvider = null!;

        public Fixture()
        {
            _dbOptions = new DbContextOptionsBuilder<TelemetryDbContext>().UseSqlite($"Data Source={_databasePath}").Options;
            Options = new BlazorTelemetryOptions
            {
                Webhook = new WebhookOptions { Url = "https://example.test/hook" },
                Brevo = new BrevoOptions
                {
                    ApiKey = "unit-test-brevo-key",
                    From = "alerts@example.test",
                    FromName = "BlazorTelemetry tests",
                    Recipients = ["first@example.test", "second@example.test"]
                }
            };
            Http = new Clients(Transport);
        }

        public BlazorTelemetryOptions Options { get; }
        public Transport Transport { get; } = new();
        public Clients Http { get; }

        public async Task Initialize()
        {
            await using var context = new TelemetryDbContext(_dbOptions);
            await context.Database.EnsureCreatedAsync();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<IDbContextFactory<TelemetryDbContext>>(new TestDbContextFactory(_dbOptions));
            services.AddSingleton(Options);
            services.AddChannelMediator(configuration => configuration.UseChannelMediatorInMemory(), typeof(BlazorTelemetryServiceCollectionExtensions).Assembly);
            services.AddValidatorsFromAssemblyContaining<AlertRuleValidator>();
            _serviceProvider = services.BuildServiceProvider();
        }

        public async Task<NotificationDelivery> Enqueue(string channel)
        {
            await using var context = new TelemetryDbContext(_dbOptions);
            var rule = new AlertRule
            {
                Name = "Test alert rule",
                ServiceName = "api",
                Type = AlertRuleType.ErrorLogs,
                Threshold = 5,
                WindowMinutes = 5,
                NotifyEmail = channel == "email",
                NotifyWebhook = channel == "webhook"
            };
            context.AlertRules.Add(rule);
            await context.SaveChangesAsync();

            var incident = new Incident
            {
                AlertRuleId = rule.Id,
                RuleName = rule.Name,
                ServiceName = "api",
                Severity = "warning",
                State = IncidentState.Firing,
                ObservedValue = 10,
                Threshold = 5,
                StartedUtc = DateTimeOffset.UtcNow,
                LastEvaluatedUtc = DateTimeOffset.UtcNow
            };
            context.Incidents.Add(incident);
            await context.SaveChangesAsync();

            var delivery = new NotificationDelivery
            {
                IncidentId = incident.Id,
                Channel = channel,
                EventKey = $"incident:{incident.Id}:firing:{channel}",
                PayloadJson = "{\"rule\":\"Test alert rule\",\"state\":\"firing\"}",
                NextAttemptUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            context.NotificationDeliveries.Add(delivery);
            await context.SaveChangesAsync();
            return delivery;
        }

        public async Task<NotificationDelivery> ReadDelivery(long id)
        {
            await using var context = new TelemetryDbContext(_dbOptions);
            return await context.NotificationDeliveries.AsNoTracking().SingleAsync(item => item.Id == id);
        }

        public Task Dispatch(CancellationToken cancellationToken = default)
        {
            var service = new NotificationDeliveryService(
                _serviceProvider.GetRequiredService<IServiceScopeFactory>(),
                Http,
                Options,
                NullLogger<NotificationDeliveryService>.Instance);
            return service.DispatchPending(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            Http.Client.Dispose();
            if (_serviceProvider is not null)
            {
                await _serviceProvider.DisposeAsync();
            }
            SqliteConnection.ClearAllPools();
            if (File.Exists(_databasePath))
            {
                File.Delete(_databasePath);
            }
        }
    }

    private sealed class Clients(Transport transport) : IHttpClientFactory
    {
        public HttpClient Client { get; } = new(transport)
        {
            BaseAddress = new Uri("https://api.brevo.com/v3/")
        };

        public List<string> ClientNames { get; } = [];

        public HttpClient CreateClient(string name)
        {
            ClientNames.Add(name);
            return Client;
        }
    }

    private sealed class Transport : HttpMessageHandler
    {
        public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Respond(request, cancellationToken);
        }
    }
}
