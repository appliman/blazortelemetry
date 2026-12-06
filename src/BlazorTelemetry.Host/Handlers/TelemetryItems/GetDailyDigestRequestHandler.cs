using System.Text.Json;
using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Contracts.Models.TelemetryItems;
using BlazorTelemetry.Host.Contracts.Results;
using BlazorTelemetry.Sqlite;
using ChannelMediator;
using Microsoft.EntityFrameworkCore;

namespace BlazorTelemetry.Host.Handlers.TelemetryItems;

internal sealed class GetDailyDigestRequestHandler(
    IDbContextFactory<TelemetryDbContext> contextFactory,
    ILogger<GetDailyDigestRequestHandler> logger) : IRequestHandler<GetDailyDigestRequest, QueryResult<DailyDigestReport>>
{
    private const int MAX_ROWS_PER_SIGNAL = 20_000;
    private const int MAX_TITLE_LENGTH = 160;
    private const int MAX_BODY_LENGTH = 2_000;
    private const int MAX_STACK_TRACE_LENGTH = 4_000;

    public async Task<QueryResult<DailyDigestReport>> Handle(GetDailyDigestRequest request, CancellationToken cancellationToken)
    {
        if (request.FromUtc >= request.ToUtc)
        {
            return new QueryResult<DailyDigestReport>
            {
                BrokenRules = [new BrokenRule("invalid_range", nameof(request.FromUtc), "FromUtc must be earlier than ToUtc.")]
            };
        }

        if (!double.IsFinite(request.SlowThresholdMs) || request.SlowThresholdMs < 0)
        {
            return new QueryResult<DailyDigestReport>
            {
                BrokenRules = [new BrokenRule("invalid_threshold", nameof(request.SlowThresholdMs), "SlowThresholdMs must be a non-negative finite number.")]
            };
        }

        if (request.MaxGroupsPerApplication <= 0)
        {
            return new QueryResult<DailyDigestReport>
            {
                BrokenRules = [new BrokenRule("invalid_limit", nameof(request.MaxGroupsPerApplication), "MaxGroupsPerApplication must be positive.")]
            };
        }

        if (request.CancellationTokenErrorThreshold < 0)
        {
            return new QueryResult<DailyDigestReport>
            {
                BrokenRules = [new BrokenRule("invalid_threshold", nameof(request.CancellationTokenErrorThreshold), "CancellationTokenErrorThreshold must be zero or greater.")]
            };
        }

        try
        {
            var data = await BuildDigest(request, cancellationToken);
            var result = new QueryResult<DailyDigestReport> { Data = data };
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "GetDailyDigest failed.");
            return new QueryResult<DailyDigestReport>
            {
                BrokenRules = [new BrokenRule("storage_error", string.Empty, "The operation failed.")]
            };
        }
    }

    private async Task<DailyDigestReport> BuildDigest(GetDailyDigestRequest request, CancellationToken cancellationToken)
    {
        var fromUtc = request.FromUtc;
        var toUtc = request.ToUtc;
        var slowThresholdMs = request.SlowThresholdMs;
        var serviceFilter = string.IsNullOrWhiteSpace(request.ServiceName) ? null : request.ServiceName.Trim();
        var excludedService = string.IsNullOrWhiteSpace(request.ExcludedServiceName) ? null : request.ExcludedServiceName.Trim();
        var maxGroups = request.MaxGroupsPerApplication;

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        var serviceRows = await LoadServiceMetadata(context, fromUtc, toUtc, serviceFilter, excludedService, cancellationToken);
        var errorLogs = await LoadErrorLogs(context, fromUtc, toUtc, serviceFilter, excludedService, cancellationToken);
        var requests = await LoadRequests(context, fromUtc, toUtc, slowThresholdMs, serviceFilter, excludedService, cancellationToken);
        var traces = await LoadTraces(context, fromUtc, toUtc, slowThresholdMs, serviceFilter, excludedService, cancellationToken);

        var requestSpanKeys = new HashSet<(string ServiceName, string TraceId, string SpanId)>();
        foreach (var req in requests)
        {
            if (!string.IsNullOrEmpty(req.TraceId) && !string.IsNullOrEmpty(req.SpanId))
            {
                requestSpanKeys.Add((req.ServiceName, req.TraceId, req.SpanId));
            }
        }

        var errorTraceIds = traces
            .Where(trace => trace.StatusCode == 2
                && (string.IsNullOrEmpty(trace.TraceId)
                    || string.IsNullOrEmpty(trace.SpanId)
                    || !requestSpanKeys.Contains((trace.ServiceName, trace.TraceId, trace.SpanId))))
            .Select(trace => trace.Id)
            .Distinct()
            .ToArray();
        var traceEventsByTraceId = await LoadTraceEvents(context, errorTraceIds, cancellationToken);

        var errorEntriesByService = new Dictionary<string, List<ErrorEntry>>(StringComparer.Ordinal);
        var slowdownEntriesByService = new Dictionary<string, List<SlowdownEntry>>(StringComparer.Ordinal);

        foreach (var log in errorLogs)
        {
            var (exceptionType, exceptionMessage, stackTrace) = ReadExceptionAttributes(log.AttributesJson);
            var severityLabel = (log.SeverityNumber ?? 0) >= 21 ? "CRITICAL" : "ERROR";
            var summaryText = FirstLine(FirstNonEmpty(exceptionMessage, log.Body, log.Name));
            var title = exceptionType is not null
                ? Truncate($"{ShortTypeName(exceptionType)}: {summaryText}", MAX_TITLE_LENGTH) ?? string.Empty
                : Truncate(summaryText, MAX_TITLE_LENGTH) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title))
            {
                title = "Unnamed error log";
            }

            AddErrorEntry(errorEntriesByService, log.ServiceName, new ErrorEntry(
                SourceKind: "Log",
                SeverityLabel: severityLabel,
                Title: title,
                Scope: NullIfWhiteSpace(log.ScopeName),
                TimestampUtc: log.TimestampUtc,
                TraceId: NullIfWhiteSpace(log.TraceId),
                SpanId: NullIfWhiteSpace(log.SpanId),
                ExceptionType: exceptionType,
                ExceptionMessage: exceptionMessage,
                StackTrace: Truncate(stackTrace, MAX_STACK_TRACE_LENGTH),
                SampleBody: Truncate(log.Body, MAX_BODY_LENGTH),
                HttpMethod: null,
                Route: null,
                Url: null,
                StatusCode: null));
        }

        foreach (var req in requests)
        {
            var method = string.IsNullOrWhiteSpace(req.HttpMethod) ? "HTTP" : req.HttpMethod.Trim().ToUpperInvariant();
            var operation = FirstNonEmpty(req.Route, req.Url, req.Name);

            if (req.StatusCode is >= 500)
            {
                var title = Truncate($"{method} {operation}", MAX_TITLE_LENGTH) ?? $"{method} {operation}";
                AddErrorEntry(errorEntriesByService, req.ServiceName, new ErrorEntry(
                    SourceKind: "Http",
                    SeverityLabel: $"HTTP {req.StatusCode.Value}",
                    Title: title,
                    Scope: NullIfWhiteSpace(req.Route),
                    TimestampUtc: req.TimestampUtc,
                    TraceId: NullIfWhiteSpace(req.TraceId),
                    SpanId: NullIfWhiteSpace(req.SpanId),
                    ExceptionType: null,
                    ExceptionMessage: null,
                    StackTrace: null,
                    SampleBody: null,
                    HttpMethod: method,
                    Route: NullIfWhiteSpace(req.Route),
                    Url: NullIfWhiteSpace(req.Url),
                    StatusCode: req.StatusCode));
            }

            if (req.DurationMs is double duration && double.IsFinite(duration) && duration >= slowThresholdMs)
            {
                AddSlowdownEntry(slowdownEntriesByService, req.ServiceName, new SlowdownEntry(
                    SourceKind: "Http",
                    MethodOrKind: method,
                    Operation: operation,
                    DurationMs: duration,
                    TimestampUtc: req.TimestampUtc,
                    TraceId: NullIfWhiteSpace(req.TraceId),
                    SpanId: NullIfWhiteSpace(req.SpanId),
                    SampleUrl: NullIfWhiteSpace(req.Url),
                    SampleStatusCode: req.StatusCode));
            }
        }

        foreach (var trace in traces)
        {
            if (!string.IsNullOrEmpty(trace.TraceId)
                && !string.IsNullOrEmpty(trace.SpanId)
                && requestSpanKeys.Contains((trace.ServiceName, trace.TraceId, trace.SpanId)))
            {
                continue;
            }

            if (trace.StatusCode == 2)
            {
                var (exceptionType, exceptionMessage, stackTrace) = ReadExceptionAttributes(trace.AttributesJson);
                if (traceEventsByTraceId.TryGetValue(trace.Id, out var traceEvents))
                {
                    foreach (var traceEvent in traceEvents.OrderByDescending(ev => string.Equals(ev.Name, "exception", StringComparison.OrdinalIgnoreCase)))
                    {
                        var (evType, evMessage, evStack) = ReadExceptionAttributes(traceEvent.AttributesJson);
                        exceptionType ??= evType;
                        exceptionMessage ??= evMessage;
                        stackTrace ??= evStack;
                        if (exceptionType is not null && exceptionMessage is not null && stackTrace is not null)
                        {
                            break;
                        }
                    }
                }

                var (errorType, urlFull) = ReadTraceContextAttributes(trace.AttributesJson);
                exceptionType ??= errorType;
                var detailText = FirstLine(FirstNonEmpty(exceptionMessage, trace.Body));
                var baseOperation = urlFull is not null ? $"{trace.Name} {urlFull}" : trace.Name;
                var rawSummary = exceptionType is not null
                    ? string.IsNullOrWhiteSpace(detailText)
                        ? $"{baseOperation} ({ShortTypeName(exceptionType)})"
                        : $"{ShortTypeName(exceptionType)}: {detailText}"
                    : string.IsNullOrWhiteSpace(detailText)
                        ? baseOperation
                        : $"{baseOperation}: {detailText}";
                var title = Truncate(rawSummary, MAX_TITLE_LENGTH) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(title))
                {
                    title = "Failed span";
                }

                AddErrorEntry(errorEntriesByService, trace.ServiceName, new ErrorEntry(
                    SourceKind: "Trace",
                    SeverityLabel: "SPAN ERROR",
                    Title: title,
                    Scope: NullIfWhiteSpace(trace.ScopeName),
                    TimestampUtc: trace.TimestampUtc,
                    TraceId: NullIfWhiteSpace(trace.TraceId),
                    SpanId: NullIfWhiteSpace(trace.SpanId),
                    ExceptionType: exceptionType,
                    ExceptionMessage: exceptionMessage,
                    StackTrace: Truncate(stackTrace, MAX_STACK_TRACE_LENGTH),
                    SampleBody: Truncate(trace.Body, MAX_BODY_LENGTH),
                    HttpMethod: null,
                    Route: null,
                    Url: urlFull,
                    StatusCode: null));
            }

            if (trace.DurationMs is double duration && double.IsFinite(duration) && duration >= slowThresholdMs)
            {
                AddSlowdownEntry(slowdownEntriesByService, trace.ServiceName, new SlowdownEntry(
                    SourceKind: "Trace",
                    MethodOrKind: "SPAN",
                    Operation: string.IsNullOrWhiteSpace(trace.Name) ? "Unnamed span" : trace.Name.Trim(),
                    DurationMs: duration,
                    TimestampUtc: trace.TimestampUtc,
                    TraceId: NullIfWhiteSpace(trace.TraceId),
                    SpanId: NullIfWhiteSpace(trace.SpanId),
                    SampleUrl: null,
                    SampleStatusCode: null));
            }
        }

        var allServiceNames = new HashSet<string>(serviceRows.Keys, StringComparer.Ordinal);
        foreach (var service in errorEntriesByService.Keys)
        {
            allServiceNames.Add(service);
        }

        foreach (var service in slowdownEntriesByService.Keys)
        {
            allServiceNames.Add(service);
        }

        var affectedApps = new List<DailyApplicationDigest>();
        var healthyApps = new List<string>();
        long totalErrors = 0;
        int totalErrorGroups = 0;
        long totalSlowdowns = 0;
        int totalSlowdownGroups = 0;
        double? peakLatencyMs = null;
        string? peakLatencyService = null;
        string? peakLatencyOperation = null;

        foreach (var service in allServiceNames)
        {
            errorEntriesByService.TryGetValue(service, out var serviceErrors);
            slowdownEntriesByService.TryGetValue(service, out var serviceSlowdowns);

            var (regularErrors, cancellationTokenErrors) = PartitionErrors(serviceErrors);
            var includeCancellationTokenErrors = cancellationTokenErrors.Count > 0
                && cancellationTokenErrors.Count >= request.CancellationTokenErrorThreshold;
            var errorCount = regularErrors.Count + (includeCancellationTokenErrors ? cancellationTokenErrors.Count : 0);
            var slowdownCount = serviceSlowdowns?.Count ?? 0;

            if (errorCount == 0 && slowdownCount == 0)
            {
                healthyApps.Add(service);
                continue;
            }

            var groupedErrors = BuildCombinedErrorGroups(
                regularErrors,
                includeCancellationTokenErrors ? cancellationTokenErrors : null,
                request.IncludeDetails,
                maxGroups);
            var groupedSlowdowns = BuildSlowdownGroups(serviceSlowdowns, request.IncludeDetails, maxGroups);

            double? appMaxDuration = groupedSlowdowns.Count > 0
                ? groupedSlowdowns.Max(item => item.MaxDurationMs)
                : null;

            if (groupedSlowdowns.Count > 0)
            {
                var topSlow = groupedSlowdowns[0];
                if (!peakLatencyMs.HasValue || topSlow.MaxDurationMs > peakLatencyMs.Value)
                {
                    peakLatencyMs = topSlow.MaxDurationMs;
                    peakLatencyService = service;
                    peakLatencyOperation = $"{topSlow.MethodOrKind} {topSlow.Operation}";
                }
            }

            totalErrors += errorCount;
            totalErrorGroups += groupedErrors.Count;
            totalSlowdowns += slowdownCount;
            totalSlowdownGroups += groupedSlowdowns.Count;

            serviceRows.TryGetValue(service, out var metadata);
            affectedApps.Add(new DailyApplicationDigest(
                ServiceName: service,
                Environment: metadata?.Environment,
                ServiceVersion: metadata?.ServiceVersion,
                TotalErrors: errorCount,
                TotalSlowdowns: slowdownCount,
                MaxDurationMs: appMaxDuration,
                Errors: groupedErrors,
                Slowdowns: groupedSlowdowns));
        }

        affectedApps.Sort(CompareApplications);
        healthyApps.Sort(StringComparer.OrdinalIgnoreCase);

        var localDate = DateOnly.FromDateTime(fromUtc.ToLocalTime().DateTime);
        var result = new DailyDigestReport(
            Date: localDate,
            FromUtc: fromUtc,
            ToUtc: toUtc,
            SlowThresholdMs: slowThresholdMs,
            TotalApplications: allServiceNames.Count,
            AffectedApplications: affectedApps.Count,
            TotalErrors: totalErrors,
            TotalErrorGroups: totalErrorGroups,
            TotalSlowdowns: totalSlowdowns,
            TotalSlowdownGroups: totalSlowdownGroups,
            PeakLatencyMs: peakLatencyMs,
            PeakLatencyService: peakLatencyService,
            PeakLatencyOperation: peakLatencyOperation,
            Applications: affectedApps,
            HealthyApplications: healthyApps);
        return result;
    }

    private static async Task<Dictionary<string, ServiceMetadata>> LoadServiceMetadata(
        TelemetryDbContext context,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? serviceFilter,
        string? excludedService,
        CancellationToken cancellationToken)
    {
        var logServices = ApplyServiceFilters(
                context.TelemetryLogs.AsNoTracking().Where(item => item.TimestampUtc >= fromUtc && item.TimestampUtc <= toUtc),
                item => item.Resource.ServiceName,
                serviceFilter,
                excludedService)
            .Select(item => new ServiceMetadataRow(item.Resource.ServiceName, item.Resource.Environment, item.Resource.ServiceVersion))
            .Distinct()
            .ToListAsync(cancellationToken);

        var requestServices = ApplyServiceFilters(
                context.TelemetryRequest.AsNoTracking().Where(item => item.TimestampUtc >= fromUtc && item.TimestampUtc <= toUtc),
                item => item.Resource.ServiceName,
                serviceFilter,
                excludedService)
            .Select(item => new ServiceMetadataRow(item.Resource.ServiceName, item.Resource.Environment, item.Resource.ServiceVersion))
            .Distinct()
            .ToListAsync(cancellationToken);

        var traceServices = ApplyServiceFilters(
                context.TelemetryTraces.AsNoTracking().Where(item => item.TimestampUtc >= fromUtc && item.TimestampUtc <= toUtc),
                item => item.Resource.ServiceName,
                serviceFilter,
                excludedService)
            .Select(item => new ServiceMetadataRow(item.Resource.ServiceName, item.Resource.Environment, item.Resource.ServiceVersion))
            .Distinct()
            .ToListAsync(cancellationToken);

        var merged = new Dictionary<string, ServiceMetadata>(StringComparer.Ordinal);
        foreach (var row in (await logServices).Concat(await requestServices).Concat(await traceServices))
        {
            if (string.IsNullOrWhiteSpace(row.ServiceName))
            {
                continue;
            }

            if (!merged.TryGetValue(row.ServiceName, out var existing))
            {
                merged[row.ServiceName] = new ServiceMetadata(
                    NullIfWhiteSpace(row.Environment),
                    NullIfWhiteSpace(row.ServiceVersion));
            }
            else
            {
                merged[row.ServiceName] = new ServiceMetadata(
                    existing.Environment ?? NullIfWhiteSpace(row.Environment),
                    existing.ServiceVersion ?? NullIfWhiteSpace(row.ServiceVersion));
            }
        }

        return merged;
    }

    private static async Task<List<LogRow>> LoadErrorLogs(
        TelemetryDbContext context,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        string? serviceFilter,
        string? excludedService,
        CancellationToken cancellationToken)
    {
        var query = context.TelemetryLogs.AsNoTracking()
            .Where(item => item.TimestampUtc >= fromUtc
                && item.TimestampUtc <= toUtc
                && item.SeverityNumber.HasValue
                && item.SeverityNumber.Value >= 17);

        if (serviceFilter is not null)
        {
            query = query.Where(item => item.Resource.ServiceName == serviceFilter);
        }

        if (excludedService is not null)
        {
            query = query.Where(item => item.Resource.ServiceName != excludedService);
        }

        var result = await query
            .OrderByDescending(item => item.TimestampUtc)
            .Take(MAX_ROWS_PER_SIGNAL)
            .Select(item => new LogRow(
                item.Resource.ServiceName,
                item.TimestampUtc,
                item.Name,
                item.ScopeName,
                item.Body,
                item.SeverityNumber,
                item.AttributesJson,
                item.TraceId,
                item.SpanId))
            .ToListAsync(cancellationToken);
        return result;
    }

    private static async Task<List<RequestRow>> LoadRequests(
        TelemetryDbContext context,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        double slowThresholdMs,
        string? serviceFilter,
        string? excludedService,
        CancellationToken cancellationToken)
    {
        var query = context.TelemetryRequest.AsNoTracking()
            .Where(item => item.TimestampUtc >= fromUtc
                && item.TimestampUtc <= toUtc
                && ((item.StatusCode.HasValue && item.StatusCode.Value >= 500)
                    || (item.DurationMs.HasValue && item.DurationMs.Value >= slowThresholdMs)));

        if (serviceFilter is not null)
        {
            query = query.Where(item => item.Resource.ServiceName == serviceFilter);
        }

        if (excludedService is not null)
        {
            query = query.Where(item => item.Resource.ServiceName != excludedService);
        }

        var result = await query
            .OrderByDescending(item => item.TimestampUtc)
            .Take(MAX_ROWS_PER_SIGNAL)
            .Select(item => new RequestRow(
                item.Resource.ServiceName,
                item.TimestampUtc,
                item.Name,
                item.HttpMethod,
                item.Route,
                item.Url,
                item.StatusCode,
                item.DurationMs,
                item.TraceId,
                item.SpanId))
            .ToListAsync(cancellationToken);
        return result;
    }

    private static async Task<List<TraceRow>> LoadTraces(
        TelemetryDbContext context,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        double slowThresholdMs,
        string? serviceFilter,
        string? excludedService,
        CancellationToken cancellationToken)
    {
        var query = context.TelemetryTraces.AsNoTracking()
            .Where(item => item.TimestampUtc >= fromUtc
                && item.TimestampUtc <= toUtc
                && (item.StatusCode == 2
                    || (item.DurationMs.HasValue && item.DurationMs.Value >= slowThresholdMs)));

        if (serviceFilter is not null)
        {
            query = query.Where(item => item.Resource.ServiceName == serviceFilter);
        }

        if (excludedService is not null)
        {
            query = query.Where(item => item.Resource.ServiceName != excludedService);
        }

        var result = await query
            .OrderByDescending(item => item.TimestampUtc)
            .Take(MAX_ROWS_PER_SIGNAL)
            .Select(item => new TraceRow(
                item.Id,
                item.Resource.ServiceName,
                item.TimestampUtc,
                item.Name,
                item.ScopeName,
                item.Body,
                item.StatusCode,
                item.DurationMs,
                item.AttributesJson,
                item.TraceId,
                item.SpanId))
            .ToListAsync(cancellationToken);
        return result;
    }

    private static async Task<Dictionary<long, List<TraceEventRow>>> LoadTraceEvents(
        TelemetryDbContext context,
        long[] traceIds,
        CancellationToken cancellationToken)
    {
        var eventsByTraceId = new Dictionary<long, List<TraceEventRow>>();
        if (traceIds.Length == 0)
        {
            return eventsByTraceId;
        }

        const int CHUNK_SIZE = 500;
        for (var offset = 0; offset < traceIds.Length; offset += CHUNK_SIZE)
        {
            var chunk = traceIds.Skip(offset).Take(CHUNK_SIZE).ToArray();
            var rows = await context.Set<TelemetryTraceEvent>()
                .AsNoTracking()
                .Where(item => chunk.Contains(item.TraceRecordId))
                .OrderBy(item => item.Ordinal)
                .Select(item => new TraceEventRow(item.TraceRecordId, item.Name, item.AttributesJson))
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                if (!eventsByTraceId.TryGetValue(row.TraceRecordId, out var list))
                {
                    list = [];
                    eventsByTraceId[row.TraceRecordId] = list;
                }

                list.Add(row);
            }
        }

        return eventsByTraceId;
    }

    private static IQueryable<T> ApplyServiceFilters<T>(
        IQueryable<T> query,
        System.Linq.Expressions.Expression<Func<T, string>> serviceSelector,
        string? serviceFilter,
        string? excludedService)
    {
        if (serviceFilter is not null)
        {
            var parameter = serviceSelector.Parameters[0];
            var equals = System.Linq.Expressions.Expression.Equal(
                serviceSelector.Body,
                System.Linq.Expressions.Expression.Constant(serviceFilter));
            query = query.Where(System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(equals, parameter));
        }

        if (excludedService is not null)
        {
            var parameter = serviceSelector.Parameters[0];
            var notEquals = System.Linq.Expressions.Expression.NotEqual(
                serviceSelector.Body,
                System.Linq.Expressions.Expression.Constant(excludedService));
            query = query.Where(System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(notEquals, parameter));
        }

        return query;
    }

    private static (List<ErrorEntry> RegularErrors, List<ErrorEntry> CancellationTokenErrors) PartitionErrors(List<ErrorEntry>? entries)
    {
        var regularErrors = new List<ErrorEntry>();
        var cancellationTokenErrors = new List<ErrorEntry>();
        if (entries is null || entries.Count == 0)
        {
            return (regularErrors, cancellationTokenErrors);
        }

        foreach (var entry in entries)
        {
            if (IsCancellationTokenError(entry))
            {
                cancellationTokenErrors.Add(entry);
            }
            else
            {
                regularErrors.Add(entry);
            }
        }

        return (regularErrors, cancellationTokenErrors);
    }

    private static bool IsCancellationTokenError(ErrorEntry entry)
    {
        var matchesExceptionType = !string.IsNullOrWhiteSpace(entry.ExceptionType)
            && entry.ExceptionType.Contains("CancellationToken", StringComparison.OrdinalIgnoreCase);
        var matchesTitle = !string.IsNullOrWhiteSpace(entry.Title)
            && entry.Title.Contains("CancellationToken", StringComparison.OrdinalIgnoreCase);
        var matchesMessage = !string.IsNullOrWhiteSpace(entry.ExceptionMessage)
            && entry.ExceptionMessage.Contains("CancellationToken", StringComparison.OrdinalIgnoreCase);
        var matchesBody = !string.IsNullOrWhiteSpace(entry.SampleBody)
            && entry.SampleBody.Contains("CancellationToken", StringComparison.OrdinalIgnoreCase);

        var result = matchesExceptionType || matchesTitle || matchesMessage || matchesBody;
        return result;
    }

    private static IReadOnlyList<DailyErrorGroup> BuildCombinedErrorGroups(
        List<ErrorEntry> regularErrors,
        List<ErrorEntry>? cancellationTokenErrors,
        bool includeDetails,
        int maxGroups)
    {
        var regularGroups = BuildErrorGroups(regularErrors, includeDetails, maxGroups);
        if (cancellationTokenErrors is null || cancellationTokenErrors.Count == 0)
        {
            return regularGroups;
        }

        var cancellationGroup = BuildCancellationTokenGroup(cancellationTokenErrors, includeDetails);
        var result = regularGroups
            .Append(cancellationGroup)
            .OrderByDescending(item => item.Count)
            .ThenByDescending(item => item.LastSeenUtc)
            .Take(maxGroups)
            .ToArray();
        return result;
    }

    private static DailyErrorGroup BuildCancellationTokenGroup(
        List<ErrorEntry> entries,
        bool includeDetails)
    {
        var latestWithTrace = entries
            .OrderByDescending(item => item.TraceId is not null)
            .ThenByDescending(item => item.TimestampUtc)
            .First();
        var latest = entries.OrderByDescending(item => item.TimestampUtc).First();
        var earliest = entries.OrderBy(item => item.TimestampUtc).First();

        var distinctSourceKinds = entries.Select(item => item.SourceKind).Distinct(StringComparer.Ordinal).ToArray();
        var sourceKind = distinctSourceKinds.Length == 1 ? distinctSourceKinds[0] : "Mixed";
        var hasCritical = entries.Any(item => string.Equals(item.SeverityLabel, "CRITICAL", StringComparison.OrdinalIgnoreCase));
        var severityLabel = hasCritical ? "CRITICAL" : "ERROR";

        var distinctScopes = entries
            .Select(item => item.Scope)
            .Where(scope => !string.IsNullOrWhiteSpace(scope))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var hasSingleSharedScope = distinctScopes.Length == 1 && entries.All(item => string.Equals(item.Scope, distinctScopes[0], StringComparison.Ordinal));
        var scope = hasSingleSharedScope ? distinctScopes[0] : null;

        var result = new DailyErrorGroup(
            SourceKind: sourceKind,
            SeverityLabel: severityLabel,
            Title: "CancellationToken errors",
            Scope: scope,
            Count: entries.Count,
            FirstSeenUtc: earliest.TimestampUtc,
            LastSeenUtc: latest.TimestampUtc,
            SampleTraceId: latestWithTrace.TraceId,
            SampleSpanId: latestWithTrace.SpanId,
            ExceptionType: includeDetails ? latest.ExceptionType : null,
            ExceptionMessage: includeDetails ? latest.ExceptionMessage : null,
            StackTrace: includeDetails ? latest.StackTrace : null,
            SampleBody: includeDetails ? latest.SampleBody : null,
            HttpMethod: includeDetails ? latest.HttpMethod : null,
            Route: includeDetails ? latest.Route : null,
            Url: includeDetails ? latest.Url : null,
            StatusCode: includeDetails ? latest.StatusCode : null);
        return result;
    }

    private static IReadOnlyList<DailyErrorGroup> BuildErrorGroups(
        List<ErrorEntry>? entries,
        bool includeDetails,
        int maxGroups)
    {
        if (entries is null || entries.Count == 0)
        {
            return [];
        }

        var result = entries
            .GroupBy(entry => (entry.SourceKind, entry.SeverityLabel, entry.Title, entry.Scope))
            .Select(group =>
            {
                var latestWithTrace = group
                    .OrderByDescending(item => item.TraceId is not null)
                    .ThenByDescending(item => item.TimestampUtc)
                    .First();
                var latest = group.OrderByDescending(item => item.TimestampUtc).First();
                var earliest = group.OrderBy(item => item.TimestampUtc).First();

                return new DailyErrorGroup(
                    SourceKind: group.Key.SourceKind,
                    SeverityLabel: group.Key.SeverityLabel,
                    Title: group.Key.Title,
                    Scope: group.Key.Scope,
                    Count: group.Count(),
                    FirstSeenUtc: earliest.TimestampUtc,
                    LastSeenUtc: latest.TimestampUtc,
                    SampleTraceId: latestWithTrace.TraceId,
                    SampleSpanId: latestWithTrace.SpanId,
                    ExceptionType: includeDetails ? latest.ExceptionType : null,
                    ExceptionMessage: includeDetails ? latest.ExceptionMessage : null,
                    StackTrace: includeDetails ? latest.StackTrace : null,
                    SampleBody: includeDetails ? latest.SampleBody : null,
                    HttpMethod: includeDetails ? latest.HttpMethod : null,
                    Route: includeDetails ? latest.Route : null,
                    Url: includeDetails ? latest.Url : null,
                    StatusCode: includeDetails ? latest.StatusCode : null);
            })
            .OrderByDescending(item => item.Count)
            .ThenByDescending(item => item.LastSeenUtc)
            .Take(maxGroups)
            .ToArray();
        return result;
    }

    private static IReadOnlyList<DailySlowdownGroup> BuildSlowdownGroups(
        List<SlowdownEntry>? entries,
        bool includeDetails,
        int maxGroups)
    {
        if (entries is null || entries.Count == 0)
        {
            return [];
        }

        var result = entries
            .GroupBy(entry => (entry.SourceKind, entry.MethodOrKind, entry.Operation))
            .Select(group =>
            {
                var durations = group.Select(item => item.DurationMs).OrderBy(value => value).ToArray();
                var average = durations.Average();
                var p95Index = (int)Math.Floor((durations.Length - 1) * 0.95);
                var p95 = durations[p95Index];
                var slowest = group.OrderByDescending(item => item.DurationMs).ThenByDescending(item => item.TimestampUtc).First();
                var latest = group.OrderByDescending(item => item.TimestampUtc).First();

                return new DailySlowdownGroup(
                    SourceKind: group.Key.SourceKind,
                    MethodOrKind: group.Key.MethodOrKind,
                    Operation: group.Key.Operation,
                    Count: durations.Length,
                    AverageDurationMs: Math.Round(average, 1),
                    P95DurationMs: Math.Round(p95, 1),
                    MaxDurationMs: Math.Round(slowest.DurationMs, 1),
                    LastSeenUtc: latest.TimestampUtc,
                    SlowestTraceId: slowest.TraceId,
                    SlowestSpanId: slowest.SpanId,
                    SampleUrl: includeDetails ? slowest.SampleUrl : null,
                    SampleStatusCode: includeDetails ? slowest.SampleStatusCode : null);
            })
            .OrderByDescending(item => item.MaxDurationMs)
            .ThenByDescending(item => item.Count)
            .Take(maxGroups)
            .ToArray();
        return result;
    }

    private static int CompareApplications(DailyApplicationDigest left, DailyApplicationDigest right)
    {
        var errorComparison = right.TotalErrors.CompareTo(left.TotalErrors);
        if (errorComparison != 0)
        {
            return errorComparison;
        }

        var slowdownComparison = right.TotalSlowdowns.CompareTo(left.TotalSlowdowns);
        if (slowdownComparison != 0)
        {
            return slowdownComparison;
        }

        var maxLeft = left.MaxDurationMs ?? 0;
        var maxRight = right.MaxDurationMs ?? 0;
        var latencyComparison = maxRight.CompareTo(maxLeft);
        if (latencyComparison != 0)
        {
            return latencyComparison;
        }

        var result = string.Compare(left.ServiceName, right.ServiceName, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static void AddErrorEntry(Dictionary<string, List<ErrorEntry>> target, string serviceName, ErrorEntry entry)
    {
        if (!target.TryGetValue(serviceName, out var list))
        {
            list = [];
            target[serviceName] = list;
        }

        list.Add(entry);
    }

    private static void AddSlowdownEntry(Dictionary<string, List<SlowdownEntry>> target, string serviceName, SlowdownEntry entry)
    {
        if (!target.TryGetValue(serviceName, out var list))
        {
            list = [];
            target[serviceName] = list;
        }

        list.Add(entry);
    }

    private static (string? ExceptionType, string? ExceptionMessage, string? StackTrace) ReadExceptionAttributes(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
        {
            return (null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(attributesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            string? exceptionType = null;
            string? exceptionMessage = null;
            string? stackTrace = null;

            if (document.RootElement.TryGetProperty("exception.type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
            {
                exceptionType = NullIfWhiteSpace(typeProp.GetString());
            }

            if (document.RootElement.TryGetProperty("exception.message", out var messageProp) && messageProp.ValueKind == JsonValueKind.String)
            {
                exceptionMessage = NullIfWhiteSpace(messageProp.GetString());
            }

            if (document.RootElement.TryGetProperty("exception.stacktrace", out var stackProp) && stackProp.ValueKind == JsonValueKind.String)
            {
                stackTrace = NullIfWhiteSpace(stackProp.GetString());
            }

            return (exceptionType, exceptionMessage, stackTrace);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static (string? ErrorType, string? UrlFull) ReadTraceContextAttributes(string? attributesJson)
    {
        if (string.IsNullOrWhiteSpace(attributesJson))
        {
            return (null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(attributesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            string? errorType = null;
            string? urlFull = null;

            if (document.RootElement.TryGetProperty("error.type", out var errorProp) && errorProp.ValueKind == JsonValueKind.String)
            {
                errorType = NullIfWhiteSpace(errorProp.GetString());
            }

            if (document.RootElement.TryGetProperty("url.full", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
            {
                urlFull = NullIfWhiteSpace(urlProp.GetString());
            }

            return (errorType, urlFull);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string ShortTypeName(string typeName)
    {
        var lastDot = typeName.LastIndexOf('.');
        var result = lastDot >= 0 && lastDot < typeName.Length - 1 ? typeName[(lastDot + 1)..] : typeName;
        return result;
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return string.Empty;
    }

    private static string FirstLine(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        var newlineIndex = trimmed.IndexOfAny(['\r', '\n']);
        var result = newlineIndex >= 0 ? trimmed[..newlineIndex].Trim() : trimmed;
        return result;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        var result = string.Concat(value.AsSpan(0, maxLength - 1), "…");
        return result;
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        var result = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return result;
    }

    private sealed record ServiceMetadataRow(string ServiceName, string? Environment, string? ServiceVersion);
    private sealed record ServiceMetadata(string? Environment, string? ServiceVersion);
    private sealed record LogRow(string ServiceName, DateTimeOffset TimestampUtc, string Name, string? ScopeName, string? Body, int? SeverityNumber, string AttributesJson, string? TraceId, string? SpanId);
    private sealed record RequestRow(string ServiceName, DateTimeOffset TimestampUtc, string Name, string? HttpMethod, string? Route, string? Url, int? StatusCode, double? DurationMs, string? TraceId, string? SpanId);
    private sealed record TraceRow(long Id, string ServiceName, DateTimeOffset TimestampUtc, string Name, string? ScopeName, string? Body, int? StatusCode, double? DurationMs, string AttributesJson, string? TraceId, string? SpanId);
    private sealed record TraceEventRow(long TraceRecordId, string Name, string AttributesJson);

    private sealed record ErrorEntry(
        string SourceKind,
        string SeverityLabel,
        string Title,
        string? Scope,
        DateTimeOffset TimestampUtc,
        string? TraceId,
        string? SpanId,
        string? ExceptionType,
        string? ExceptionMessage,
        string? StackTrace,
        string? SampleBody,
        string? HttpMethod,
        string? Route,
        string? Url,
        int? StatusCode);

    private sealed record SlowdownEntry(
        string SourceKind,
        string MethodOrKind,
        string Operation,
        double DurationMs,
        DateTimeOffset TimestampUtc,
        string? TraceId,
        string? SpanId,
        string? SampleUrl,
        int? SampleStatusCode);
}
