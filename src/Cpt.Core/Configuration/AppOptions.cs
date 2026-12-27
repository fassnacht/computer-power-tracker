namespace Cpt.Core.Configuration;

/// <summary>
/// Root of the application configuration (see config.example.yaml for the schema).
/// Missing keys fall back to the built-in defaults defined by the option POCOs.
/// </summary>
public sealed class AppOptions
{
    /// <summary>MQTT broker connection and publication settings.</summary>
    public MqttOptions Mqtt { get; set; } = new();

    /// <summary>Sensor collection settings (interval, component toggles, filters).</summary>
    public CollectorOptions Collector { get; set; } = new();

    /// <summary>Total power estimation settings (loss model).</summary>
    public EstimationOptions Estimation { get; set; } = new();

    /// <summary>Logging settings.</summary>
    public LoggingOptions Logging { get; set; } = new();

    /// <summary>
    /// Copies the configuration sections from <paramref name="source"/> into this instance.
    /// The host uses this to seed the <c>IOptions&lt;AppOptions&gt;</c> instance from the
    /// configuration that was loaded (and validated) at startup.
    /// </summary>
    public void CopyFrom(AppOptions source)
    {
        ArgumentNullException.ThrowIfNull(source);

        Mqtt = source.Mqtt;
        Collector = source.Collector;
        Estimation = source.Estimation;
        Logging = source.Logging;
    }
}
