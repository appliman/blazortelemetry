using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Configuration;
using Microsoft.AspNetCore.DataProtection;

namespace BlazorTelemetry.Tests;

public sealed class TelemetryOptionsOverrideStoreTests
{
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    [Fact]
    public async Task SavesAllowedOverridesAndPreservesExcludedSettings()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = $"Data Source={Path.Combine(directory, "telemetry.db")}";
            var store = new TelemetryOptionsOverrideStore(connectionString, _protection);
            var source = new BlazorTelemetryOptions
            {
                ConnectionString = connectionString,
                ReaderPolicy = "ReaderOnly",
                AdministratorPolicy = "AdminsOnly",
                IngestionKeys = new Dictionary<string, string> { ["external"] = "key" },
                Brevo = new BrevoOptions { ApiKey = "configured-api-key" },
                Ntfy = new NtfyOptions { AccessToken = "configured-token" }
            };
            var values = TelemetryOptionsOverrides.From(source);
            values.RawRetentionDays = 5;
            values.QueueCapacity = 24;
            values.RequireIngestionKey = true;
            values.SensitiveAttributePatterns = ["secret", "private"];

            await store.Save(values, "new-webhook-token", false, null, false, null, true, CancellationToken.None);

            var savedText = await File.ReadAllTextAsync(Path.Combine(directory, "blazor-telemetry-options.json"));
            Assert.DoesNotContain(nameof(BlazorTelemetryOptions.ConnectionString), savedText);
            Assert.DoesNotContain(nameof(BlazorTelemetryOptions.ReaderPolicy), savedText);
            Assert.DoesNotContain(nameof(BlazorTelemetryOptions.AdministratorPolicy), savedText);
            Assert.DoesNotContain(nameof(BlazorTelemetryOptions.IngestionKeys), savedText);
            Assert.DoesNotContain("new-webhook-token", savedText);
            Assert.Contains("protected:v1:", savedText);

            var editable = Assert.IsType<TelemetryOptionsOverrides>(store.GetForEditing());
            Assert.Equal(5, editable.RawRetentionDays);
            Assert.Null(editable.Webhook.BearerToken);
            Assert.Null(editable.Brevo.ApiKey);
            editable.MetricRetentionDays = 7;
            await store.Save(editable, null, false, null, false, null, false, CancellationToken.None);

            var restartedStore = new TelemetryOptionsOverrideStore(connectionString, _protection);
            restartedStore.Apply(source);
            Assert.Equal(5, source.RawRetentionDays);
            Assert.Equal(7, source.MetricRetentionDays);
            Assert.Equal(24, source.QueueCapacity);
            Assert.True(source.RequireIngestionKey);
            Assert.Equal(["secret", "private"], source.SensitiveAttributePatterns);
            Assert.Equal("new-webhook-token", source.Webhook.BearerToken);
            Assert.Equal("configured-api-key", source.Brevo.ApiKey);
            Assert.Equal(string.Empty, source.Ntfy.AccessToken);
            Assert.Equal(connectionString, source.ConnectionString);
            Assert.Equal("ReaderOnly", source.ReaderPolicy);
            Assert.Equal("AdminsOnly", source.AdministratorPolicy);
            Assert.Equal("key", source.IngestionKeys["external"]);

            restartedStore.Reset();
            Assert.False(restartedStore.HasOverrides);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MigratesPlaintextSecretsAndDoesNotExposeThemWhenEditing()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "blazor-telemetry-options.json");
            var values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
            values.Webhook.BearerToken = "legacy-webhook-secret";
            values.Brevo.ApiKey = "legacy-brevo-secret";
            values.Ntfy.AccessToken = "legacy-ntfy-secret";
            await File.WriteAllTextAsync(path, System.Text.Json.JsonSerializer.Serialize(values));

            var connectionString = $"Data Source={Path.Combine(directory, "telemetry.db")}";
            var store = new TelemetryOptionsOverrideStore(connectionString, _protection);
            var text = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("legacy-webhook-secret", text);
            Assert.DoesNotContain("legacy-brevo-secret", text);
            Assert.DoesNotContain("legacy-ntfy-secret", text);

            var options = new BlazorTelemetryOptions();
            store.Apply(options);
            Assert.Equal("legacy-webhook-secret", options.Webhook.BearerToken);
            Assert.Equal("legacy-brevo-secret", options.Brevo.ApiKey);
            Assert.Equal("legacy-ntfy-secret", options.Ntfy.AccessToken);
            var editable = Assert.IsType<TelemetryOptionsOverrides>(store.GetForEditing());
            Assert.Null(editable.Webhook.BearerToken);
            Assert.Null(editable.Brevo.ApiKey);
            Assert.Null(editable.Ntfy.AccessToken);

            Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
                new TelemetryOptionsOverrideStore(connectionString, new EphemeralDataProtectionProvider()));
            Assert.Equal(text, await File.ReadAllTextAsync(path));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task RejectsInvalidValuesWithoutCreatingAnOverrideFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = new TelemetryOptionsOverrideStore($"Data Source={Path.Combine(directory, "telemetry.db")}", _protection);
            var values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
            values.RawRetentionDays = 0;

            await Assert.ThrowsAsync<ArgumentException>(() => store.Save(values, null, false, null, false, null, false, CancellationToken.None));
            Assert.False(store.HasOverrides);

            values.RawRetentionDays = 8;
            await Assert.ThrowsAsync<ArgumentException>(() => store.Save(values, null, false, null, false, null, false, CancellationToken.None));
            Assert.False(store.HasOverrides);

            values.RawRetentionDays = 7;
            values.MetricRetentionDays = 8;
            await Assert.ThrowsAsync<ArgumentException>(() => store.Save(values, null, false, null, false, null, false, CancellationToken.None));
            Assert.False(store.HasOverrides);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("javascript:alert(1)")]
    [InlineData("&lt;script&gt;alert(1)&lt;/script&gt;")]
    public void RejectsMarkupAndScriptInBrevoTextFields(string dangerousValue)
    {
        var values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        values.Brevo.FromName = dangerousValue;
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

        values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        values.Brevo.From = dangerousValue;
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

        values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        values.Brevo.Recipients = [dangerousValue];
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));
    }

    [Fact]
    public void RejectsInvalidBrevoEmailAddressesAndApiKeys()
    {
        var values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        values.Brevo.From = "not-an-email";
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

        values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        values.Brevo.Recipients = ["bad@"];
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

        values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
        Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values, "key with spaces", clearBrevoApiKey: false));
        Assert.Empty(TelemetryOptionsOverrideStore.Validate(values, "key with spaces", clearBrevoApiKey: true));
    }

    [Fact]
    public async Task LoadsLegacyOverrideFileContainingSmtpWithoutBrevo()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "blazor-telemetry-options.json");
            await File.WriteAllTextAsync(path, """
            {
              "rawRetentionDays": 10,
              "metricRetentionDays": 30,
              "maximumDatabaseBytes": 1073741824,
              "queueCapacity": 16,
              "ingestionAcknowledgementTimeoutSeconds": 30,
              "maximumRequestBytes": 8388608,
              "maximumAttributes": 128,
              "maximumQueryRows": 500,
              "maximumDashboardMetricRows": 5000,
              "dashboardRefreshIntervalSeconds": 5,
              "dbContextPoolSize": 16,
              "evaluationIntervalSeconds": 30,
              "requireIngestionKey": true,
              "sensitiveAttributePatterns": [],
              "webhook": {},
              "smtp": { "host": "smtp.example.test", "port": 587, "useTls": true, "from": "old@example.test", "recipients": ["r@example.test"] },
              "ntfy": { "serverUrl": "https://ntfy.sh" }
            }
            """);

            var connectionString = $"Data Source={Path.Combine(directory, "telemetry.db")}";
            var store = new TelemetryOptionsOverrideStore(connectionString, _protection);
            var options = new BlazorTelemetryOptions();
            store.Apply(options);

            Assert.Equal(7, options.RawRetentionDays);
            Assert.Equal(7, options.MetricRetentionDays);
            Assert.NotNull(options.DailyDigestEmail);
            Assert.False(options.DailyDigestEmail.Enabled);
            Assert.Equal("08:00", options.DailyDigestEmail.SendTime);
            Assert.NotNull(options.Brevo);
            Assert.Equal("BlazorTelemetry", options.Brevo.FromName);
            Assert.Empty(options.Brevo.Recipients);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SavesAndValidatesDailyDigestEmailOverrides()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"blazor-telemetry-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = $"Data Source={Path.Combine(directory, "telemetry.db")}";
            var store = new TelemetryOptionsOverrideStore(connectionString, _protection);
            var values = TelemetryOptionsOverrides.From(new BlazorTelemetryOptions());
            values.DailyDigestEmail.Enabled = true;
            values.DailyDigestEmail.SendTime = "07:30";
            values.DailyDigestEmail.RecipientEmail = "ops@example.test";
            values.DailyDigestEmail.SlowThresholdMs = 5000;
            values.DailyDigestEmail.CancellationTokenErrorThreshold = 35;

            await store.Save(values, null, false, null, false, null, false, CancellationToken.None);

            var options = new BlazorTelemetryOptions();
            new TelemetryOptionsOverrideStore(connectionString, _protection).Apply(options);
            Assert.True(options.DailyDigestEmail.Enabled);
            Assert.Equal("07:30", options.DailyDigestEmail.SendTime);
            Assert.Equal("ops@example.test", options.DailyDigestEmail.RecipientEmail);
            Assert.Equal(5000, options.DailyDigestEmail.SlowThresholdMs);
            Assert.Equal(35, options.DailyDigestEmail.CancellationTokenErrorThreshold);

            values.DailyDigestEmail.SendTime = "25:99";
            Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

            values.DailyDigestEmail.SendTime = "08:00";
            values.DailyDigestEmail.CancellationTokenErrorThreshold = -1;
            Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));

            values.DailyDigestEmail.CancellationTokenErrorThreshold = 20;
            values.DailyDigestEmail.RecipientEmail = null;
            Assert.NotEmpty(TelemetryOptionsOverrideStore.Validate(values));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
