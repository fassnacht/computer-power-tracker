using System.Globalization;
using System.Text;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Renders a <see cref="DiagnoseReport"/> as human-readable text for the <c>--diagnose</c>
/// output (ticket #46): header, platform line, one block per section (verdict + aligned
/// source lines), the would-publish dry-run block and the coverage note. Pure presentation
/// logic, kept separate from the runner and the host wiring so it can be unit-tested — the
/// same split as <see cref="SensorTableFormatter"/> (whose alignment style this follows:
/// padded columns, two-space indents, invariant culture).
/// </summary>
public static class DiagnoseFormatter
{
    private const string HeaderTitle = "computer-power-tracker — power source diagnostics";
    private const int StatusColumnWidth = 15; // "NOT COLLECTED" (14) + one separating space
    private const int MinNameColumnWidth = 12;

    private const string CoverageNote = """
        Directly measured: every sensor key above is backed by a hardware sensor or counter
        on this machine — with derivation caveats: RAPL power is an energy-counter delta over
        the sampling interval (not a direct watt reading); the macOS cpu/gpu keys are
        powermetrics energy-model estimates (SoC subsystem estimates, not metrology), and the
        macOS system-power key reads AppleSmartBattery PMU telemetry — wall input or battery
        discharge — under an empirical consistency check (#53/#118).
        Not measured: the overall power draw is a fixed formula — the ONE sensor mapped to
        each formula part (the aliases config) divided by the VRM efficiency, plus fixed
        watts for components without sensors (RAM, storage, fans, USB) — published as
        calculated.system.overall once the mandatory cpu_power part resolves (#87/#116 —
        an unresolved OPTIONAL part is excluded from the sum instead of blocking). This
        diagnosis is config-free by design (#46): no alias resolution is shown here, and
        no estimated values are part of this report — --list-sensors shows the full
        alias view.
        Note: this diagnosis verifies readability only; it reports no sample values.
        The dry-run keys assume the default collector.components toggles — non-default
        toggles can suppress individual keys.
        """;

    /// <summary>Renders the full report (header → sections → would-publish → coverage).</summary>
    public static string Format(DiagnoseReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var lines = new List<string>
        {
            HeaderTitle,
            new string('=', HeaderTitle.Length),
            string.Empty,
            $"Platform: {report.Platform}",
        };

        foreach (var section in report.Sections)
        {
            lines.Add(string.Empty);
            lines.Add(section.Title);
            lines.Add($"  {section.Verdict}");
            foreach (var line in FormatSources(section))
            {
                lines.Add(line);
            }
        }

        lines.Add(string.Empty);
        lines.Add("Would publish (power sensors — dry run)");
        lines.AddRange(FormatWouldPublish(report));

        lines.Add(string.Empty);
        lines.Add("Coverage");
        foreach (var coverageLine in CoverageNote.Split('\n'))
        {
            lines.Add($"  {coverageLine}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Source lines: <c>name (padded) STATUS (padded) detail → keys</c>. The name column
    /// width adapts per section (longest name, minimum width); the status column is fixed.
    /// Empty details leave no trailing separator.
    /// </summary>
    private static IEnumerable<string> FormatSources(DiagnoseSection section)
    {
        if (section.Sources.Count == 0)
        {
            yield break;
        }

        var nameWidth = Math.Max(
            MinNameColumnWidth,
            section.Sources.Max(source => source.Name.Length));

        foreach (var source in section.Sources)
        {
            var builder = new StringBuilder();
            builder.Append("  ").Append(source.Name.PadRight(nameWidth)).Append(' ')
                .Append(StatusText(source.Status).PadRight(StatusColumnWidth));

            if (!string.IsNullOrWhiteSpace(source.Detail))
            {
                builder.Append(source.Detail);
                if (source.Keys.Count > 0)
                {
                    builder.Append("   ");
                }
            }

            if (source.Keys.Count > 0)
            {
                builder.Append('→').Append(' ').Append(string.Join(", ", source.Keys));
            }

            yield return builder.ToString().TrimEnd();
        }
    }

    private static IEnumerable<string> FormatWouldPublish(DiagnoseReport report)
    {
        if (report.WouldPublishKeys.Count > 0)
        {
            yield return $"  {report.WouldPublishKeys.Count.ToString(CultureInfo.InvariantCulture)} power sensor(s):";
            foreach (var key in report.WouldPublishKeys)
            {
                yield return $"    {key}";
            }

            yield break;
        }

        yield return "  none — no readable power source found on this machine.";

        // Script- and user-friendly hint: sources that EXIST but could not be read point at
        // permissions/driver support — the "did nothing" confusion ticket #46 exists to end.
        var blockedCount = report.Sections
            .SelectMany(section => section.Sources)
            .Count(source => source.Status == DiagnoseSourceStatus.PresentNotReadable);
        if (blockedCount > 0)
        {
            yield return $"  hint: {blockedCount.ToString(CultureInfo.InvariantCulture)} source(s) exist but could not be read — " +
                "permissions (try elevated privileges) or driver support may be the blocker.";
        }
    }

    private static string StatusText(DiagnoseSourceStatus status) => status switch
    {
        DiagnoseSourceStatus.Readable => "READABLE",
        DiagnoseSourceStatus.PresentNotReadable => "NOT READABLE",
        DiagnoseSourceStatus.PresentNotCollected => "NOT COLLECTED",
        DiagnoseSourceStatus.Unavailable => "UNAVAILABLE",
        DiagnoseSourceStatus.Absent => "ABSENT",
        _ => status.ToString().ToUpperInvariant(),
    };
}
