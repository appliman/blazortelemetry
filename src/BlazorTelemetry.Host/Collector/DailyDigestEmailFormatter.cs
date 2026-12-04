using System.Globalization;
using System.Net;
using System.Text;
using BlazorTelemetry.Core;

namespace BlazorTelemetry.AspNetCore;

internal static class DailyDigestEmailFormatter
{
    private const int MAX_STACK_EXCERPT_LENGTH = 800;

    public static (string Subject, string TextBody, string HtmlBody) Format(DailyDigestReport report)
    {
        var dateLabel = report.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var subject = $"BlazorTelemetry · Daily Digest · {dateLabel} ({report.TotalErrors} errors, {report.TotalSlowdowns} slowdowns)";
        var textBody = BuildText(report, dateLabel);
        var htmlBody = BuildHtml(report, dateLabel);
        return (subject, textBody, htmlBody);
    }

    private static string BuildText(DailyDigestReport report, string dateLabel)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"BlazorTelemetry Daily Digest — {dateLabel}");
        sb.AppendLine($"Affected applications: {report.AffectedApplications} / {report.TotalApplications} ({report.HealthyApplications.Count} healthy)");
        sb.AppendLine($"Total errors: {report.TotalErrors} ({report.TotalErrorGroups} unique groups)");
        sb.AppendLine($"Detected slowdowns (>= {Math.Round(report.SlowThresholdMs):N0} ms): {report.TotalSlowdowns} ({report.TotalSlowdownGroups} endpoints)");
        if (report.PeakLatencyMs.HasValue)
        {
            sb.AppendLine($"Peak latency: {Math.Round(report.PeakLatencyMs.Value):N0} ms ({report.PeakLatencyService} · {report.PeakLatencyOperation})");
        }
        sb.AppendLine();

        if (report.Applications.Count == 0)
        {
            sb.AppendLine("No errors or slowdowns detected for this day.");
        }
        else
        {
            foreach (var app in report.Applications)
            {
                sb.AppendLine($"=== {app.ServiceName} ({app.TotalErrors} errors, {app.TotalSlowdowns} slowdowns) ===");
                if (app.Errors.Count > 0)
                {
                    sb.AppendLine("Grouped Errors:");
                    foreach (var err in app.Errors)
                    {
                        var trace = string.IsNullOrWhiteSpace(err.SampleTraceId) ? "—" : err.SampleTraceId;
                        sb.AppendLine($"  - [{err.SeverityLabel}] {err.Title} (x{err.Count}, last {err.LastSeenUtc.ToLocalTime():HH:mm:ss}, trace {trace})");
                        var detail = FirstNonEmpty(err.StackTrace, err.ExceptionMessage, err.SampleBody);
                        if (!string.IsNullOrWhiteSpace(detail))
                        {
                            sb.AppendLine($"    {Truncate(detail, MAX_STACK_EXCERPT_LENGTH)}");
                        }
                    }
                }
                if (app.Slowdowns.Count > 0)
                {
                    sb.AppendLine("Detected Slowdowns:");
                    foreach (var slow in app.Slowdowns)
                    {
                        var trace = string.IsNullOrWhiteSpace(slow.SlowestTraceId) ? "—" : slow.SlowestTraceId;
                        sb.AppendLine($"  - [{slow.MethodOrKind}] {slow.Operation} (x{slow.Count}, Avg {Math.Round(slow.AverageDurationMs):N0} ms, P95 {Math.Round(slow.P95DurationMs):N0} ms, Max {Math.Round(slow.MaxDurationMs):N0} ms, trace {trace})");
                    }
                }
                sb.AppendLine();
            }
        }

        if (report.HealthyApplications.Count > 0)
        {
            sb.AppendLine($"Healthy applications ({report.HealthyApplications.Count}): {string.Join(", ", report.HealthyApplications)}");
        }

        return sb.ToString();
    }

    private static string BuildHtml(DailyDigestReport report, string dateLabel)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html><html><body style=\"margin:0;padding:24px;background:#0b0f13;color:#edf3f6;font-family:Segoe UI,Arial,sans-serif;font-size:14px;\">");
        sb.AppendLine("<div style=\"max-width:860px;margin:0 auto;\">");
        sb.AppendLine($"<h1 style=\"margin:0 0 6px;font-size:20px;color:#edf3f6;\">BlazorTelemetry · Daily Digest ({Encode(dateLabel)})</h1>");
        sb.AppendLine($"<p style=\"margin:0 0 18px;color:#8f9ca7;font-size:13px;\">Threshold: &gt;= {Math.Round(report.SlowThresholdMs).ToString("N0", CultureInfo.InvariantCulture)} ms</p>");

        sb.AppendLine("<table role=\"presentation\" style=\"width:100%;border-collapse:separate;border-spacing:8px 0;margin:0 -8px 18px;\"><tr>");
        AppendKpiCell(sb, "Affected Applications", $"{report.AffectedApplications} / {report.TotalApplications}", $"{report.HealthyApplications.Count} healthy", "#edf3f6");
        AppendKpiCell(sb, "Total Errors", report.TotalErrors.ToString("N0", CultureInfo.InvariantCulture), $"{report.TotalErrorGroups} unique groups", report.TotalErrors > 0 ? "#ff7b72" : "#76e4b8");
        AppendKpiCell(sb, "Detected Slowdowns", report.TotalSlowdowns.ToString("N0", CultureInfo.InvariantCulture), $"{report.TotalSlowdownGroups} endpoints", report.TotalSlowdowns > 0 ? "#f3bd62" : "#76e4b8");
        var peakText = report.PeakLatencyMs.HasValue ? $"{Math.Round(report.PeakLatencyMs.Value).ToString("N0", CultureInfo.InvariantCulture)} ms" : "—";
        var peakSub = report.PeakLatencyService is not null ? $"{report.PeakLatencyService} · {report.PeakLatencyOperation}" : "No slowdowns recorded";
        AppendKpiCell(sb, "Peak Latency", peakText, peakSub, report.PeakLatencyMs.HasValue ? "#f3bd62" : "#8f9ca7");
        sb.AppendLine("</tr></table>");

        if (report.Applications.Count == 0)
        {
            sb.AppendLine("<div style=\"padding:20px;background:#11171d;border:1px solid #28323c;border-radius:8px;color:#76e4b8;\"><strong>No errors or slowdowns detected for this day.</strong></div>");
        }
        else
        {
            foreach (var app in report.Applications)
            {
                sb.AppendLine("<div style=\"margin-bottom:16px;background:#11171d;border:1px solid #28323c;border-radius:8px;overflow:hidden;\">");
                sb.AppendLine($"<div style=\"padding:12px 16px;border-bottom:1px solid #28323c;font-weight:600;font-size:15px;\">{Encode(app.ServiceName)} <span style=\"color:#ff7b72;font-size:12px;margin-left:8px;\">{app.TotalErrors} errors</span> <span style=\"color:#f3bd62;font-size:12px;margin-left:8px;\">{app.TotalSlowdowns} slowdowns</span></div>");
                sb.AppendLine("<div style=\"padding:14px 16px;\">");

                if (app.Errors.Count > 0)
                {
                    sb.AppendLine("<h3 style=\"margin:0 0 8px;font-size:12px;text-transform:uppercase;color:#8f9ca7;\">Grouped Errors</h3>");
                    foreach (var err in app.Errors)
                    {
                        sb.AppendLine("<div style=\"padding:8px 0;border-bottom:1px solid #1d252d;\">");
                        sb.AppendLine($"<div><span style=\"display:inline-block;padding:2px 6px;border-radius:4px;background:#5a2421;color:#ffd5d1;font-size:11px;font-weight:600;\">{Encode(err.SeverityLabel)}</span> <strong style=\"margin-left:6px;\">{Encode(err.Title)}</strong> <span style=\"color:#8f9ca7;font-size:12px;margin-left:6px;\">×{err.Count} · {err.LastSeenUtc.ToLocalTime():HH:mm:ss}</span></div>");
                        var detail = FirstNonEmpty(err.StackTrace, err.ExceptionMessage, err.SampleBody);
                        if (!string.IsNullOrWhiteSpace(detail))
                        {
                            sb.AppendLine($"<pre style=\"margin:6px 0 0;padding:8px 10px;background:#070b0e;border:1px solid #28323c;border-radius:6px;color:#c9d6df;font-family:Consolas,monospace;font-size:11px;white-space:pre-wrap;\">{Encode(Truncate(detail, MAX_STACK_EXCERPT_LENGTH))}</pre>");
                        }
                        sb.AppendLine("</div>");
                    }
                }

                if (app.Slowdowns.Count > 0)
                {
                    sb.AppendLine("<h3 style=\"margin:14px 0 8px;font-size:12px;text-transform:uppercase;color:#8f9ca7;\">Detected Slowdowns</h3>");
                    foreach (var slow in app.Slowdowns)
                    {
                        sb.AppendLine("<div style=\"padding:6px 0;border-bottom:1px solid #1d252d;font-size:13px;\">");
                        sb.AppendLine($"<span style=\"display:inline-block;padding:2px 6px;border-radius:4px;background:#171f27;color:#b5c0c8;font-size:11px;font-weight:600;\">{Encode(slow.MethodOrKind)}</span> <strong style=\"margin-left:6px;\">{Encode(slow.Operation)}</strong> <span style=\"color:#f3bd62;margin-left:6px;\">×{slow.Count} · Avg {Math.Round(slow.AverageDurationMs):N0} ms · P95 {Math.Round(slow.P95DurationMs):N0} ms · Max {Math.Round(slow.MaxDurationMs):N0} ms</span>");
                        sb.AppendLine("</div>");
                    }
                }

                sb.AppendLine("</div></div>");
            }
        }

        if (report.HealthyApplications.Count > 0)
        {
            sb.AppendLine($"<div style=\"padding:12px 16px;background:#11171d;border:1px solid #28323c;border-radius:8px;color:#8f9ca7;font-size:12px;\"><strong style=\"color:#76e4b8;\">Healthy applications ({report.HealthyApplications.Count}):</strong> {Encode(string.Join(", ", report.HealthyApplications))}</div>");
        }

        sb.AppendLine("</div></body></html>");
        return sb.ToString();
    }

    private static void AppendKpiCell(StringBuilder sb, string label, string value, string sub, string color)
    {
        sb.AppendLine($"<td style=\"width:25%;padding:12px 14px;background:#11171d;border:1px solid #28323c;border-radius:8px;vertical-align:top;\"><div style=\"color:#8f9ca7;font-size:11px;margin-bottom:4px;\">{Encode(label)}</div><div style=\"color:{color};font-size:20px;font-weight:700;\">{Encode(value)}</div><div style=\"color:#8f9ca7;font-size:11px;margin-top:4px;\">{Encode(sub)}</div></td>");
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static string Truncate(string value, int maxLength)
    {
        var result = value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength - 1), "…");
        return result;
    }
}
