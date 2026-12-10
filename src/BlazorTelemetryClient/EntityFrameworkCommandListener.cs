using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BlazorTelemetry.Client;

internal sealed class EntityFrameworkCommandListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly EntityFrameworkInstrumentationOptions _options;
    private readonly ActivitySource _source = new(EntityFrameworkTelemetryEnricher.ACTIVITY_SOURCE_NAME);
    private readonly ConcurrentDictionary<Guid, Activity> _commands = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly IDisposable _allListeners;
    private volatile bool _disposed;

    public EntityFrameworkCommandListener(EntityFrameworkInstrumentationOptions options)
    {
        _options = options;
        _allListeners = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.EntityFrameworkCore")
        {
            lock (_subscriptions)
            {
                if (!_disposed)
                {
                    _subscriptions.Add(listener.Subscribe(this, IsCommandEvent));
                }
            }
        }
    }

    public void OnNext(KeyValuePair<string, object?> diagnostic)
    {
        if (_disposed || diagnostic.Value is not CommandEventData data)
        {
            return;
        }

        if (diagnostic.Key == RelationalEventId.CommandExecuting.Name)
        {
            StartCommand(data);
        }
        else if (_commands.TryRemove(data.CommandId, out var activity))
        {
            if (data is CommandErrorEventData failure)
            {
                activity.SetStatus(ActivityStatusCode.Error);
                activity.SetTag("error.type", failure.Exception.GetType().FullName);
            }
            activity.Stop();
        }
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        lock (_subscriptions)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        _allListeners.Dispose();
        foreach (var subscription in _subscriptions)
        {
            subscription.Dispose();
        }
        foreach (var id in _commands.Keys)
        {
            if (_commands.TryRemove(id, out var activity))
            {
                activity.Stop();
            }
        }
        _source.Dispose();
    }

    private static bool IsCommandEvent(string name)
    {
        return name == RelationalEventId.CommandExecuting.Name || name == RelationalEventId.CommandExecuted.Name
            || name == RelationalEventId.CommandError.Name || name == RelationalEventId.CommandCanceled.Name;
    }

    private void StartCommand(CommandEventData data)
    {
        if (!_source.HasListeners())
        {
            return;
        }
        var provider = data.Context?.Database.ProviderName;
        Activity? activity = null;
        try
        {
            if (_options.Filter?.Invoke(provider, data.Command) == false)
            {
                return;
            }

            var operation = GetOperation(data.Command.CommandText);
            activity = _source.StartActivity(operation, ActivityKind.Client);
            if (activity is null)
            {
                return;
            }

            if (activity.IsAllDataRequested)
            {
                var system = provider switch
                {
                    "Microsoft.EntityFrameworkCore.Sqlite" => "sqlite",
                    "Microsoft.EntityFrameworkCore.SqlServer" => "microsoft.sql_server",
                    "Npgsql.EntityFrameworkCore.PostgreSQL" => "postgresql",
                    "Pomelo.EntityFrameworkCore.MySql" or "MySql.EntityFrameworkCore" => "mysql",
                    "Oracle.EntityFrameworkCore" => "oracle.db",
                    _ => provider
                };
                activity.SetTag("db.system.name", system);
                activity.SetTag("db.namespace", data.Command.Connection?.Database);
                activity.SetTag("db.operation.name", operation);
                EntityFrameworkTelemetryEnricher.Enrich(activity, data.Command);
                if (_options.CaptureDatabaseStatements)
                {
                    var sql = data.Command.CommandText;
                    activity.SetTag("db.query.text", sql[..Math.Min(sql.Length, _options.MaximumAttributeLength)]);
                }
                _options.EnrichWithIDbCommand?.Invoke(activity, data.Command);
            }

            if (!_commands.TryAdd(data.CommandId, activity))
            {
                activity.Stop();
            }
            else if (_disposed && _commands.TryRemove(data.CommandId, out var pending))
            {
                pending.Stop();
            }
        }
        catch (Exception)
        {
            // A telemetry callback must not interrupt the application's database operation.
            activity?.Stop();
        }
    }

    private static string GetOperation(string sql)
    {
        var text = sql.AsSpan().TrimStart();
        var length = 0;
        while (length < text.Length && char.IsAsciiLetter(text[length]))
        {
            length++;
        }
        if (length is 0 or > 10)
        {
            return "DB command";
        }
        var token = text[..length].ToString().ToUpperInvariant();
        return token switch
        {
            "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "MERGE" or "UPSERT"
                or "CREATE" or "ALTER" or "DROP" or "PRAGMA" or "WITH" or "CALL" or "EXEC" => token,
            _ => "DB command"
        };
    }
}
