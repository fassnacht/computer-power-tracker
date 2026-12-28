using System.Globalization;
using Cpt.Collectors.Linux;
using Cpt.Core.Sensors;

namespace Cpt.Host.Diagnose;

/// <summary>
/// Board/chip power probe for the diagnose report (ticket #46): enumerates the hwmon
/// devices under <c>/sys/class/hwmon</c> and reports, per device, whether it exposes
/// readable power inputs — and the sensor keys the hwmon collector would publish from them
/// (power sensors only).
/// <para>
/// <b>The power path mirrors <c>HwmonCollector</c> exactly</b> (duplicated standalone in
/// this area per the ownership boundary, so the dry-run keys cannot drift from the
/// collector — ticket #45's power-only cut included): device enumeration (sorted
/// <c>hwmon*</c> names), chip-name requirement, input-file parsing (same prefix/channel
/// rules incl. leading-zero rejection; temp*/fan* files are no longer sensor inputs — they
/// fall through like labels/alarms), the chip → component-group mapping (nvme* → storage,
/// everything else → motherboard), per-group instance indices (position among the devices
/// contributing to the same group in sorted device order — membership decided by the
/// power-related input-file kinds the device EXPOSES — power, current or voltage — not by
/// value survival), direct power inputs (<c>powerN_input</c>, µW)
/// and computed power (<c>currN_input</c> × same-indexed <c>inN_input</c> for every
/// channel NOT in the collector's <c>directPowerChannels</c> — which is
/// VALUE-CONDITIONAL (#45): a direct power file blocks the pairing only when it
/// parsed a non-negative value; negative/unparseable/unreadable power files fall
/// through to rail pairing, so the channel can still publish its computed
/// <c>powerN</c> key).
/// </para>
/// <para>
/// <b>GPU-owned chips are excluded from this section by design</b> (the gpu collector owns
/// that key space — see <c>LinuxGpuProbe</c>): amdgpu/nvidia-family chips are covered by
/// the GPU section; nouveau/radeon chips are the known gap (ticket #32) — when such a chip
/// exposes power-relevant inputs, this probe reports them as present-but-not-collected
/// instead of silently skipping them (that is exactly the "did nothing" confusion
/// ticket #46 exists to explain).
/// </para>
/// <para>
/// All reads go through <see cref="SysFsReader"/> (never throws). Devices without a chip
/// name or with an unreadable directory are skipped (counted in the verdict); devices
/// exposing no power/current inputs produce no source line (a voltage-only device occupies
/// an index slot without a line — the verdict's member count covers it).
/// </para>
/// </summary>
public sealed class LinuxHwmonProbe : IDiagnoseProbe
{
    private const string HwmonClassPath = "class/hwmon";
    private const string InputSuffix = "_input";

    /// <summary>Chips whose sensors belong to the gpu collector's key space (mirrors HwmonCollector).</summary>
    private static readonly string[] GpuOwnedChipNames = ["amdgpu", "nouveau", "radeon"];

    /// <summary>GPU chips whose power is the known collection gap (ticket #32), reported as not-collected.</summary>
    private static readonly string[] GpuGapChipNames = ["nouveau", "radeon"];

    private readonly SysFsReader _sysfs;

    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    public LinuxHwmonProbe(SysFsReader sysfs)
    {
        ArgumentNullException.ThrowIfNull(sysfs);
        _sysfs = sysfs;
    }

    /// <inheritdoc />
    public string SectionTitle => "Board & storage power (hwmon)";

    /// <inheritdoc />
    public Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var devices = _sysfs.ListDirectory(HwmonClassPath);
        if (devices is null)
        {
            return Task.FromResult<DiagnoseSection>(new DiagnoseSection(
                SectionTitle,
                $"/sys/{HwmonClassPath} not found — no hwmon sensors in this environment (common in VMs/containers).",
                []));
        }

        // Pass 1: per-device facts (chip name + the input files it exposes). Mirrors the
        // collector's BuildDevicePlan input scan. Only power-related inputs are read
        // (ticket #45 cut): power/current/voltage files feed the power path (V × I pairing)
        // and confer group membership; temp*/fan* files fall through like labels/alarms and
        // confer nothing.
        var plans = new List<HwmonDevicePlan>();
        var totalDevices = 0;
        var skippedNoName = 0;
        var skippedUnreadable = 0;
        var gpuOwnedNotes = new List<string>();

        foreach (var deviceName in devices) // ordinal-sorted → stable device order
        {
            if (!IsHwmonDeviceName(deviceName))
            {
                continue;
            }

            totalDevices++;
            var devicePath = Path.Combine(HwmonClassPath, deviceName);
            var chip = _sysfs.ReadFileText(Path.Combine(devicePath, "name"))?.Trim();
            if (string.IsNullOrEmpty(chip))
            {
                skippedNoName++;
                continue;
            }

            var files = _sysfs.ListDirectory(devicePath);
            if (files is null)
            {
                skippedUnreadable++;
                continue;
            }

            // Collector membership rule: the power group's membership (and thus the device's
            // power-group index) is decided by the input files the device EXPOSES (see
            // OccupiesPowerGroupIndex) — value readability plays no role here (a transient
            // glitch must not shift indices).
            var powerFiles = new List<(int Channel, string File)>();   // power<N>_input
            var currentFiles = new List<(int Channel, string File)>(); // curr<N>_input
            var voltageFiles = new List<(int Channel, string File)>(); // in<N>_input

            foreach (var file in files) // ordinal-sorted → stable role order
            {
                if (!TryParseInputFile(file, out var kind, out var channel))
                {
                    continue; // labels, alarms, pwm, … — and temp*/fan* files (ticket #45 cut)
                }

                switch (kind)
                {
                    case HwmonInputKind.Power:
                        powerFiles.Add((channel, Path.Combine(devicePath, file)));
                        break;
                    case HwmonInputKind.Current:
                        currentFiles.Add((channel, Path.Combine(devicePath, file)));
                        break;
                    case HwmonInputKind.Voltage:
                        voltageFiles.Add((channel, Path.Combine(devicePath, file)));
                        break;
                }
            }

            if (IsGpuOwnedChip(chip))
            {
                // The gpu collector owns that key space (the hwmon collector skips these chips).
                if (IsGpuGapChip(chip) && (powerFiles.Count > 0 || currentFiles.Count > 0))
                {
                    // nouveau/radeon with power-relevant inputs: the known gap (#32) — surface it.
                    plans.Add(new HwmonDevicePlan(deviceName, chip, IsGpuGap: true, [], [], []));
                }
                else
                {
                    gpuOwnedNotes.Add($"{deviceName} ({chip})");
                }

                continue;
            }

            plans.Add(new HwmonDevicePlan(
                deviceName,
                chip,
                IsGpuGap: false,
                powerFiles,
                currentFiles,
                voltageFiles));
        }

        // Pass 2: per-group instance indices — position among the devices contributing to
        // the SAME mapped group (nvme* → storage, everything else → motherboard) in sorted
        // device order. Membership mirrors the collector (ticket #45 cut — every
        // power-related input lands in MapPowerGroup(chip); see OccupiesPowerGroupIndex):
        // power, current or voltage inputs; temp*/fan* files confer nothing.
        var groupIndices = new Dictionary<ComponentGroup, Dictionary<string, int>>();
        foreach (var plan in plans)
        {
            if (plan.IsGpuGap || !OccupiesPowerGroupIndex(plan))
            {
                continue;
            }

            var group = MapPowerGroup(plan.Chip);
            if (!groupIndices.TryGetValue(group, out var indices))
            {
                indices = new Dictionary<string, int>(StringComparer.Ordinal);
                groupIndices[group] = indices;
            }

            indices[plan.DeviceName] = indices.Count;
        }

        // Pass 3: source lines (readable powers → keys; everything else → reason).
        var sources = new List<DiagnoseSource>();
        foreach (var plan in plans)
        {
            if (plan.IsGpuGap)
            {
                sources.Add(new DiagnoseSource(
                    $"{plan.DeviceName} ({plan.Chip})",
                    DiagnoseSourceStatus.PresentNotCollected,
                    $"GPU power via the {plan.Chip} driver is not collected yet — a known gap (ticket #32).",
                    []));
                continue;
            }

            if (plan.PowerFiles.Count == 0 && plan.CurrentFiles.Count == 0)
            {
                continue; // no power/current inputs — not a power source; a voltage-only device occupies an index slot without a line (the verdict's member count covers it)
            }

            var group = MapPowerGroup(plan.Chip);
            var index = groupIndices[group][plan.DeviceName];
            var keys = new List<string>();
            var readableCount = 0;
            var computedCount = 0; // V×I-derived keys (detail qualifier — review N4)
            var problemCount = 0;

            // Direct power inputs (ordinal file order → stable role order). A file whose
            // value SURVIVES (non-negative) also joins the collector's
            // directPowerChannels — its channel is then excluded from the computed
            // pairing below (the collector's value-conditional rule, ticket #45).
            var directPowerChannels = new HashSet<int>();
            foreach (var (channel, file) in plan.PowerFiles)
            {
                if (ReadNonNegativeLong(file) is null)
                {
                    problemCount++; // missing/unreadable/negative — the collector skips it too: no direct key AND no pairing block
                    continue;
                }

                directPowerChannels.Add(channel); // value survival — not file presence
                readableCount++;
                keys.Add(SensorKeys.Build(group, index, $"power{channel.ToString(CultureInfo.InvariantCulture)}"));
            }

            // Computed power: currN × inN for every channel NOT in directPowerChannels —
            // no direct power FILE, or a direct file that did not survive (negative /
            // unparseable / unreadable): the collector adds to directPowerChannels only
            // on value survival, so a glitched direct file falls through to rail pairing
            // and its computed powerN key IS published.
            foreach (var (channel, currentFile) in plan.CurrentFiles)
            {
                if (directPowerChannels.Contains(channel))
                {
                    continue; // a surviving direct power key exists for this channel — no computed twin
                }

                var voltageFile = plan.VoltageFiles.Find(pair => pair.Channel == channel);
                if (voltageFile.File is null)
                {
                    continue; // no same-indexed voltage rail — no computed power possible
                }

                if (ReadNonNegativeLong(currentFile) is null || ReadNonNegativeLong(voltageFile.File) is null)
                {
                    problemCount++;
                    continue;
                }

                readableCount++;
                computedCount++;
                keys.Add(SensorKeys.Build(group, index, $"power{channel.ToString(CultureInfo.InvariantCulture)}"));
            }

            sources.Add(new DiagnoseSource(
                $"{plan.DeviceName} ({plan.Chip})",
                keys.Count > 0 ? DiagnoseSourceStatus.Readable : DiagnoseSourceStatus.PresentNotReadable,
                BuildDetail(readableCount, computedCount, problemCount),
                keys));
        }

        var memberDevices = plans.Count(plan => !plan.IsGpuGap && OccupiesPowerGroupIndex(plan));
        var verdict = $"{HwmonClassPath}: {totalDevices.ToString(CultureInfo.InvariantCulture)} device(s) — {memberDevices.ToString(CultureInfo.InvariantCulture)} expose power-related inputs (power, current or voltage).";
        if (skippedNoName > 0 || skippedUnreadable > 0)
        {
            verdict += $" ({skippedNoName} skipped without a chip name, {skippedUnreadable} unreadable).";
        }

        if (gpuOwnedNotes.Count > 0)
        {
            verdict += $" GPU chips ({string.Join(", ", gpuOwnedNotes)}) are owned by the GPU section.";
        }

        return Task.FromResult(new DiagnoseSection(SectionTitle, verdict, sources));
    }

    /// <summary>
    /// Builds the per-device detail line. The counts are indicative (which inputs glitched,
    /// which keys are V×I derived); the KEYS are the exact would-publish result. The status
    /// vocabulary stays key-based (Readable = ≥1 power key would publish — review N4): a
    /// glitched-but-readable direct file must not flip the device to PresentNotReadable when
    /// the collector would still publish the computed key, so the detail carries the full
    /// truth instead — the problem count names the direct file's fate, the computed
    /// qualifier names the derived keys.
    /// </summary>
    private static string BuildDetail(int readableCount, int computedCount, int problemCount)
    {
        var parts = new List<string>();
        if (readableCount > 0)
        {
            var readable = $"{readableCount.ToString(CultureInfo.InvariantCulture)} power sensor(s) readable";
            parts.Add(computedCount > 0
                ? $"{readable} ({computedCount.ToString(CultureInfo.InvariantCulture)} computed via V×I)"
                : readable);
        }

        if (problemCount > 0)
        {
            parts.Add($"{problemCount.ToString(CultureInfo.InvariantCulture)} input(s) missing/unreadable/negative");
        }

        return parts.Count > 0 ? string.Join("; ", parts) : "power-related inputs present but none readable";
    }

    /// <summary>
    /// Reads a sysfs integer file; null when missing, unparseable or negative (power,
    /// current and voltage cannot be negative — the collector's glitch rule).
    /// </summary>
    private long? ReadNonNegativeLong(string fileName)
    {
        var text = _sysfs.ReadFileText(fileName);
        if (text is null
            || !long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value < 0)
        {
            return null;
        }

        return value;
    }

    /// <summary>Component group for power sensors on a given chip — mirrors HwmonCollector.MapPowerGroup exactly.</summary>
    private static ComponentGroup MapPowerGroup(string chip) =>
        IsNvmeChip(chip) ? ComponentGroup.Storage : ComponentGroup.Motherboard;

    private static bool IsNvmeChip(string chip) => chip.StartsWith("nvme", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The collector's power-group membership rule (ticket #45 power-only cut): the
    /// collector keeps a device when it exposes any power-related input — power, current or
    /// voltage files (in* feeds the computed V × I pairing) — and every such input lands in
    /// MapPowerGroup(chip), so the device occupies a slot in that group. temp*/fan* files
    /// are no longer sensor inputs (they fall through like labels/alarms) and confer
    /// nothing. Value readability plays no role (a transient glitch must not shift indices).
    /// </summary>
    private static bool OccupiesPowerGroupIndex(HwmonDevicePlan plan) =>
        plan.PowerFiles.Count > 0 || plan.CurrentFiles.Count > 0 || plan.VoltageFiles.Count > 0;

    private static bool IsGpuOwnedChip(string chip) =>
        GpuOwnedChipNames.Contains(chip, StringComparer.OrdinalIgnoreCase)
        || chip.StartsWith("nvidia", StringComparison.OrdinalIgnoreCase);

    private static bool IsGpuGapChip(string chip) =>
        GpuGapChipNames.Contains(chip, StringComparer.OrdinalIgnoreCase);

    /// <summary><c>hwmon0</c>, <c>hwmon12</c>, … (mirrors the collector's shared device-name check).</summary>
    private static bool IsHwmonDeviceName(string name) =>
        name.Length > "hwmon".Length
        && name.StartsWith("hwmon", StringComparison.Ordinal)
        && name["hwmon".Length..].All(char.IsAsciiDigit);

    /// <summary>
    /// Classifies <c>power1_input</c>/<c>curr2_input</c>/<c>in0_input</c>-style names
    /// (mirrors HwmonCollector.TryParseInputFile post-ticket-#45 — power-related kinds only,
    /// incl. the leading-zero and lookalike rejection; temp*/fan* files are no longer sensor
    /// inputs and fall through like labels/alarms).
    /// </summary>
    private static bool TryParseInputFile(string fileName, out HwmonInputKind kind, out int channel)
    {
        kind = default;
        channel = -1;

        string prefix;
        if (fileName.StartsWith("power", StringComparison.Ordinal)) { prefix = "power"; kind = HwmonInputKind.Power; }
        else if (fileName.StartsWith("curr", StringComparison.Ordinal)) { prefix = "curr"; kind = HwmonInputKind.Current; }
        else if (fileName.StartsWith("in", StringComparison.Ordinal)) { prefix = "in"; kind = HwmonInputKind.Voltage; }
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

        // Reject lookalikes ("info…") and leading zeros ("power01_input").
        return digits.Length == channel.ToString(CultureInfo.InvariantCulture).Length;
    }

    private enum HwmonInputKind
    {
        Power,
        Current,
        Voltage,
    }

    /// <summary>One hwmon device's power-relevant facts (see <see cref="Probe"/> pass structure).</summary>
    private sealed record HwmonDevicePlan(
        string DeviceName,
        string Chip,
        bool IsGpuGap,
        List<(int Channel, string File)> PowerFiles,
        List<(int Channel, string File)> CurrentFiles,
        List<(int Channel, string File)> VoltageFiles);
}
