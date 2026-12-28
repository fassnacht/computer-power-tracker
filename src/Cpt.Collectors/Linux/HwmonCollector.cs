using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Board/chip sensors from the Linux hwmon sysfs interface (ticket #3):
/// <c>/sys/class/hwmon/hwmon*</c> — temperatures (<c>temp*_input</c>, millidegrees Celsius),
/// fans (<c>fan*_input</c>, RPM), voltages (<c>in*_input</c>, millivolts) and power
/// (<c>power*_input</c>, microwatts), plus computed power (<c>curr*_input</c> × the
/// same-indexed <c>in*_input</c>) where no direct power input exists.
/// <para>
/// <b>Chip → component group mapping</b> (chip name from the device's <c>name</c> file;
/// fans/voltages are type-driven, see the table in the class remarks below):
/// <list type="table">
/// <listheader><term>chip</term><description>temperature/power group</description></listheader>
/// <item><term><c>coretemp</c>, <c>k10temp</c></term><description>CPU (Intel/AMD package temperatures)</description></item>
/// <item><term><c>nvme*</c></term><description>Storage (drive temperatures/power)</description></item>
/// <item><term>everything else (<c>nct6775</c>, <c>it87</c>, <c>acpitz</c>, …)</term><description>Motherboard (Super I/O / ACPI sensors)</description></item>
/// <item><term><c>amdgpu</c>, <c>nvidia*</c>, <c>nouveau</c>, <c>radeon</c></term><description><b>skipped</b> — the gpu collector owns that key space (ticket #3 split); nouveau/radeon are a known gap</description></item>
/// </list>
/// All <c>fan*_input</c> sensors land in the Fans group and all <c>in*_input</c> sensors in
/// the Voltages group, regardless of chip — those groups exist exactly for cross-component
/// fans/rails (same shape as the fake collector's key space).
/// </para>
/// <para>
/// <b>Keys:</b> role = the sysfs file stem (<c>temp1</c>, <c>fan1</c>, <c>in0</c>,
/// <c>power1</c>) — deterministic and independent of user-configurable chip labels (labels
/// are used for the display <see cref="HardwareSensor.Name"/> when present). The instance
/// index counts the devices contributing to the <i>same component group</i> in sorted device
/// order (e.g. two Nuvoton chips → <c>motherboard-0.temp1</c> and <c>motherboard-1.temp1</c>),
/// so a CPU chip never inflates the motherboard instance numbers.
/// </para>
/// <para>
/// <b>Resilience:</b> all reads go through <see cref="SysFsReader"/> (never throws); a missing
/// <c>name</c>, an unparseable value or a negative non-temperature value skips just that
/// sensor/device with a Debug log emitted at most once per condition per process. Machines
/// without hwmon (containers/VMs) yield zero sensors and one Debug line — no warning spam.
/// The <c>collector.components.*</c> toggles are respected per sensor group (config is read
/// once at startup — no hot reload).
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's single
/// sampling loop drives all collectors (review n5). All per-cycle state is method-local; only
/// the debug-once logger's dedup set carries a lock.
/// </para>
/// </summary>
public sealed class HwmonCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "hwmon";

    private const string HwmonClassPath = "class/hwmon";
    private const string InputSuffix = "_input";

    /// <summary>Multiplicative scaling from sysfs units to <see cref="SensorType"/> units (shared constants, review n6).</summary>
    private const double MilliScale = SysFsScales.Milli; // millidegrees C → °C, millivolts → V, milliamperes → A
    private const double MicroScale = SysFsScales.Micro; // microwatts → W

    /// <summary>Chips whose sensors belong to the gpu collector's key space (see class remarks).</summary>
    private static readonly string[] GpuOwnedChipNames = ["amdgpu", "nouveau", "radeon"];

    private readonly DebugOnceLogger _debugOnce;
    private readonly CollectorOptions _options;
    private readonly SysFsReader _sysfs;

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; the per-group component toggles are consulted.</param>
    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    public HwmonCollector(ILogger<HwmonCollector> logger, CollectorOptions options, SysFsReader sysfs)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sysfs);

        _debugOnce = new DebugOnceLogger(logger);
        _options = options;
        _sysfs = sysfs;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var devices = _sysfs.ListDirectory(HwmonClassPath);
        if (devices is null)
        {
            // Containers/VMs without hwmon land here: zero sensors, one Debug line, no spam.
            _debugOnce.Log(
                "hwmon:no-class",
                "hwmon: no '{Path}' directory found — skipping hwmon sensors.",
                HwmonClassPath);
            return Task.FromResult<IReadOnlyList<HardwareSensor>>([]);
        }

        // Pass 1: per-device plans (each value file is read exactly once per cycle; toggle
        // filtering happens here so disabled groups never even read their files).
        var plans = new List<HwmonDevicePlan>();
        foreach (var deviceName in devices) // already sorted ordinally
        {
            if (!SysFsDeviceNames.IsHwmonDeviceName(deviceName))
            {
                continue;
            }

            var plan = BuildDevicePlan(Path.Combine(HwmonClassPath, deviceName), deviceName);
            if (plan is not null)
            {
                plans.Add(plan);
            }
        }

        // Pass 2: instance index per (component group, device) — devices are counted per group
        // in sorted order, so only devices actually contributing to a group occupy an index.
        // Membership comes from plan.Groups (stable: chip mapping + the input-file kinds the
        // device exposes), NOT from sensor survival — a transient per-sensor glitch must not
        // drop the device from a group for one cycle and shift the OTHER devices' indices
        // (review m1; SensorKeys: indices derive only from stable hardware identities).
        var groupIndices = new Dictionary<ComponentGroup, Dictionary<string, int>>();
        foreach (var plan in plans)
        {
            foreach (var group in plan.Groups)
            {
                if (!groupIndices.TryGetValue(group, out var indices))
                {
                    indices = new Dictionary<string, int>(StringComparer.Ordinal);
                    groupIndices[group] = indices;
                }

                indices[plan.DeviceName] = indices.Count;
            }
        }

        var sensors = new List<HardwareSensor>();
        foreach (var plan in plans)
        {
            foreach (var descriptor in plan.Sensors)
            {
                var index = groupIndices[descriptor.Component][plan.DeviceName];
                sensors.Add(new HardwareSensor
                {
                    Key = SensorKeys.Build(descriptor.Component, index, descriptor.Role),
                    Component = descriptor.Component,
                    Type = descriptor.Type,
                    Value = descriptor.Value,
                    Name = descriptor.Name,
                });
            }
        }

        return Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors);
    }

    /// <summary>
    /// Reads one hwmon device: chip name, then every sensor input file it exposes. Returns
    /// <c>null</c> when the device must be skipped entirely (no/unreadable name, GPU-owned
    /// chip, unreadable directory) or exposes no collectible sensor.
    /// </summary>
    private HwmonDevicePlan? BuildDevicePlan(string devicePath, string deviceName)
    {
        var chip = _sysfs.ReadFileText(Path.Combine(devicePath, "name"))?.Trim();
        if (string.IsNullOrEmpty(chip))
        {
            _debugOnce.Log($"hwmon:no-name:{deviceName}", "hwmon: skipping '{Device}' — chip name missing.", deviceName);
            return null;
        }

        if (IsGpuOwnedChip(chip))
        {
            _debugOnce.Log(
                $"hwmon:gpu-owned:{chip.ToLowerInvariant()}",
                "hwmon: skipping GPU chip '{Chip}' — GPU sensors are owned by the gpu collector.",
                chip);
            return null;
        }

        var files = _sysfs.ListDirectory(devicePath);
        if (files is null)
        {
            _debugOnce.Log($"hwmon:unreadable:{deviceName}", "hwmon: skipping '{Device}' — device directory unreadable.", deviceName);
            return null;
        }

        var descriptors = new List<HwmonSensorDescriptor>();
        var groups = new HashSet<ComponentGroup>();          // stable group membership (see below)
        var voltsByChannel = new Dictionary<int, double>();  // in<N> rail volts, for current×voltage pairing
        var ampsByChannel = new Dictionary<int, double>();   // curr<N> currents, ditto
        var directPowerChannels = new HashSet<int>();       // channels with a power<N>_input

        foreach (var file in files) // ordinal-sorted → stable emission order
        {
            if (!TryParseInputFile(file, out var kind, out var channel))
            {
                continue; // labels, alarms, pwm, … — nothing in ticket #3 scope
            }

            var group = ResolveGroup(kind, chip);

            // Stable group membership: decided by the chip mapping + the input-file kinds the
            // device exposes — NOT by sensor survival. A transient per-sensor glitch (negative
            // fan, unparseable value) must not drop the device from a group for one cycle and
            // thereby shift the OTHER devices' instance indices (SensorKeys: indices derive
            // only from stable hardware identities).
            groups.Add(group);

            if (!ComponentToggles.IsEnabled(_options, group))
            {
                continue; // level-1 toggle: skip without reading
            }

            var valueText = _sysfs.ReadFileText(Path.Combine(devicePath, file));
            if (valueText is null
                || !long.TryParse(valueText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawValue))
            {
                _debugOnce.Log(
                    $"hwmon:unparseable:{deviceName}/{file}",
                    "hwmon: skipping '{Device}/{File}' — value missing or not a number.",
                    deviceName,
                    file);
                continue;
            }

            // Role = the file stem without the "_input" suffix (temp1, fan1, in0, power1):
            // deterministic and independent of user-configurable labels (labels feed Name).
            var role = file[..^InputSuffix.Length];

            switch (kind)
            {
                case HwmonFileKind.Temperature:
                    descriptors.Add(new HwmonSensorDescriptor(
                        Role: role,
                        Component: group,
                        Type: SensorType.Temperature,
                        Value: rawValue * MilliScale,
                        Name: ResolveName(devicePath, role, chip)));
                    break;

                case HwmonFileKind.Fan:
                    AddNonTemperature(descriptors, deviceName, devicePath, role, chip, group, SensorType.Fan, rawValue, 1.0);
                    break;

                case HwmonFileKind.Voltage:
                    AddNonTemperature(descriptors, deviceName, devicePath, role, chip, group, SensorType.Voltage, rawValue, MilliScale);
                    if (rawValue >= 0)
                    {
                        // Only non-negative values feed the computed-power pairing (M1: a
                        // negative rail is a glitch — AddNonTemperature already skipped and
                        // logged the voltage sensor itself).
                        voltsByChannel[channel] = rawValue * MilliScale;
                    }
                    break;

                case HwmonFileKind.Power:
                    AddNonTemperature(descriptors, deviceName, devicePath, role, chip, group, SensorType.Power, rawValue, MicroScale);
                    directPowerChannels.Add(channel);
                    break;

                case HwmonFileKind.Current:
                    if (rawValue >= 0)
                    {
                        ampsByChannel[channel] = rawValue * MilliScale;
                    }
                    else
                    {
                        LogNegativeGlitch(deviceName, file, "current", rawValue);
                    }
                    break;
            }
        }

        // Computed power where the chip reports current but no direct power input for the
        // same-indexed rail: P = V × I (same-index pairing follows the hwmon convention on
        // Super I/O chips; a chip deviating from it would yield an approximate value).
        foreach (var (channel, amps) in ampsByChannel)
        {
            if (!voltsByChannel.TryGetValue(channel, out var volts) || directPowerChannels.Contains(channel))
            {
                continue;
            }

            var group = ResolveGroup(HwmonFileKind.Power, chip);
            if (!ComponentToggles.IsEnabled(_options, group))
            {
                continue;
            }

            descriptors.Add(new HwmonSensorDescriptor(
                Role: $"power{channel.ToString(CultureInfo.InvariantCulture)}",
                Component: group,
                Type: SensorType.Power,
                Value: volts * amps,
                Name: $"{DisplayChip(chip)} power (in{channel.ToString(CultureInfo.InvariantCulture)} × curr{channel.ToString(CultureInfo.InvariantCulture)}, computed)"));
        }

        // Keep the device when it exposes any collectible input kind (stable group membership)
        // even if every sensor glitched out this cycle — dropping it would shift the other
        // devices' indices between cycles (review m1).
        return groups.Count > 0 ? new HwmonDevicePlan(deviceName, descriptors, groups) : null;
    }

    private void AddNonTemperature(
        List<HwmonSensorDescriptor> descriptors,
        string deviceName,
        string devicePath,
        string role,
        string chip,
        ComponentGroup group,
        SensorType type,
        long rawValue,
        double scale)
    {
        if (rawValue < 0)
        {
            // Power draw, fan speed and voltage cannot be negative (temperatures can — e.g.
            // cold-region sensors); a negative reading is a glitch, skip just that sensor.
            LogNegativeGlitch(deviceName, role + InputSuffix, type.ToString().ToLowerInvariant(), rawValue);
            return;
        }

        descriptors.Add(new HwmonSensorDescriptor(
            Role: role,
            Component: group,
            Type: type,
            Value: rawValue * scale,
            Name: ResolveName(devicePath, role, chip)));
    }

    /// <summary>
    /// Debug-once log for a negative non-temperature reading (glitch). Shared by the skipped
    /// sensor paths and the current-channel exclusion from computed power (review M1: negative
    /// rails/currents must not leak into the V × I computation either).
    /// </summary>
    private void LogNegativeGlitch(string deviceName, string file, string type, long rawValue) =>
        _debugOnce.Log(
            $"hwmon:negative:{deviceName}/{file}",
            "hwmon: skipping '{Device}/{File}' — negative {Type} value ({Value}).",
            deviceName,
            file,
            type,
            rawValue);

    /// <summary>Display name: the chip's <c>&lt;role&gt;_label</c> when present, else "Chip role".</summary>
    private string ResolveName(string devicePath, string role, string chip)
    {
        var label = _sysfs.ReadFileText(Path.Combine(devicePath, role + "_label"))?.Trim();
        return string.IsNullOrEmpty(label)
            ? $"{DisplayChip(chip)} {role}"
            : label;
    }

    /// <summary>Component group for a sensor kind on a given chip (see class remarks table).</summary>
    private static ComponentGroup ResolveGroup(HwmonFileKind kind, string chip) => kind switch
    {
        HwmonFileKind.Temperature => MapTemperatureGroup(chip),
        HwmonFileKind.Fan => ComponentGroup.Fans,
        HwmonFileKind.Voltage => ComponentGroup.Voltages,
        _ => MapPowerGroup(chip), // Power and computed Power
    };

    private static ComponentGroup MapTemperatureGroup(string chip) =>
        chip.Equals("coretemp", StringComparison.OrdinalIgnoreCase) ||
        chip.Equals("k10temp", StringComparison.OrdinalIgnoreCase)
            ? ComponentGroup.Cpu
            : IsNvmeChip(chip)
                ? ComponentGroup.Storage
                : ComponentGroup.Motherboard;

    private static ComponentGroup MapPowerGroup(string chip) =>
        IsNvmeChip(chip) ? ComponentGroup.Storage : ComponentGroup.Motherboard;

    private static bool IsNvmeChip(string chip) => chip.StartsWith("nvme", StringComparison.OrdinalIgnoreCase);

    private static bool IsGpuOwnedChip(string chip) =>
        GpuOwnedChipNames.Contains(chip, StringComparer.OrdinalIgnoreCase)
        || chip.StartsWith("nvidia", StringComparison.OrdinalIgnoreCase);

    /// <summary>"coretemp" → "Coretemp" (first letter only; the rest is kept as-is).</summary>
    private static string DisplayChip(string chip) =>
        chip.Length == 0 ? chip : string.Concat(char.ToUpperInvariant(chip[0]), chip[1..]);

    /// <summary>
    /// Classifies <c>temp1_input</c>/<c>fan2_input</c>/<c>in0_input</c>/<c>power1_input</c>/
    /// <c>curr1_input</c> into kind + channel number; anything else (labels, alarms, …) is
    /// not a sensor input.
    /// </summary>
    private static bool TryParseInputFile(string fileName, out HwmonFileKind kind, out int channel)
    {
        kind = default;
        channel = -1;

        string prefix;
        if (fileName.StartsWith("temp", StringComparison.Ordinal)) { prefix = "temp"; kind = HwmonFileKind.Temperature; }
        else if (fileName.StartsWith("fan", StringComparison.Ordinal)) { prefix = "fan"; kind = HwmonFileKind.Fan; }
        else if (fileName.StartsWith("in", StringComparison.Ordinal)) { prefix = "in"; kind = HwmonFileKind.Voltage; }
        else if (fileName.StartsWith("power", StringComparison.Ordinal)) { prefix = "power"; kind = HwmonFileKind.Power; }
        else if (fileName.StartsWith("curr", StringComparison.Ordinal)) { prefix = "curr"; kind = HwmonFileKind.Current; }
        else return false;

        if (!fileName.EndsWith(InputSuffix, StringComparison.Ordinal) || fileName.Length <= prefix.Length + InputSuffix.Length)
        {
            return false;
        }

        var digits = fileName[prefix.Length..^InputSuffix.Length];
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out channel) || channel < 0)
        {
            return false;
        }

        // Reject lookalikes: "in" must not swallow e.g. "info…", and a channel may not have
        // leading zeros ("temp01_input" is not "temp1_input" twice over).
        return digits.Length == channel.ToString(CultureInfo.InvariantCulture).Length;
    }

    private enum HwmonFileKind
    {
        Temperature,
        Fan,
        Voltage,
        Power,
        Current,
    }

    private sealed record HwmonSensorDescriptor(string Role, ComponentGroup Component, SensorType Type, double Value, string Name);

    private sealed record HwmonDevicePlan(string DeviceName, IReadOnlyList<HwmonSensorDescriptor> Sensors, IReadOnlySet<ComponentGroup> Groups);
}
