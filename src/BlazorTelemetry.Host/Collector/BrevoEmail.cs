using System.Net.Http.Json;
using BlazorTelemetry.Core;

namespace BlazorTelemetry.AspNetCore;

internal static class BrevoEmail
{
    public const string HTTP_CLIENT_NAME = "BlazorTelemetryBrevo";

    public static async Task Send(
        IHttpClientFactory httpClientFactory,
        BrevoOptions options,
        string subject,
        string textBody,
        CancellationToken cancellationToken,
        string? htmlBody = null,
        IReadOnlyList<string>? overrideRecipients = null)
    {
        var sourceRecipients = overrideRecipients is { Count: > 0 } ? overrideRecipients : options.Recipients;
        var recipients = sourceRecipients
            .Where(recipient => !string.IsNullOrWhiteSpace(recipient))
            .Select(recipient => recipient.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (string.IsNullOrWhiteSpace(options.ApiKey) ||
            string.IsNullOrWhiteSpace(options.From) ||
            recipients.Length == 0)
        {
            throw new InvalidOperationException("Brevo email configuration is incomplete.");
        }

        var senderName = string.IsNullOrWhiteSpace(options.FromName)
            ? "BlazorTelemetry"
            : options.FromName.Trim();

        var payload = new Dictionary<string, object>
        {
            ["sender"] = new
            {
                email = options.From.Trim(),
                name = senderName
            },
            ["to"] = recipients.Select(email => new { email }).ToArray(),
            ["subject"] = subject,
            ["textContent"] = textBody
        };
        if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            payload["htmlContent"] = htmlBody;
        }

        using var message = new HttpRequestMessage(HttpMethod.Post, "smtp/email");
        message.Headers.Add("api-key", options.ApiKey);
        message.Content = JsonContent.Create(payload);

        var client = httpClientFactory.CreateClient(HTTP_CLIENT_NAME);
        using var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
