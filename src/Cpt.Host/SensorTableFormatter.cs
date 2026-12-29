using System.Globalization;
using System.Text;
using Cpt.Core.Sensors;

namespace Cpt.Host;

/// <summary>
/// Formats sensors as a human-friendly, aligned ASCII table for the <c>--list-sensors</c>
/// output and the sampling loop's cycle table (columns: key, component group, type,
/// kind, value, unit, name). Pure presentation logic, kept separate from the host wiring
/// so it can be unit-tested. Ticket #88: the KIND column carries the sensor's ORIGIN
/// (<see cref="SensorKind"/> — hardware / calculated / estimated, lower-cased like the
/// TYPE column's quantity), so every sensor row says how its value came to be.
/// </summary>
public static class SensorTableFormatter
{
    private static readonly string[] Headers = ["KEY", "COMPONENT", "TYPE", "KIND", "VALUE", "UNIT", "NAME"];
    private const string ColumnSeparator = "  ";

    /// <summary>
    /// Renders <paramref name="sensors"/> as an aligned table (one header row + one row per
    /// sensor, joined by <see cref="Environment.NewLine"/>; no trailing newline). Values use
    /// the invariant culture, rounded to 2 decimals with trailing zeros trimmed
    /// (e.g. <c>1200</c>, <c>12.12</c>); negative zero renders as <c>0</c>.
    /// </summary>
    /// <returns>The table text; empty when <paramref name="sensors"/> is empty.</returns>
    public static string Format(IReadOnlyList<HardwareSensor> sensors)
    {
        ArgumentNullException.ThrowIfNull(sensors);

        if (sensors.Count == 0)
        {
            return string.Empty;
        }

        var rows = sensors
            .Select(s => new[]
            {
                s.Key,
                s.Component.ToKey(),
                s.Type.ToString().ToLowerInvariant(),
                s.Kind.ToString().ToLowerInvariant(),
                FormatValue(s.Value),
                s.Unit,
                s.Name,
            })
            .ToList();

        var widths = new int[Headers.Length];
        for (var column = 0; column < Headers.Length; column++)
        {
            widths[column] = Math.Max(
                Headers[column].Length,
                rows.Max(row => row[column].Length));
        }

        var lines = new List<string>(rows.Count + 1) { RenderRow(Headers, widths) };
        foreach (var row in rows)
        {
            lines.Add(RenderRow(row, widths));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string RenderRow(IReadOnlyList<string> cells, int[] widths)
    {
        var builder = new StringBuilder();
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

    /// <summary>
    /// Renders a sensor value for both the table and the worker's per-sensor debug lines:
    /// invariant culture, rounded to 2 decimals with trailing zeros trimmed (e.g. <c>1200</c>,
    /// <c>12.12</c>); negative zero renders as <c>0</c>. Shared so the two output paths can
    /// never diverge (internal — see <c>SamplingWorker</c>).
    /// </summary>
    internal static string FormatValue(double value)
    {
        var rounded = Math.Round(value, 2, MidpointRounding.AwayFromZero);
        if (rounded == 0.0)
        {
            rounded = 0.0; // normalize negative zero (-0.004 must render as "0", not "-0")
        }

        return rounded.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
