using System.Data;
using System.Diagnostics;

namespace BlazorTelemetry.Client;

public sealed class EntityFrameworkInstrumentationOptions
{
    public bool CaptureDatabaseStatements { get; set; }
    public int MaximumAttributeLength { get; set; } = 2048;
    public Func<string?, IDbCommand, bool>? Filter { get; set; }
    public Action<Activity, IDbCommand>? EnrichWithIDbCommand { get; set; }
}
