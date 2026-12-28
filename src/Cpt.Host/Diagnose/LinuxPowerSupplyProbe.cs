using Cpt.Collectors.Linux;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Battery / power-supply presence section for the Linux diagnose report (ticket #46 —
/// informational): checks <c>/sys/class/power_supply</c> for battery devices (entries whose
/// <c>type</c> file reads "Battery" — the sysfs convention; adapter/USB entries are ignored).
/// The product does not collect power-supply sensors; the section exists so the report can
/// say "a battery IS here, we just don't watch it" instead of leaving the user guessing.
/// All reads go through <see cref="SysFsReader"/> (never throws).
/// </summary>
public sealed class LinuxPowerSupplyProbe : IDiagnoseProbe
{
    private const string PowerSupplyClassPath = "class/power_supply";
    private const string BatteryType = "Battery";

    private readonly SysFsReader _sysfs;

    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    public LinuxPowerSupplyProbe(SysFsReader sysfs)
    {
        ArgumentNullException.ThrowIfNull(sysfs);
        _sysfs = sysfs;
    }

    /// <inheritdoc />
    public string SectionTitle => "Battery / power supply (informational)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var entries = _sysfs.ListDirectory(PowerSupplyClassPath);
        if (entries is null)
        {
            return Task.FromResult<DiagnoseSection>(new DiagnoseSection(
                SectionTitle,
                $"/sys/{PowerSupplyClassPath} not found — no power-supply interface (servers/desktops without a battery; informational only).",
                []));
        }

        var batteries = new List<string>();
        foreach (var entry in entries) // ordinal-sorted → stable order
        {
            var type = _sysfs.ReadFileText(Path.Combine(PowerSupplyClassPath, entry, "type"))?.Trim();
            if (string.Equals(type, BatteryType, StringComparison.OrdinalIgnoreCase))
            {
                batteries.Add(entry);
            }
        }

        if (batteries.Count == 0)
        {
            return Task.FromResult(new DiagnoseSection(
                SectionTitle,
                $"{PowerSupplyClassPath}: no battery device (informational only — the product does not collect power-supply sensors).",
                []));
        }

        var source = new DiagnoseSource(
            string.Join(", ", batteries),
            DiagnoseSourceStatus.PresentNotCollected,
            "battery present — informational only (the product does not collect power-supply sensors).",
            []);

        return Task.FromResult(new DiagnoseSection(
            SectionTitle,
            $"{PowerSupplyClassPath}: {batteries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)} battery device(s) present — informational only.",
            [source]));
    }
}
