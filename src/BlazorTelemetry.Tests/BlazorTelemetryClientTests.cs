using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using BlazorTelemetry.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Trace;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;

namespace BlazorTelemetry.Tests;

public sealed class BlazorTelemetryClientTests
{
    [Fact]
    public void AddBlazorTelemetryRegistersPreconfiguredClientOptions()
    {
        var services = new ServiceCollection();

        services.AddBlazorTelemetry(options =>
        {
            options.ServiceName = "orders-api";
            options.ServiceVersion = "2.3.4";
            options.DeploymentEnvironment = "test";
            options.Endpoint = new Uri("https://telemetry.example.com");
            options.Headers = "X-BlazorTelemetry-Key=test-key";
            options.Protocol = OtlpExportProtocol.HttpProtobuf;
            options.AddSource("Orders.Activities");
            options.AddMeter("Orders.Metrics");
            options.AddResourceAttribute("service.namespace", "commerce");
            options.ExcludePath("internal/status");
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<BlazorTelemetryClientOptions>();

        Assert.Equal("orders-api", options.ServiceName);
        Assert.Equal("2.3.4", options.ServiceVersion);
        Assert.Equal("test", options.DeploymentEnvironment);
        Assert.Equal(new Uri("https://telemetry.example.com"), options.Endpoint);
        Assert.Equal("X-BlazorTelemetry-Key=test-key", options.Headers);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, options.Protocol);
        Assert.Contains("Orders.Activities", options.Sources);
        Assert.Contains("Orders.Metrics", options.Meters);
        Assert.Contains(options.ResourceAttributes, attribute => attribute.Key == "service.namespace" && Equals(attribute.Value, "commerce"));
        Assert.Contains("/internal/status", options.ExcludedPathPrefixes);
    }

    [Fact]
    public void AddBlazorTelemetryEnablesAllSignalsAndGrpcByDefault()
    {
        var services = new ServiceCollection();

        services.AddBlazorTelemetry(options => options.ServiceName = "default-service");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<BlazorTelemetryClientOptions>();

        Assert.True(options.LogsEnabled);
        Assert.True(options.TracesEnabled);
        Assert.True(options.MetricsEnabled);
        Assert.True(options.AspNetCoreInstrumentationEnabled);
        Assert.True(options.EntityFrameworkCoreInstrumentationEnabled);
        Assert.True(options.EntityFrameworkMetricsEnabled);
        Assert.True(options.HttpClientInstrumentationEnabled);
        Assert.False(options.RuntimeInstrumentationEnabled);
        Assert.False(options.CaptureDatabaseStatements);
        Assert.True(options.CaptureClientAddress);
        Assert.True(options.CaptureNetworkAddresses);
        Assert.True(options.CaptureHttpHeaders);
        Assert.True(options.CaptureHttpBodySizes);
        Assert.Contains("Microsoft.AspNetCore.Components", options.Sources);
        Assert.Contains("Microsoft.AspNetCore.Components.Server.Circuits", options.Sources);
        Assert.Contains("Microsoft.AspNetCore.Components", options.Meters);
        Assert.Contains("Microsoft.AspNetCore.Components.Lifecycle", options.Meters);
        Assert.Contains("Microsoft.AspNetCore.Components.Server.Circuits", options.Meters);
        Assert.Contains("Accept-Language", options.RequestHeaders);
        Assert.DoesNotContain("Authorization", options.RequestHeaders);
        Assert.DoesNotContain("Cookie", options.RequestHeaders);
        Assert.DoesNotContain("Set-Cookie", options.ResponseHeaders);
        Assert.Equal(OtlpExportProtocol.Grpc, options.Protocol);
        Assert.Equal(512, options.MaximumExportQueueSize);
        Assert.Equal(128, options.MaximumExportBatchSize);
    }

    [Fact]
    public void AddBlazorTelemetryDropsUnusedHighVolumeMetrics()
    {
        var exportedMetrics = new List<string>();
        var services = new ServiceCollection();

        services.AddBlazorTelemetry(options =>
        {
            options.ServiceName = "metric-filter-service";
            options.ProcessInstrumentationEnabled = false;
            options.ConfigureMetrics = metrics => metrics.AddReader(
                new OpenTelemetry.Metrics.PeriodicExportingMetricReader(new CollectingMetricExporter(exportedMetrics)));
        });

        using var provider = services.BuildServiceProvider();
        var meterProvider = provider.GetRequiredService<OpenTelemetry.Metrics.MeterProvider>();

        using var dnsMeter = new Meter("System.Net.NameResolution");
        dnsMeter.CreateHistogram<double>("dns.lookup.duration").Record(12.5);

        using var httpMeter = new Meter("System.Net.Http");
        httpMeter.CreateHistogram<double>("http.client.request.duration").Record(45.0);

        using var hostingMeter = new Meter("Microsoft.AspNetCore.Hosting");
        hostingMeter.CreateUpDownCounter<long>("http.server.active_requests").Add(1);
        hostingMeter.CreateHistogram<double>("http.server.request.duration").Record(15.0);

        using var routingMeter = new Meter("Microsoft.AspNetCore.Routing");
        routingMeter.CreateCounter<long>("aspnetcore.routing.match_attempts").Add(1);

        using var blazorMeter = new Meter("Microsoft.AspNetCore.Components.Lifecycle");
        blazorMeter.CreateHistogram<long>("aspnetcore.components.render_diff.size").Record(128);
        blazorMeter.CreateHistogram<double>("aspnetcore.components.update_parameters.duration").Record(2.0);
        blazorMeter.CreateHistogram<double>("aspnetcore.components.render_diff.duration").Record(1.5);

        meterProvider.ForceFlush();

        Assert.DoesNotContain("dns.lookup.duration", exportedMetrics);
        Assert.DoesNotContain("http.server.request.duration", exportedMetrics);
        Assert.DoesNotContain("aspnetcore.routing.match_attempts", exportedMetrics);
        Assert.DoesNotContain("aspnetcore.components.render_diff.size", exportedMetrics);
        Assert.DoesNotContain("aspnetcore.components.update_parameters.duration", exportedMetrics);

        Assert.Contains("http.client.request.duration", exportedMetrics);
        Assert.Contains("http.server.active_requests", exportedMetrics);
        Assert.Contains("aspnetcore.components.render_diff.duration", exportedMetrics);
    }

    private sealed class CollectingMetricExporter(List<string> names) : OpenTelemetry.BaseExporter<OpenTelemetry.Metrics.Metric>
    {
        public override OpenTelemetry.ExportResult Export(in OpenTelemetry.Batch<OpenTelemetry.Metrics.Metric> batch)
        {
            foreach (var metric in batch)
            {
                names.Add(metric.Name);
            }

            return OpenTelemetry.ExportResult.Success;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntityFrameworkInstrumentationTracesRealSqliteCommands(bool captureSql)
    {
        const string statement = "SELECT {0} /* stable instrumentation test */";
        const string parameterValue = "private parameter value";
        using var root = new Activity("sqlite-test").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var processor = new CommandActivityProcessor(root.TraceId);
        using var tracer = Sdk.CreateTracerProviderBuilder()
            .AddBlazorTelemetryEntityFrameworkInstrumentation(options => options.CaptureDatabaseStatements = captureSql)
            .AddProcessor(processor)
            .Build();
        using var metrics = new EntityFrameworkTelemetryEnricher();
        await metrics.StartAsync(CancellationToken.None);
        var completed = 0L;
        var failed = 0L;
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == EntityFrameworkTelemetryEnricher.METER_NAME)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (Activity.Current?.TraceId != root.TraceId)
            {
                return;
            }

            if (instrument.Name == EntityFrameworkTelemetryEnricher.COMMANDS_METRIC_NAME)
            {
                completed += value;
            }
            if (instrument.Name == EntityFrameworkTelemetryEnricher.FAILURES_METRIC_NAME)
            {
                failed += value;
            }
        });
        meterListener.Start();

        await using var db = new DbContext(new DbContextOptionsBuilder()
            .UseSqlite("Data Source=:memory:")
            .Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync(statement, parameterValue);
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("SELECT * FROM missing_table"));
        await metrics.StopAsync(CancellationToken.None);

        Assert.Equal(2, processor.Commands.Count);
        Assert.Equal(2, completed);
        Assert.Equal(1, failed);
        foreach (var command in processor.Commands)
        {
            Assert.Equal(root.SpanId, command.ParentSpanId);
            Assert.Equal(ActivityKind.Client, command.Kind);
            Assert.Equal("sqlite", command.GetTagItem("db.system.name"));
            Assert.Equal("read", command.GetTagItem("db.operation.type"));
            Assert.DoesNotContain(command.TagObjects, tag => tag.Value?.ToString()?.Contains(parameterValue) == true);
            if (!captureSql)
            {
                Assert.Null(command.GetTagItem("db.query.text"));
            }
        }

        if (captureSql)
        {
            Assert.Contains("stable instrumentation test", Assert.IsType<string>(processor.Commands[0].GetTagItem("db.query.text")));
        }
        Assert.Equal(ActivityStatusCode.Error, processor.Commands[1].Status);
        Assert.NotNull(processor.Commands[1].GetTagItem("error.type"));
    }

    private sealed class CommandActivityProcessor(ActivityTraceId traceId) : BaseProcessor<Activity>
    {
        public List<Activity> Commands { get; } = [];

        public override void OnEnd(Activity data)
        {
            if (data.TraceId == traceId && data.Source.Name == EntityFrameworkTelemetryEnricher.ACTIVITY_SOURCE_NAME)
            {
                Commands.Add(data);
            }
        }
    }

    [Fact]
    public async Task EntityFrameworkTelemetryEnricherRecordsUsefulLowCardinalityMetrics()
    {
        var measurements = new List<(string Name, double Value, IReadOnlyDictionary<string, object?> Tags)>();
        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == EntityFrameworkTelemetryEnricher.METER_NAME)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            measurements.Add((instrument.Name, measurement, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value))));
        meterListener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            measurements.Add((instrument.Name, measurement, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value))));
        meterListener.Start();

        using var enricher = new EntityFrameworkTelemetryEnricher();
        await enricher.StartAsync(CancellationToken.None);
        using var source = new ActivitySource(EntityFrameworkTelemetryEnricher.ACTIVITY_SOURCE_NAME);
        using (var activity = source.StartActivity("SELECT", ActivityKind.Client))
        {
            Assert.NotNull(activity);
            activity.SetTag("db.system.name", "sqlite");
            activity.SetTag("db.operation.name", "SELECT");
            activity.SetTag("error.type", "Microsoft.Data.Sqlite.SqliteException");
            activity.SetStatus(ActivityStatusCode.Error);
        }

        await enricher.StopAsync(CancellationToken.None);

        Assert.Contains(measurements, measurement => measurement.Name == EntityFrameworkTelemetryEnricher.COMMANDS_METRIC_NAME && measurement.Value == 1);
        Assert.Contains(measurements, measurement => measurement.Name == EntityFrameworkTelemetryEnricher.FAILURES_METRIC_NAME && measurement.Value == 1);
        Assert.Contains(measurements, measurement => measurement.Name == EntityFrameworkTelemetryEnricher.ACTIVE_COMMANDS_METRIC_NAME && measurement.Value == 1);
        Assert.Contains(measurements, measurement => measurement.Name == EntityFrameworkTelemetryEnricher.ACTIVE_COMMANDS_METRIC_NAME && measurement.Value == -1);
        Assert.Contains(measurements, measurement => measurement.Name == EntityFrameworkTelemetryEnricher.DURATION_METRIC_NAME && measurement.Value >= 0);
        Assert.Contains(measurements, measurement => measurement.Tags.TryGetValue("db.system.name", out var value) && Equals(value, "sqlite"));
        Assert.Contains(measurements, measurement => measurement.Tags.TryGetValue("db.operation.name", out var value) && Equals(value, "SELECT"));
        Assert.Contains(measurements, measurement => measurement.Tags.TryGetValue("db.operation.type", out var value) && Equals(value, "read"));
    }

    [Theory]
    [InlineData("SELECT Id FROM Products", "read")]
    [InlineData("INSERT INTO Products (Name) VALUES ('test')", "insert")]
    [InlineData("UPDATE Products SET Name = 'test'", "update")]
    [InlineData("DELETE FROM Products", "delete")]
    public void EntityFrameworkTelemetryEnricherClassifiesDatabaseOperations(string commandText, string expectedOperation)
    {
        using var activity = new Activity("database-command").Start();
        using var command = new SqliteCommand(commandText);

        EntityFrameworkTelemetryEnricher.Enrich(activity, command);

        Assert.Equal(expectedOperation, activity.GetTagItem("db.operation.type"));
        Assert.Equal("text", activity.GetTagItem("db.command.type"));
    }

    [Fact]
    public void HttpTelemetryEnricherCapturesClientNetworkAndSafeRequestMetadata()
    {
        var options = new BlazorTelemetryClientOptions();
        var context = new DefaultHttpContext();
        context.TraceIdentifier = "request-42";
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.2");
        context.Connection.RemotePort = 55000;
        context.Connection.LocalIpAddress = IPAddress.Parse("10.0.0.5");
        context.Connection.LocalPort = 8080;
        context.Request.ContentLength = 123;
        context.Request.Headers.AcceptLanguage = "fr-FR";
        context.Request.Headers.Authorization = "Bearer secret";
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        context.Response.ContentLength = 456;
        context.Response.Headers.ContentType = "application/json";
        using var activity = new Activity("test-request").Start();

        HttpTelemetryEnricher.EnrichRequest(activity, context.Request, options);
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        context.Connection.RemotePort = 54321;
        HttpTelemetryEnricher.EnrichResponse(activity, context.Response, options);

        var tags = activity.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value);
        Assert.Equal("203.0.113.10", tags["client.address"]);
        Assert.Equal(54321, tags["client.port"]);
        Assert.Equal("10.0.0.2", tags["network.peer.address"]);
        Assert.Equal("10.0.0.5", tags["network.local.address"]);
        Assert.Equal("request-42", tags["http.request.id"]);
        Assert.Equal(123L, tags["http.request.body.size"]);
        Assert.Equal(456L, tags["http.response.body.size"]);
        Assert.Equal("fr-FR", tags["http.request.header.accept-language"]);
        Assert.Equal("application/json", tags["http.response.header.content-type"]);
        Assert.Equal(true, tags["http.request.forwarded"]);
        Assert.DoesNotContain("http.request.header.authorization", tags.Keys);
        Assert.DoesNotContain("http.request.header.x-forwarded-for", tags.Keys);
    }

    [Fact]
    public void HttpTelemetryEnricherUsesOriginalClientFromMultipleForwardedHeaderLines()
    {
        var _options = new BlazorTelemetryClientOptions { CaptureHttpHeaders = false };
        var _context = new DefaultHttpContext();
        _context.Connection.RemoteIpAddress = IPAddress.Parse("172.25.0.1");
        _context.Connection.RemotePort = 55000;
        _context.Request.Headers["X-Forwarded-For"] = new[] { "203.0.113.10, 10.0.0.2", "10.0.0.3" };
        using var _activity = new Activity("forwarded-request").Start();

        HttpTelemetryEnricher.EnrichRequest(_activity, _context.Request, _options);
        HttpTelemetryEnricher.EnrichResponse(_activity, _context.Response, _options);

        Assert.Equal("203.0.113.10", _activity.GetTagItem("client.address"));
        Assert.Null(_activity.GetTagItem("client.port"));
        Assert.Equal("172.25.0.1", _activity.GetTagItem("network.peer.address"));
        Assert.Equal(55000, _activity.GetTagItem("network.peer.port"));
        Assert.Equal(IPAddress.Parse("172.25.0.1"), _context.Connection.RemoteIpAddress);
        Assert.Null(_activity.GetTagItem("http.request.header.x-forwarded-for"));
    }

    [Theory]
    [InlineData("203.0.113.10", "203.0.113.10", null)]
    [InlineData(" 203.0.113.10 , 10.0.0.2 ", "203.0.113.10", null)]
    [InlineData("203.0.113.10:54321, 10.0.0.2", "203.0.113.10", 54321)]
    [InlineData("2001:db8::10, 10.0.0.2", "2001:db8::10", null)]
    [InlineData("[2001:db8::10]:54321", "2001:db8::10", 54321)]
    [InlineData(null, "172.25.0.1", 55000)]
    [InlineData("", "172.25.0.1", 55000)]
    [InlineData("unknown, 10.0.0.2", "172.25.0.1", 55000)]
    [InlineData(", 10.0.0.2", "172.25.0.1", 55000)]
    [InlineData("203.0.113.10:99999", "172.25.0.1", 55000)]
    public void HttpTelemetryEnricherResolvesForwardedClientAddress(string? _header, string _expectedAddress, int? _expectedPort)
    {
        var _context = new DefaultHttpContext();
        _context.Connection.RemoteIpAddress = IPAddress.Parse("172.25.0.1");
        _context.Connection.RemotePort = 55000;
        _context.Request.Headers["X-Forwarded-For"] = _header;
        using var _activity = new Activity("forwarded-request").Start();
        _activity.SetTag("client.port", 55000);

        HttpTelemetryEnricher.EnrichResponse(_activity, _context.Response, new BlazorTelemetryClientOptions());

        Assert.Equal(_expectedAddress, _activity.GetTagItem("client.address"));
        Assert.Equal(_expectedPort, _activity.GetTagItem("client.port"));
    }

    [Fact]
    public async Task HttpTelemetryEnricherUsesConnectionAfterForwardedHeadersAreConsumed()
    {
        var _options = new BlazorTelemetryClientOptions();
        var _context = new DefaultHttpContext();
        _context.Connection.RemoteIpAddress = IPAddress.Parse("172.25.0.1");
        _context.Connection.RemotePort = 55000;
        _context.Request.Headers["X-Forwarded-For"] = "203.0.113.10:54321";
        using var _activity = new Activity("forwarded-request").Start();
        HttpTelemetryEnricher.EnrichRequest(_activity, _context.Request, _options);
        var _forwardedOptions = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
        _forwardedOptions.KnownProxies.Add(_context.Connection.RemoteIpAddress);
        var _middleware = new ForwardedHeadersMiddleware(
            _ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(_forwardedOptions));

        await _middleware.Invoke(_context);
        HttpTelemetryEnricher.EnrichResponse(_activity, _context.Response, _options);

        Assert.False(_context.Request.Headers.ContainsKey("X-Forwarded-For"));
        Assert.Equal("203.0.113.10", _activity.GetTagItem("client.address"));
        Assert.Equal(54321, _activity.GetTagItem("client.port"));
        Assert.Equal("172.25.0.1", _activity.GetTagItem("network.peer.address"));
    }

    [Fact]
    public void HttpTelemetryEnricherRespectsDisabledClientAddressCaptureWithForwardedHeaders()
    {
        var _options = new BlazorTelemetryClientOptions { CaptureClientAddress = false };
        var _context = new DefaultHttpContext();
        _context.Connection.RemoteIpAddress = IPAddress.Parse("172.25.0.1");
        _context.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        using var _activity = new Activity("forwarded-request").Start();

        HttpTelemetryEnricher.EnrichRequest(_activity, _context.Request, _options);
        HttpTelemetryEnricher.EnrichResponse(_activity, _context.Response, _options);

        Assert.Null(_activity.GetTagItem("client.address"));
        Assert.Null(_activity.GetTagItem("client.port"));
        Assert.Equal("172.25.0.1", _activity.GetTagItem("network.peer.address"));
    }

    [Fact]
    public void AddBlazorTelemetryRejectsMissingEndpoint()
    {
        var services = new ServiceCollection();

        var exception = Assert.Throws<InvalidOperationException>(() => services.AddBlazorTelemetry(options =>
        {
            options.ServiceName = "orders-api";
            options.Endpoint = null;
        }));

        Assert.Equal("BlazorTelemetry requires an absolute OTLP endpoint.", exception.Message);
    }
}
