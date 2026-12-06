using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlazorTelemetry.Core;
using Microsoft.Data.Sqlite;
using Microsoft.AspNetCore.DataProtection;

namespace BlazorTelemetry.Host.Configuration;

public sealed class TelemetryOptionsOverrideStore
{
    private static readonly JsonSerializerOptions JSON_OPTIONS = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _path;
    private readonly TelemetryOptionsOverrides? _startupOverrides;
    private readonly IDataProtector _protector;
    private const string PROTECTED_PREFIX = "protected:v1:";

    public TelemetryOptionsOverrideStore(string connectionString, IDataProtectionProvider protection)
    {
        _protector = protection.CreateProtector("BlazorTelemetry.OptionsSecrets.v1");
        var databasePath = Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource);
        _path = Path.Combine(Path.GetDirectoryName(databasePath)!, "blazor-telemetry-options.json");
        _startupOverrides = Read(out var plaintextSecrets);
        if (_startupOverrides is not null)
        {
            if (_startupOverrides.RawRetentionDays > BlazorTelemetryOptions.MAX_RETENTION_DAYS)
            {
                _startupOverrides.RawRetentionDays = BlazorTelemetryOptions.MAX_RETENTION_DAYS;
            }

            if (_startupOverrides.MetricRetentionDays > BlazorTelemetryOptions.MAX_RETENTION_DAYS)
            {
                _startupOverrides.MetricRetentionDays = BlazorTelemetryOptions.MAX_RETENTION_DAYS;
            }

            if (Validate(_startupOverrides).Count > 0)
            {
                throw new InvalidDataException("The saved telemetry options are invalid.");
            }
        }

        if (plaintextSecrets && _startupOverrides is not null)
        {
            var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var stream = CreateProtectedFile(temporaryPath))
                using (var writer = new StreamWriter(stream))
                {
                    writer.Write(SerializeProtected(_startupOverrides));
                }

                File.Move(temporaryPath, _path, true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public bool HasOverrides => File.Exists(_path);

    public TelemetryOptionsOverrides? GetForEditing()
    {
        var saved = Read();
        if (saved is null)
        {
            return null;
        }

        saved.Webhook.BearerToken = null;
        saved.Brevo.ApiKey = null;
        saved.Ntfy.AccessToken = null;
        saved.DailyDigestEmail ??= new DailyDigestEmailOptions();
        return saved;
    }

    public void Apply(BlazorTelemetryOptions options)
    {
        if (_startupOverrides is not { } saved)
        {
            return;
        }

        options.RawRetentionDays = Math.Clamp(saved.RawRetentionDays, 1, BlazorTelemetryOptions.MAX_RETENTION_DAYS);
        options.MetricRetentionDays = Math.Clamp(saved.MetricRetentionDays, 1, BlazorTelemetryOptions.MAX_RETENTION_DAYS);
        options.MaximumDatabaseBytes = saved.MaximumDatabaseBytes;
        options.QueueCapacity = saved.QueueCapacity;
        options.IngestionAcknowledgementTimeoutSeconds = saved.IngestionAcknowledgementTimeoutSeconds;
        options.MaximumRequestBytes = saved.MaximumRequestBytes;
        options.MaximumAttributes = saved.MaximumAttributes;
        options.MaximumQueryRows = saved.MaximumQueryRows;
        options.MaximumDashboardMetricRows = saved.MaximumDashboardMetricRows;
        options.DashboardRefreshIntervalSeconds = saved.DashboardRefreshIntervalSeconds;
        options.DbContextPoolSize = saved.DbContextPoolSize;
        options.EvaluationIntervalSeconds = saved.EvaluationIntervalSeconds;
        options.RequireIngestionKey = saved.RequireIngestionKey;
        options.SensitiveAttributePatterns = [.. saved.SensitiveAttributePatterns];
        options.Webhook = new WebhookOptions
        {
            Url = saved.Webhook.Url,
            BearerToken = saved.Webhook.BearerToken ?? options.Webhook.BearerToken
        };
        options.Brevo = new BrevoOptions
        {
            ApiKey = saved.Brevo.ApiKey ?? options.Brevo.ApiKey,
            From = saved.Brevo.From,
            FromName = saved.Brevo.FromName,
            Recipients = [.. saved.Brevo.Recipients]
        };
        options.Ntfy = new NtfyOptions
        {
            ServerUrl = saved.Ntfy.ServerUrl,
            Topic = saved.Ntfy.Topic,
            AccessToken = saved.Ntfy.AccessToken ?? options.Ntfy.AccessToken
        };
        var savedDigest = saved.DailyDigestEmail ?? new DailyDigestEmailOptions();
        options.DailyDigestEmail = new DailyDigestEmailOptions
        {
            Enabled = savedDigest.Enabled,
            SendTime = string.IsNullOrWhiteSpace(savedDigest.SendTime) ? "08:00" : savedDigest.SendTime.Trim(),
            RecipientEmail = string.IsNullOrWhiteSpace(savedDigest.RecipientEmail) ? null : savedDigest.RecipientEmail.Trim(),
            SlowThresholdMs = double.IsFinite(savedDigest.SlowThresholdMs) && savedDigest.SlowThresholdMs >= 0
                ? savedDigest.SlowThresholdMs
                : 10000,
            CancellationTokenErrorThreshold = savedDigest.CancellationTokenErrorThreshold >= 0
                ? savedDigest.CancellationTokenErrorThreshold
                : DailyDigestEmailOptions.DEFAULT_CANCELLATION_TOKEN_ERROR_THRESHOLD
        };
    }

    public async Task Save(
        TelemetryOptionsOverrides values,
        string? webhookToken,
        bool clearWebhookToken,
        string? brevoApiKey,
        bool clearBrevoApiKey,
        string? ntfyToken,
        bool clearNtfyToken,
        CancellationToken cancellationToken)
    {
        var errors = Validate(values, brevoApiKey, clearBrevoApiKey);
        if (errors.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", errors), nameof(values));
        }

        var previous = Read();
        var persisted = JsonSerializer.Deserialize<TelemetryOptionsOverrides>(
            JsonSerializer.Serialize(values, JSON_OPTIONS), JSON_OPTIONS)!;
        persisted.Webhook.BearerToken = SecretValue(webhookToken, clearWebhookToken, previous?.Webhook.BearerToken);
        persisted.Brevo.From = string.IsNullOrWhiteSpace(persisted.Brevo.From) ? null : persisted.Brevo.From.Trim();
        persisted.Brevo.FromName = persisted.Brevo.FromName.Trim();
        persisted.Brevo.Recipients = persisted.Brevo.Recipients
            .Where(recipient => !string.IsNullOrWhiteSpace(recipient))
            .Select(recipient => recipient.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        persisted.Brevo.ApiKey = SecretValue(brevoApiKey, clearBrevoApiKey, previous?.Brevo.ApiKey);
        persisted.Ntfy.AccessToken = SecretValue(ntfyToken, clearNtfyToken, previous?.Ntfy.AccessToken);
        persisted.DailyDigestEmail ??= new DailyDigestEmailOptions();
        persisted.DailyDigestEmail.SendTime = string.IsNullOrWhiteSpace(persisted.DailyDigestEmail.SendTime)
            ? "08:00"
            : persisted.DailyDigestEmail.SendTime.Trim();
        persisted.DailyDigestEmail.RecipientEmail = string.IsNullOrWhiteSpace(persisted.DailyDigestEmail.RecipientEmail)
            ? null
            : persisted.DailyDigestEmail.RecipientEmail.Trim();

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var stream = CreateProtectedFile(temporaryPath))
            await using (var writer = new StreamWriter(stream))
            {
                await writer.WriteAsync(SerializeProtected(persisted).AsMemory(), cancellationToken);
            }

            File.Move(temporaryPath, _path, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public void Reset()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    public static IReadOnlyList<string> Validate(
        TelemetryOptionsOverrides values,
        string? brevoApiKey = null,
        bool clearBrevoApiKey = false)
    {
        var errors = new List<string>();
        if (values.RawRetentionDays is <= 0 or > BlazorTelemetryOptions.MAX_RETENTION_DAYS
            || values.MetricRetentionDays is <= 0 or > BlazorTelemetryOptions.MAX_RETENTION_DAYS)
        {
            errors.Add($"Retention periods must be between 1 and {BlazorTelemetryOptions.MAX_RETENTION_DAYS} days.");
        }
        if (values.MaximumDatabaseBytes <= 0 || values.MaximumRequestBytes <= 0)
        {
            errors.Add("Database and request size limits must be greater than zero.");
        }
        if (values.QueueCapacity <= 0 || values.IngestionAcknowledgementTimeoutSeconds <= 0 ||
            values.MaximumAttributes <= 0 || values.MaximumQueryRows <= 0 ||
            values.MaximumDashboardMetricRows <= 0 || values.DashboardRefreshIntervalSeconds <= 0 ||
            values.DbContextPoolSize <= 0 || values.EvaluationIntervalSeconds <= 0)
        {
            errors.Add("Capacities, row limits, and intervals must be greater than zero.");
        }
        if (values.Webhook is null || values.Brevo is null || values.Ntfy is null ||
            values.SensitiveAttributePatterns is null || values.Brevo.Recipients is null)
        {
            errors.Add("The saved option groups are incomplete.");
            return errors;
        }
        ValidatePlainText(values.Brevo.FromName, "Brevo sender name", 100, required: true, errors);
        if (!string.IsNullOrWhiteSpace(values.Brevo.From))
        {
            ValidateEmailAddress(values.Brevo.From, "Brevo sender address", errors);
        }
        foreach (var recipient in values.Brevo.Recipients)
        {
            ValidateEmailAddress(recipient, "Brevo recipient address", errors);
        }
        if (!clearBrevoApiKey && !string.IsNullOrWhiteSpace(brevoApiKey) &&
            (brevoApiKey.Length > 512 || brevoApiKey.Any(ch => ch is < '!' or > '~')))
        {
            errors.Add("Brevo API key must be at most 512 printable ASCII characters without spaces or control characters.");
        }
        if (!string.IsNullOrWhiteSpace(values.Webhook.Url) && !IsHttpUrl(values.Webhook.Url))
        {
            errors.Add("Webhook URL must start with http:// or https://.");
        }
        if (!IsHttpUrl(values.Ntfy.ServerUrl))
        {
            errors.Add("ntfy server URL must start with http:// or https://.");
        }
        if (values.DailyDigestEmail is { } digest)
        {
            var sendTime = digest.SendTime?.Trim() ?? string.Empty;
            if (!TimeOnly.TryParseExact(sendTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            {
                errors.Add("Daily digest send time must use HH:mm format (e.g. 08:00).");
            }
            if (!double.IsFinite(digest.SlowThresholdMs) || digest.SlowThresholdMs < 0)
            {
                errors.Add("Daily digest slowness threshold must be zero or greater.");
            }
            if (digest.CancellationTokenErrorThreshold < 0)
            {
                errors.Add("Daily digest CancellationToken error threshold must be zero or greater.");
            }
            if (!string.IsNullOrWhiteSpace(digest.RecipientEmail))
            {
                ValidateEmailAddress(digest.RecipientEmail, "Daily digest recipient email", errors);
            }
            else if (digest.Enabled)
            {
                errors.Add("A recipient email address is required when the daily digest email is enabled.");
            }
        }
        return errors;
    }

    private TelemetryOptionsOverrides? Read()
    {
        return Read(out _);
    }

    private TelemetryOptionsOverrides? Read(out bool plaintextSecrets)
    {
        plaintextSecrets = false;
        if (!File.Exists(_path))
        {
            return null;
        }
        var saved = JsonSerializer.Deserialize<TelemetryOptionsOverrides>(File.ReadAllText(_path), JSON_OPTIONS)
            ?? throw new InvalidDataException("The saved telemetry options file is empty.");
        if (saved.Webhook is not null && saved.Brevo is not null && saved.Ntfy is not null)
        {
            saved.Webhook.BearerToken = UnprotectSecret(saved.Webhook.BearerToken, ref plaintextSecrets);
            saved.Brevo.ApiKey = UnprotectSecret(saved.Brevo.ApiKey, ref plaintextSecrets);
            saved.Ntfy.AccessToken = UnprotectSecret(saved.Ntfy.AccessToken, ref plaintextSecrets);
        }

        return saved;
    }

    private string? UnprotectSecret(string? value, ref bool plaintextSecrets)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        if (value.StartsWith(PROTECTED_PREFIX, StringComparison.Ordinal))
        {
            return _protector.Unprotect(value[PROTECTED_PREFIX.Length..]);
        }

        plaintextSecrets = true;
        return value;
    }

    private string SerializeProtected(TelemetryOptionsOverrides values)
    {
        var persisted = JsonSerializer.Deserialize<TelemetryOptionsOverrides>(JsonSerializer.Serialize(values, JSON_OPTIONS), JSON_OPTIONS)!;
        persisted.Webhook.BearerToken = ProtectSecret(persisted.Webhook.BearerToken);
        persisted.Brevo.ApiKey = ProtectSecret(persisted.Brevo.ApiKey);
        persisted.Ntfy.AccessToken = ProtectSecret(persisted.Ntfy.AccessToken);
        return JsonSerializer.Serialize(persisted, JSON_OPTIONS);
    }

    private string? ProtectSecret(string? value)
    {
        return string.IsNullOrEmpty(value) ? value : PROTECTED_PREFIX + _protector.Protect(value);
    }

    private static FileStream CreateProtectedFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    private static string? SecretValue(string? entered, bool clear, string? previous)
    {
        if (clear)
        {
            return string.Empty;
        }
        return string.IsNullOrWhiteSpace(entered) ? previous : entered;
    }

    private static bool IsHttpUrl(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static bool ValidatePlainText(string? value, string label, int maximumLength, bool required, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
            {
                errors.Add($"{label} is required.");
                return false;
            }
            return true;
        }

        if (value.Length > maximumLength || value.Any(char.IsControl))
        {
            errors.Add($"{label} must be at most {maximumLength} characters without control characters.");
            return false;
        }

        var decoded = value;
        for (var index = 0; index < 3; index++)
        {
            try
            {
                decoded = WebUtility.HtmlDecode(Uri.UnescapeDataString(decoded));
            }
            catch (UriFormatException)
            {
                errors.Add($"{label} contains invalid encoding.");
                return false;
            }
        }

        if (decoded.Contains('<') ||
            decoded.Contains('>') ||
            decoded.Any(char.IsControl) ||
            decoded.Contains("javascript:", StringComparison.OrdinalIgnoreCase) ||
            decoded.Contains("data:text/html", StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{label} must be plain text without HTML markup or active content.");
            return false;
        }

        return true;
    }

    private static void ValidateEmailAddress(string? value, string label, List<string> errors)
    {
        if (!ValidatePlainText(value, label, 254, required: true, errors))
        {
            return;
        }

        var trimmed = value!.Trim();
        if (!MailAddress.TryCreate(trimmed, out var address) || address.Address != trimmed)
        {
            errors.Add($"{label} is not a valid email address.");
        }
    }
}
