using Cpt.Core.Sensors;
using Cpt.Host;

namespace Cpt.Tests;

/// <summary>
/// The alias-visibility section of <c>--list-sensors</c> (ticket #85): the part-
/// resolution table (mapped key + present/absent/unmapped state per known part) and
/// the unused-sensor list, in the inventory style. Display only — the pins include
/// the no-warning-text assertion (the single warn-once channel is #87).
/// </summary>
public class SensorAliasFormatterTests
{
    // Fake-hardware-shaped keys (FakeHardwareCollector's table) — deterministic,
    // stable output, no hardware involved.
    private const string CpuPackageKey = "cpu-0.package_power0";
    private const string GpuCoreKey = "gpu-0.core_power";
    private const string NvmeKey = "storage-0.nvme0_power";

    private static HardwareSensor Sensor(string key) => new()
    {
        Key = key,
        Component = key.StartsWith("cpu", StringComparison.Ordinal) ? ComponentGroup.Cpu
            : key.StartsWith("gpu", StringComparison.Ordinal) ? ComponentGroup.Gpu
            : ComponentGroup.Storage,
        Type = SensorType.Power,
        Value = 1.0,
        Name = key,
    };

    private static Dictionary<string, string> Aliases(params (string Key, string Part)[] pairs)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, part) in pairs)
        {
            aliases[key] = part;
        }

        return aliases;
    }

    private static string[] Lines(string section) =>
        section.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();

    [Fact]
    public void Format_MappedPresentPart_ShowsTheKeyAndTheState()
    {
        var section = SensorAliasFormatter.Format(
            Aliases((CpuPackageKey, "cpu_power")),
            [Sensor(CpuPackageKey), Sensor(GpuCoreKey)]);

        var lines = Lines(section);

        // The resolution table: title, header, one row per known part.
        Assert.Equal("Alias resolution:", lines[0]);
        Assert.Contains("PART", lines[1]);
        Assert.Contains("MAPPED KEY", lines[1]);
        Assert.Contains("STATE", lines[1]);

        // The mapped + present row names the part, the key and the state ...
        Assert.Contains(lines, line => line.Contains("cpu_power", StringComparison.Ordinal)
            && line.Contains(CpuPackageKey, StringComparison.Ordinal)
            && line.Contains("mapped + present", StringComparison.Ordinal));
        // ... and the unmapped part renders its row too (nothing mapped to it).
        Assert.Contains(lines, line => line.Contains("gpu_power", StringComparison.Ordinal)
            && line.Contains("(none)", StringComparison.Ordinal)
            && line.Contains("unmapped", StringComparison.Ordinal));
    }

    [Fact]
    public void Format_MappedAbsentPart_ShowsTheAbsentState()
    {
        // The config maps gpu-0.core_power, but this machine does not publish it.
        var section = SensorAliasFormatter.Format(
            Aliases((GpuCoreKey, "gpu_power")),
            [Sensor(CpuPackageKey)]);

        var lines = Lines(section);
        Assert.Contains(lines, line => line.Contains("gpu_power", StringComparison.Ordinal)
            && line.Contains(GpuCoreKey, StringComparison.Ordinal)
            && line.Contains("mapped + absent", StringComparison.Ordinal));
    }

    [Fact]
    public void Format_ZeroAliases_EveryPartUnmappedAndEverySensorUnused()
    {
        // The valid #83 state: no aliases configured — everything renders unmapped
        // and every discovered sensor renders unused.
        var sensors = new[] { Sensor(CpuPackageKey), Sensor(GpuCoreKey), Sensor(NvmeKey) };
        var section = SensorAliasFormatter.Format(new Dictionary<string, string>(StringComparer.Ordinal), sensors);
        var lines = Lines(section);

        // Two part rows, both unmapped with no mapped key.
        Assert.Equal(2, lines.Count(line => line.Contains("(none)", StringComparison.Ordinal)));
        Assert.Equal(2, lines.Count(line => line.Contains("unmapped", StringComparison.Ordinal)));

        // Every sensor is unused — listed under the unused title, indented, sorted.
        var unusedIndex = Array.IndexOf(lines, "Unused sensors (present, not mapped):");
        Assert.True(unusedIndex >= 0);
        Assert.Equal(
            new[] { $"  {CpuPackageKey}", $"  {GpuCoreKey}", $"  {NvmeKey}" },
            lines.Skip(unusedIndex + 1).Take(3));
    }

    [Fact]
    public void Format_UnusedSensors_AreListedSortedAndIndented()
    {
        // Only the cpu package sensor is mapped — the rest exist but are unused
        // ("what isn't mapped isn't used"), listed ordinally, one per indented line.
        var sensors = new[] { Sensor(NvmeKey), Sensor(GpuCoreKey), Sensor(CpuPackageKey) }; // unsorted input
        var section = SensorAliasFormatter.Format(Aliases((CpuPackageKey, "cpu_power")), sensors);
        var lines = Lines(section);

        var unusedIndex = Array.IndexOf(lines, "Unused sensors (present, not mapped):");
        Assert.True(unusedIndex >= 0);
        Assert.Equal(
            new[] { $"  {GpuCoreKey}", $"  {NvmeKey}" }, // ordinal: gpu- < storage-
            lines.Skip(unusedIndex + 1).Take(2));
        Assert.DoesNotContain(CpuPackageKey, lines.Skip(unusedIndex + 1)); // mapped → not unused
    }

    [Fact]
    public void Format_EverySensorMapped_UnusedRendersNone()
    {
        var section = SensorAliasFormatter.Format(
            Aliases((CpuPackageKey, "cpu_power"), (GpuCoreKey, "gpu_power")),
            [Sensor(CpuPackageKey), Sensor(GpuCoreKey)]);
        var lines = Lines(section);

        var unusedIndex = Array.IndexOf(lines, "Unused sensors (present, not mapped):");
        Assert.True(unusedIndex >= 0);
        Assert.Equal("  none", lines[unusedIndex + 1]);
        Assert.Equal(lines.Length - 1, unusedIndex + 1); // the section ends there
    }

    [Fact]
    public void Format_ColumnsAreAligned_AcrossRows()
    {
        var section = SensorAliasFormatter.Format(
            Aliases((CpuPackageKey, "cpu_power")),
            [Sensor(CpuPackageKey), Sensor(GpuCoreKey)]);
        var lines = Lines(section);

        // The STATE column starts at the same offset in the header and both data rows
        // (the inventory's aligned-column style — see SensorTableFormatterTests).
        var headerState = lines[1].IndexOf("STATE", StringComparison.Ordinal);
        Assert.True(headerState > 0);
        Assert.Equal(headerState, lines[2].IndexOf("mapped + present", StringComparison.Ordinal));
        Assert.Equal(headerState, lines[3].IndexOf("unmapped", StringComparison.Ordinal));
    }

    [Fact]
    public void Format_DisplayOnly_NeverRendersWarningText()
    {
        // Display-only contract (#85/#79): the section is inspection, not advice —
        // no warning-like text in ANY state (the single warn-once channel is #87).
        var scenarios = new[]
        {
            SensorAliasFormatter.Format(
                Aliases((CpuPackageKey, "cpu_power"), (GpuCoreKey, "gpu_power")),
                [Sensor(CpuPackageKey), Sensor(GpuCoreKey)]),
            SensorAliasFormatter.Format(
                Aliases((GpuCoreKey, "gpu_power")), // mapped key absent on this machine
                [Sensor(CpuPackageKey)]),
            SensorAliasFormatter.Format(
                new Dictionary<string, string>(StringComparer.Ordinal), // zero aliases
                [Sensor(CpuPackageKey), Sensor(GpuCoreKey), Sensor(NvmeKey)]),
        };

        foreach (var section in scenarios)
        {
            Assert.DoesNotContain("warn", section, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Format_HasNoTrailingNewline()
    {
        var section = SensorAliasFormatter.Format(Aliases(), [Sensor(CpuPackageKey)]);
        Assert.False(section.EndsWith('\n'));
    }

    [Fact]
    public void Format_NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() =>
            SensorAliasFormatter.Format(null!, [Sensor(CpuPackageKey)]));
        Assert.Throws<ArgumentNullException>(() =>
            SensorAliasFormatter.Format(Aliases(), null!));
    }
}
