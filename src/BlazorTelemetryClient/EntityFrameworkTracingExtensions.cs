using OpenTelemetry.Trace;

namespace BlazorTelemetry.Client;

public static class EntityFrameworkTracingExtensions
{
    public static TracerProviderBuilder AddBlazorTelemetryEntityFrameworkInstrumentation(
        this TracerProviderBuilder builder,
        Action<EntityFrameworkInstrumentationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = new EntityFrameworkInstrumentationOptions();
        configure?.Invoke(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumAttributeLength);
        return builder.AddSource(EntityFrameworkTelemetryEnricher.ACTIVITY_SOURCE_NAME)
            .AddInstrumentation(() => new EntityFrameworkCommandListener(options));
    }
}
