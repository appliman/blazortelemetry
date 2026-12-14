using BlazorTelemetry.Core;
using BlazorTelemetry.Host.Contracts.Models.Metrics;
using BlazorTelemetry.Host.Contracts.Results;
using BlazorTelemetry.Sqlite;
using ChannelMediator;
using Microsoft.EntityFrameworkCore;

namespace BlazorTelemetry.Host.Handlers.Metrics;

internal sealed class GetMetricCatalogRequestHandler(
    IDbContextFactory<TelemetryDbContext> contextFactory,
    BlazorTelemetryOptions options,
    ILogger<GetMetricCatalogRequestHandler> logger) : IRequestHandler<GetMetricCatalogRequest, QueryResult<MetricCatalogPage>>
{
    public async Task<QueryResult<MetricCatalogPage>> Handle(GetMetricCatalogRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var data = await GetMetricCatalog(request, cancellationToken);
            var result = new QueryResult<MetricCatalogPage> { Data = data };
            return result;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "GetMetricCatalog failed.");
            var result = new QueryResult<MetricCatalogPage>
            {
                BrokenRules = [new BrokenRule("storage_error", string.Empty, "The operation failed.")]
            };
            return result;
        }
    }

    private async Task<MetricCatalogPage> GetMetricCatalog(GetMetricCatalogRequest request, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var fromUtc = request.FromUtc;
        var toUtc = request.ToUtc;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName) ? null : request.ServiceName.Trim();
        var search = string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim();

        var filtered = context.TelemetryMetrics.AsNoTracking()
            .Where(metric => metric.TimestampUtc >= fromUtc && metric.TimestampUtc <= toUtc);

        if (serviceName is not null)
        {
            filtered = filtered.Where(metric => metric.Resource.ServiceName == serviceName);
        }

        if (search is not null)
        {
            filtered = filtered.Where(metric => metric.Name.Contains(search)
                || (metric.Body != null && metric.Body.Contains(search))
                || (metric.ScopeName != null && metric.ScopeName.Contains(search))
                || metric.AttributesJson.Contains(search));
        }

        var totalSamples = await filtered.CountAsync(cancellationToken);
        if (totalSamples == 0)
        {
            return new MetricCatalogPage([], 0, false);
        }

        var allLatestIds = await filtered
            .GroupBy(metric => new { metric.Resource.ServiceName, metric.ScopeName, metric.Name })
            .Select(group => group.Max(metric => metric.Id))
            .ToListAsync(cancellationToken);

        if (allLatestIds.Count == 0)
        {
            return new MetricCatalogPage([], totalSamples, false);
        }

        var maxInstruments = Math.Clamp(options.MaximumQueryRows, 1, 500);
        var isTruncated = allLatestIds.Count > maxInstruments;
        var selectedIds = isTruncated ? allLatestIds.Take(maxInstruments).ToArray() : allLatestIds.ToArray();

        var latestSamples = new List<TelemetryItem>(selectedIds.Length);
        foreach (var chunk in selectedIds.Chunk(500))
        {
            var chunkItems = await context.QueryTelemetry(TelemetryKind.Metric)
                .Where(item => chunk.Contains(item.Id))
                .ToListAsync(cancellationToken);
            latestSamples.AddRange(chunkItems);
        }

        var serviceByResourceId = await BuildResourceServiceMap(context, serviceName, cancellationToken);
        var bucketCount = Math.Clamp(request.BucketCount, 1, 60);
        var bucketBounds = BuildBucketBounds(fromUtc, toUtc, bucketCount);

        var discoveredNames = latestSamples.Select(sample => sample.Name).Distinct(StringComparer.Ordinal).ToArray();
        var bucketBaseQuery = filtered.Where(metric => metric.NumericValue.HasValue);
        if (isTruncated || search is not null)
        {
            bucketBaseQuery = bucketBaseQuery.Where(metric => discoveredNames.Contains(metric.Name));
        }

        var bucketAggregatesByInstrument = new Dictionary<(string Service, string Scope, string Name), List<IndexedBucketAggregate>>();

        for (var bucketIndex = 0; bucketIndex < bucketBounds.Count; bucketIndex++)
        {
            var (bucketStart, bucketEnd, isLastBucket) = bucketBounds[bucketIndex];
            var rows = await bucketBaseQuery
                .Where(metric => metric.TimestampUtc >= bucketStart
                    && (isLastBucket ? metric.TimestampUtc <= bucketEnd : metric.TimestampUtc < bucketEnd))
                .GroupBy(metric => new { metric.ResourceId, metric.ScopeName, metric.Name, metric.AttributesJson })
                .Select(group => new BucketSeriesAggregate(
                    group.Key.ResourceId,
                    group.Key.ScopeName,
                    group.Key.Name,
                    group.Key.AttributesJson,
                    group.Min(metric => metric.NumericValue!.Value),
                    group.Max(metric => metric.NumericValue!.Value),
                    group.Average(metric => metric.NumericValue!.Value),
                    group.Sum(metric => metric.NumericValue!.Value),
                    group.Count()))
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                if (!serviceByResourceId.TryGetValue(row.ResourceId, out var rowService))
                {
                    continue;
                }

                var key = (rowService, row.ScopeName ?? string.Empty, row.Name);
                if (!bucketAggregatesByInstrument.TryGetValue(key, out var list))
                {
                    list = [];
                    bucketAggregatesByInstrument[key] = list;
                }

                list.Add(new IndexedBucketAggregate(bucketIndex, row));
            }
        }

        var instruments = new List<MetricCatalogInstrument>(latestSamples.Count);
        foreach (var sample in latestSamples
            .OrderBy(item => item.ServiceName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.ScopeName ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            var chartKind = MetricMiniChart.ClassifyKind(sample);
            var key = (sample.ServiceName, sample.ScopeName ?? string.Empty, sample.Name);
            bucketAggregatesByInstrument.TryGetValue(key, out var rows);

            var buckets = chartKind == MetricChartKind.Bar
                ? BuildBarBuckets(rows, sample, fromUtc, bucketCount)
                : BuildAreaBuckets(rows, sample, fromUtc, toUtc, bucketCount);

            instruments.Add(new MetricCatalogInstrument(sample, chartKind, buckets));
        }

        var result = new MetricCatalogPage(instruments, totalSamples, isTruncated);
        return result;
    }

    private static async Task<Dictionary<long, string>> BuildResourceServiceMap(
        TelemetryDbContext context,
        string? serviceName,
        CancellationToken cancellationToken)
    {
        var resourcesQuery = context.TelemetryResources.AsNoTracking();
        if (serviceName is not null)
        {
            resourcesQuery = resourcesQuery.Where(resource => resource.ServiceName == serviceName);
        }

        var resources = await resourcesQuery
            .Select(resource => new { resource.Id, resource.ServiceName })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<long, string>(resources.Count);
        foreach (var resource in resources)
        {
            result[resource.Id] = resource.ServiceName;
        }

        return result;
    }

    private static List<(DateTimeOffset Start, DateTimeOffset End, bool IsLast)> BuildBucketBounds(
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        int bucketCount)
    {
        if (toUtc <= fromUtc || bucketCount <= 1)
        {
            return [(fromUtc, toUtc, true)];
        }

        var durationTicks = (toUtc - fromUtc).Ticks;
        var bounds = new List<(DateTimeOffset Start, DateTimeOffset End, bool IsLast)>(bucketCount);

        for (var index = 0; index < bucketCount; index++)
        {
            var start = fromUtc.AddTicks(durationTicks * index / bucketCount);
            var isLast = index == bucketCount - 1;
            var end = isLast ? toUtc : fromUtc.AddTicks(durationTicks * (index + 1) / bucketCount);
            bounds.Add((start, end, isLast));
        }

        return bounds;
    }

    private static double?[] BuildBarBuckets(
        List<IndexedBucketAggregate>? rows,
        TelemetryItem latestSample,
        DateTimeOffset fromUtc,
        int bucketCount)
    {
        var buckets = new double?[bucketCount];
        if (rows is null || rows.Count == 0)
        {
            return buckets;
        }

        var isDelta = MetricCounter.IsDelta(latestSample);
        var startedInWindow = latestSample.StartTimeUtc is DateTimeOffset startUtc && startUtc >= fromUtc;

        foreach (var series in rows.GroupBy(entry => (entry.Row.ResourceId, entry.Row.AttributesJson)))
        {
            double? previousMax = null;
            foreach (var entry in series.OrderBy(item => item.BucketIndex))
            {
                var row = entry.Row;
                double contribution;

                if (isDelta)
                {
                    contribution = double.IsFinite(row.SumValue) ? Math.Max(0d, row.SumValue) : 0d;
                }
                else if (previousMax is null)
                {
                    if (row.Count >= 2)
                    {
                        contribution = Math.Max(0d, row.MaxValue - row.MinValue);
                    }
                    else if (startedInWindow)
                    {
                        contribution = Math.Max(0d, row.MaxValue);
                    }
                    else
                    {
                        contribution = 0d;
                    }

                    previousMax = row.MaxValue;
                }
                else
                {
                    contribution = row.MaxValue >= previousMax.Value
                        ? row.MaxValue - previousMax.Value
                        : Math.Max(0d, row.MaxValue);
                    previousMax = row.MaxValue;
                }

                if (double.IsFinite(contribution))
                {
                    buckets[entry.BucketIndex] = (buckets[entry.BucketIndex] ?? 0d) + contribution;
                }
            }
        }

        return buckets;
    }

    private static double?[] BuildAreaBuckets(
        List<IndexedBucketAggregate>? rows,
        TelemetryItem latestSample,
        DateTimeOffset fromUtc,
        DateTimeOffset toUtc,
        int bucketCount)
    {
        var buckets = new double?[bucketCount];
        if (rows is not null && rows.Count > 0)
        {
            foreach (var series in rows.GroupBy(entry => (entry.Row.ResourceId, entry.Row.AttributesJson)))
            {
                var ordered = series.OrderBy(item => item.BucketIndex).ToArray();
                var firstBucket = ordered[0].BucketIndex;
                var lastBucket = ordered[^1].BucketIndex;
                var valuesByBucket = new Dictionary<int, double>(ordered.Length);
                foreach (var entry in ordered)
                {
                    if (double.IsFinite(entry.Row.AvgValue))
                    {
                        valuesByBucket[entry.BucketIndex] = entry.Row.AvgValue;
                    }
                }

                double? lastValue = null;
                for (var bucketIndex = firstBucket; bucketIndex <= lastBucket; bucketIndex++)
                {
                    if (valuesByBucket.TryGetValue(bucketIndex, out var currentValue))
                    {
                        lastValue = currentValue;
                    }

                    if (lastValue.HasValue)
                    {
                        buckets[bucketIndex] = (buckets[bucketIndex] ?? 0d) + lastValue.Value;
                    }
                }
            }
        }

        var hasAnyValue = false;
        foreach (var value in buckets)
        {
            if (value.HasValue)
            {
                hasAnyValue = true;
                break;
            }
        }

        if (!hasAnyValue && latestSample.NumericValue is double fallbackValue && double.IsFinite(fallbackValue))
        {
            var bucketIndex = ResolveBucketIndex(latestSample.TimestampUtc, fromUtc, toUtc, bucketCount);
            buckets[bucketIndex] = fallbackValue;
        }

        return buckets;
    }

    private static int ResolveBucketIndex(DateTimeOffset timestampUtc, DateTimeOffset fromUtc, DateTimeOffset toUtc, int bucketCount)
    {
        if (toUtc <= fromUtc || bucketCount <= 1)
        {
            return 0;
        }

        var ratio = (timestampUtc - fromUtc).TotalMilliseconds / (toUtc - fromUtc).TotalMilliseconds;
        var index = (int)Math.Floor(ratio * bucketCount);
        var result = Math.Clamp(index, 0, bucketCount - 1);
        return result;
    }

    private sealed record BucketSeriesAggregate(
        long ResourceId,
        string? ScopeName,
        string Name,
        string AttributesJson,
        double MinValue,
        double MaxValue,
        double AvgValue,
        double SumValue,
        int Count);

    private sealed record IndexedBucketAggregate(int BucketIndex, BucketSeriesAggregate Row);
}
