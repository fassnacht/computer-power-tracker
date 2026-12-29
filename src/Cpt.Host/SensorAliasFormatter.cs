using System.Text;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;

namespace Cpt.Host;

/// <summary>
/// Formats the alias-visibility section of the <c>--list-sensors</c> output (ticket #85):
/// the part-resolution table — every fixed formula part (<see cref="SensorAliases.KnownParts"/>),
/// its mapped sensor key (if any) and the part's state (<see cref="SensorAliasResolver"/>) —
/// plus the unused-sensor list (sensors that exist on this machine but map to no part:
/// "what isn't mapped isn't used"). Pure presentation logic in the inventory style of
/// <see cref="SensorTableFormatter"/> (aligned columns, two-space column separator,
/// two-space indents under the section titles, like <c>DiagnoseFormatter</c>), kept
/// separate from the host wiring so it can be unit-tested.
/// <para>
/// <b>Display only</b> — the section never warns and never logs: the single warn-once
/// channel for unresolved/mapped-absent keys is #87 (the #79 no-contradictory-advice
/// discipline). Zero aliases is a valid state (#83): every part renders
/// <c>unmapped</c> and every discovered sensor renders unused.
/// </para>
/// </summary>
public static class SensorAliasFormatter
{
    private static readonly string[] Headers = ["PART", "MAPPED KEY", "STATE"];
    private const string ColumnSeparator = "  ";
    private const string UnmappedKeyCell = "(none)";
    private const string ResolutionTitle = "Alias resolution:";
    private const string UnusedTitle = "Unused sensors (present, not mapped):";

    /// <summary>
    /// Renders the section for <paramref name="aliases"/> resolved against
    /// <paramref name="sensors"/> (the sensors the machine publishes): the resolution
    /// table (one row per known part, in <see cref="SensorAliases.KnownParts"/> order)
    /// followed by the unused-sensor keys (distinct, sorted ordinally, one per line).
    /// Values join by <see cref="Environment.NewLine"/> with no trailing newline — the
    /// caller separates the section from the sensor table.
    /// </summary>
    public static string Format(IReadOnlyDictionary<string, string> aliases, IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(sensors);

        var resolutions = SensorAliasResolver.Resolve(aliases, sensors.Select(sensor => sensor.Key).ToList());

        var rows = resolutions
            .Select(resolution => new[]
            {
                resolution.Part,
                resolution.MappedKey ?? UnmappedKeyCell,
                StateText(resolution.State),
            })
            .ToList();

        var widths = new int[Headers.Length];
        for (var column = 0; column < Headers.Length; column++)
        {
            widths[column] = Math.Max(
                Headers[column].Length,
                rows.Max(row => row[column].Length));
        }

        var lines = new List<string> { ResolutionTitle, RenderRow(Headers, widths) };
        foreach (var row in rows)
        {
            lines.Add(RenderRow(row, widths));
        }

        // Unused sensors: keys that EXIST on this machine but map to no part (the
        // maintainer ruling — what isn't mapped isn't used). Distinct + ordinal so the
        // list never repeats a key (duplicate keys are warned about elsewhere) and the
        // order never depends on collector registration.
        var unusedKeys = sensors
            .Select(sensor => sensor.Key)
            .Where(key => !aliases.ContainsKey(key))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        lines.Add(string.Empty);
        lines.Add(UnusedTitle);
        if (unusedKeys.Count == 0)
        {
            lines.Add("  none");
        }
        else
        {
            foreach (var key in unusedKeys)
            {
                lines.Add($"  {key}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string RenderRow(IReadOnlyList<string> cells, int[] widths)
    {
        var builder = new StringBuilder();
        builder.Append("  "); // the section indents under its title (DiagnoseFormatter style)
        for (var column = 0; column < cells.Count; column++)
        {
            if (column > 0)
            {
                builder.Append(ColumnSeparator);
            }

            builder.Append(cells[column]);
            if (column < cells.Count - 1)
            {
                builder.Append(' ', widths[column] - cells[column].Length);
            }
        }

        return builder.ToString();
    }

    private static string StateText(SensorAliasPartState state) => state switch
    {
        SensorAliasPartState.MappedPresent => "mapped + present",
        SensorAliasPartState.MappedAbsent => "mapped + absent",
        SensorAliasPartState.Unmapped => "unmapped",
        _ => state.ToString(),
    };
}
