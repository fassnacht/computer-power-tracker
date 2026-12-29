using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Board/chip POWER sensors from the Linux hwmon sysfs interface (ticket #3; power-only
/// cut, ticket #45): <c>/sys/class/hwmon/hwmon*</c> — power (<c>power*_input</c>,
/// microwatts) plus computed power (<c>curr*_input</c> × the same-indexed <c>in*_input</c>,
/// millivolts × milliamperes) where no direct power input exists. Temperature
/// (<c>temp*_input</c>) and fan (<c>fan*_input</c>) files are NO LONGER sensor inputs
/// (ticket #45: the product is power telemetry) — they are ignored like labels/alarms.
/// <para>
/// <b>Chip → component group mapping</b> (chip name from the device's <c>name</c> file):
/// <list type="table">
/// <listheader><term>chip</term><description>power group</description></listheader>
/// <item><term><c>nvme*</c></term><description>Storage (drive power)</description></item>
/// <item><term>everything else (<c>nct6775</c>, <c>it87</c>, <c>coretemp</c>, …)</term><description>Motherboard (Super I/O / ACPI power channels)</description></item>
/// <item><term><c>amdgpu</c>, <c>nvidia*</c>, <c>nouveau</c>, <c>radeon</c></term><description><b>skipped</b> — the gpu collector owns that key space (ticket #3 split); nouveau/radeon are a documented gap — decision in #32, user-facing note in the README's "Known limitations"</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Keys:</b> role = the sysfs file stem (<c>power1</c>; computed sensors are
/// <c>power&lt;channel&gt;</c>) — deterministic and independent of user-configurable chip
/// labels (labels are used for the display <see cref="HardwareSensor.Name"/> when present).
/// The instance index counts the devices contributing to the power group in sorted device
/// order (e.g. two Nuvoton chips → <c>motherboard-0.power1</c> and
/// <c>motherboard-1.power1</c>), so a device never inflates another group's instance
/// numbers. A device that exposes no power-related input (only temp/fan files, say)
/// contributes nothing and occupies no index.
/// </para>
/// <para>
/// <b>Resilience:</b> all reads go through <see cref="SysFsReader"/> (never throws); a missing
/// <c>name</c>, an unparseable value or a negative power reading skips just that
/// sensor/device with a Debug log emitted at most once per condition per process. Negative
/// rails/currents are silently excluded from the computed-power pairing (there is no
/// standalone voltage/current sensor to skip anymore — ticket #45). Machines without hwmon
/// (containers/VMs) yield zero sensors and one Debug line — no warning spam.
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
    private const double MilliScale = SysFsScales.Milli; // millivolts → V, milliamperes → A (computed-power pairing)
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
        // Membership comes from plan.Group (stable: the power-related input-file kinds the
        // device exposes), NOT from sensor survival — a transient per-sensor glitch must not
        // drop the device from a group for one cycle and shift the OTHER devices' indices
        // (review m1; SensorKeys: indices derive only from stable hardware identities).
        var groupIndices = new Dictionary<ComponentGroup, Dictionary<string, int>>();
        foreach (var plan in plans)
        {
            if (plan.Group is not { } group)
            {
                continue; // no power-related input exposed (ticket #45) — contributes nothing
            }

            if (!groupIndices.TryGetValue(group, out var indices))
            {
                indices = new Dictionary<string, int>(StringComparer.Ordinal);
                groupIndices[group] = indices;
            }

            indices[plan.DeviceName] = indices.Count;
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
                    Type = SensorType.Power, // power-only cut (ticket #45): hwmon emits power sensors only
                    Value = descriptor.Value,
                    Name = descriptor.Name,
                });
            }
        }

        return Task.FromResult<IReadOnlyList<HardwareSensor>>(sensors);
    }

    /// <summary>
    /// Reads one hwmon device: chip name, then every power-related input file it exposes
    /// (power/in/curr). Returns <c>null</c> when the device must be skipped entirely
    /// (no/unreadable name, GPU-owned chip, unreadable directory) or exposes no
    /// power-related input.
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
        var voltsByChannel = new Dictionary<int, double>();  // in<N> rail volts, for current×voltage pairing
        var ampsByChannel = new Dictionary<int, double>();   // curr<N> currents, ditto
        var directPowerChannels = new HashSet<int>();       // channels with a power<N>_input
        var group = MapPowerGroup(chip);                    // every power-relevant input lands in this group
        var exposesPowerInputs = false;

        foreach (var file in files) // ordinal-sorted → stable emission order
        {
            // Ticket #45 (power-only cut): temp*/fan* files are no longer sensor inputs —
            // they fall through like labels/alarms/pwm. Only power-related inputs are read.
            if (!TryParseInputFile(file, out var kind, out var channel))
            {
                continue;
            }

            // Stable group membership: decided by the input-file kinds the device exposes —
            // NOT by sensor survival. A transient per-sensor glitch (negative power,
            // unparseable value) must not drop the device from the group for one cycle and
            // thereby shift the OTHER devices' instance indices (SensorKeys: indices derive
            // only from stable hardware identities).
            exposesPowerInputs = true;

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

            // Role = the file stem without the "_input" suffix (power1, in0, curr0):
            // deterministic and independent of user-configurable labels (labels feed Name).
            var role = file[..^InputSuffix.Length];

            switch (kind)
            {
                case HwmonFileKind.Power:
                    if (rawValue < 0)
                    {
                        // Power draw cannot be negative — a negative reading is a glitch:
                        // skip just that sensor (debug-once).
                        _debugOnce.Log(
                            $"hwmon:negative:{deviceName}/{file}",
                            "hwmon: skipping '{Device}/{File}' — negative power value ({Value}).",
                            deviceName,
                            file,
                            rawValue);
                        break;
                    }

                    descriptors.Add(new HwmonSensorDescriptor(
                        Role: role,
                        Component: group,
                        Value: rawValue * MicroScale,
                        Name: ResolveName(devicePath, role, chip)));
                    directPowerChannels.Add(channel);
                    break;

                case HwmonFileKind.Voltage:
                    // Rails are read for the computed-power pairing ONLY (ticket #45: no
                    // standalone voltage sensors). A negative rail is a glitch — excluded
                    // from the pairing (silently: there is no sensor to skip anymore).
                    if (rawValue >= 0)
                    {
                        voltsByChannel[channel] = rawValue * MilliScale;
                    }

                    break;

                case HwmonFileKind.Current:
                    // Currents likewise feed only the computed-power pairing; negative
                    // readings are glitches, excluded silently (same rationale).
                    if (rawValue >= 0)
                    {
                        ampsByChannel[channel] = rawValue * MilliScale;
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

            descriptors.Add(new HwmonSensorDescriptor(
                Role: $"power{channel.ToString(CultureInfo.InvariantCulture)}",
                Component: group,
                Value: volts * amps,
                Name: $"{DisplayChip(chip)} power (in{channel.ToString(CultureInfo.InvariantCulture)} × curr{channel.ToString(CultureInfo.InvariantCulture)}, computed)"));
        }

        // Keep the device when it exposes any power-related input (stable group membership)
        // even if every sensor glitched out this cycle — dropping it would shift the other
        // devices' indices between cycles (review m1).
        return exposesPowerInputs ? new HwmonDevicePlan(deviceName, descriptors, group) : null;
    }

    private static ComponentGroup MapPowerGroup(string chip) =>
        IsNvmeChip(chip) ? ComponentGroup.Storage : ComponentGroup.Motherboard;

    private static bool IsNvmeChip(string chip) => chip.StartsWith("nvme", StringComparison.OrdinalIgnoreCase);

    private static bool IsGpuOwnedChip(string chip) =>
        GpuOwnedChipNames.Contains(chip, StringComparer.OrdinalIgnoreCase)
        || chip.StartsWith("nvidia", StringComparison.OrdinalIgnoreCase);

    /// <summary>Display name: the chip's <c>&lt;role&gt;_label</c> when present, else "Chip role".</summary>
    private string ResolveName(string devicePath, string role, string chip)
    {
        var label = _sysfs.ReadFileText(Path.Combine(devicePath, role + "_label"))?.Trim();
        return string.IsNullOrEmpty(label)
            ? $"{DisplayChip(chip)} {role}"
            : label;
    }

    /// <summary>"coretemp" → "Coretemp" (first letter only; the rest is kept as-is).</summary>
    private static string DisplayChip(string chip) =>
        chip.Length == 0 ? chip : string.Concat(char.ToUpperInvariant(chip[0]), chip[1..]);

    /// <summary>
    /// Classifies <c>in0_input</c>/<c>power1_input</c>/<c>curr1_input</c> into kind + channel
    /// number; anything else — labels, alarms, and (ticket #45: power-only cut) temperature
    /// and fan inputs — is not a sensor input.
    /// </summary>
    private static bool TryParseInputFile(string fileName, out HwmonFileKind kind, out int channel)
    {
        kind = default;
        channel = -1;

        string prefix;
        if (fileName.StartsWith("in", StringComparison.Ordinal)) { prefix = "in"; kind = HwmonFileKind.Voltage; }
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
        // leading zeros ("power01_input" is not "power1_input" twice over).
        return digits.Length == channel.ToString(CultureInfo.InvariantCulture).Length;
    }

    private enum HwmonFileKind
    {
        Voltage,
        Power,
        Current,
    }

    private sealed record HwmonSensorDescriptor(string Role, ComponentGroup Component, double Value, string Name);

    private sealed record HwmonDevicePlan(string DeviceName, IReadOnlyList<HwmonSensorDescriptor> Sensors, ComponentGroup? Group);
}
