using System.Globalization;
using System.Text;
using Cpt.Core.Sensors;

namespace Cpt.Host;

/// <summary>
/// Formats sensors as a human-friendly, aligned ASCII table for the <c>--list-sensors</c>
/// output (columns: key, component group, type, value, unit, name). Pure presentation logic,
/// kept separate from the host wiring so it can be unit-tested.
/// </summary>
public static class SensorTableFormatter
{
    private static readonly string[] Headers = ["KEY", "COMPONENT", "TYPE", "VALUE", "UNIT", "NAME"];
    private const string ColumnSeparator = "  ";

    /// <summary>
    /// Renders <paramref name="sensors"/> as an aligned table (one header row + one row per
    /// sensor). Values use the invariant culture, rounded to 2 decimals with trailing zeros
    /// trimmed (e.g. <c>1200</c>, <c>12.12</c>).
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

        var builder = new StringBuilder();
        AppendRow(builder, Headers, widths);
        foreach (var row in rows)
        {
            AppendRow(builder, row, widths);
        }

        return builder.ToString();
    }

    private static void AppendRow(StringBuilder builder, IReadOnlyList<string> cells, int[] widths)
    {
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

        builder.AppendLine();
    }

    private static string FormatValue(double value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture);
}
