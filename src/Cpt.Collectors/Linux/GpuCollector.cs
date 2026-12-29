using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Discrete GPU POWER sensors on Linux (ticket #3; power-only cut, ticket #45), split by
/// vendor because the sources differ:
/// <list type="bullet">
/// <item><description>
/// <b>AMD (amdgpu)</b> via sysfs: <c>/sys/class/drm/card*</c> directories (exactly
/// <c>card&lt;digits&gt;</c> — connector symlinks like <c>card0-DP-1</c> are ignored) whose
/// PCI <c>device/vendor</c> is <c>0x1002</c>. Power comes from the card's hwmon device
/// (<c>device/hwmon/hwmon*/power1_average</c>, µW, preferred — the averaged value; falling
/// back to the instantaneous <c>power1_input</c>, then to the ticket's literal
/// <c>device/power1_average</c> path). Temperature/fan files on the card's hwmon device are
/// no longer sensor inputs (ticket #45) — they are ignored like labels/alarms.
/// </description></item>
/// <item><description>
/// <b>NVIDIA</b> via <c>nvidia-smi --query-gpu=power.draw --format=csv,noheader,nounits</c>
/// (through the injectable <see cref="IProcessRunner"/>, one call per sampling cycle).
/// "[Not Supported]"/unparseable fields skip just that GPU's power. Without the tool
/// (most AMD-only machines) the collector simply logs once at Debug and moves on.
/// </description></item>
/// </list>
/// <para>
/// <b>Deliberate gap — nouveau/radeon (ticket #32; decision: document, do not extend):</b>
/// neither legacy driver offers a power source this collector reads. radeon (legacy AMD)
/// registers an hwmon chip, but it carries no power channel (temperature/PWM/frequency/
/// voltage attributes only) — there is nothing to read. nouveau (open-source NVIDIA) does
/// expose power in its hwmon chip, but only on cards with current-sensing circuitry
/// (iccsense) — a hardware-gated minority; nvidia-smi needs the proprietary NVIDIA driver
/// (mutually exclusive with nouveau). CPT's behavior is unchanged and deliberate: a radeon
/// card still matches the AMD vendor path above (PCI <c>0x1002</c>) and occupies its
/// instance index for key stability, but every power read misses and is skipped — never
/// zero-filled; nouveau cards (PCI <c>0x10de</c>) are not discovered here at all, so even
/// an iccsense card's <c>power1_input</c> is not read. The gap is user-facing in the
/// README's "Known limitations" section; <c>--diagnose</c> labels a radeon card by its
/// hwmon chip name ("(radeon)" — ticket #64 replaced the generic "(amdgpu)" label) and
/// surfaces nouveau cards in the GPU section as deliberately not collected (#64).
/// </para>
/// <para>
/// <b>Keys:</b> instance indices run over AMD cards first (sorted card order), then NVIDIA
/// GPUs in <c>nvidia-smi</c> row order (which is stable PCI order) — hybrid AMD-iGPU +
/// NVIDIA-dGPU machines therefore get <c>gpu-0.*</c>/<c>gpu-1.*</c> without collisions.
/// The gpu collector owns the GPU key space exclusively: the hwmon collector skips
/// amdgpu/nvidia-family chips for exactly this reason. Known overlap (accepted, review m2):
/// with <c>fake_hardware: true</c> on a machine with real GPUs, the fake collector emits the
/// same <c>gpu-0.core_power</c> role — the host then warns about duplicate keys. Demo mode +
/// real hardware is an edge case; the role deliberately mirrors the fake collector's key
/// space (renaming would break its tests for no real-world gain).
/// </para>
/// <para>
/// <b>Resilience:</b> every read goes through <see cref="SysFsReader"/>/<see cref="IProcessRunner"/>
/// (never throws); machines without any GPU source yield zero sensors with at most one Debug
/// line per persistent condition per process — no warning spam. The
/// <c>collector.components.gpu</c> toggle is respected (config is read once at startup).
/// </para>
/// <para>
/// <b>Thread safety:</b> <see cref="ReadAsync"/> assumes sequential callers — the host's single
/// sampling loop drives all collectors (review n5). All per-cycle state is method-local; only
/// the debug-once logger's dedup set carries a lock.
/// </para>
/// </summary>
public sealed class GpuCollector : ISensorCollector
{
    /// <summary>Stable collector name.</summary>
    public const string CollectorName = "gpu";

    private const string DrmPath = "class/drm";
    private const string AmdVendorId = "0x1002";
    private const string NvidiaSmiExecutable = "nvidia-smi";
    private static readonly IReadOnlyList<string> NvidiaSmiArguments =
    [
        "--query-gpu=power.draw",
        "--format=csv,noheader,nounits",
    ];

    private static readonly TimeSpan NvidiaSmiTimeout = TimeSpan.FromSeconds(5);

    private readonly DebugOnceLogger _debugOnce;
    private readonly CollectorOptions _options;
    private readonly SysFsReader _sysfs;
    private readonly IProcessRunner _processRunner;

    /// <param name="logger">Collector diagnostics (debug-once policy; see class remarks).</param>
    /// <param name="options">Config snapshot; only the <c>gpu</c> component toggle is consulted.</param>
    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    /// <param name="processRunner">Process seam for nvidia-smi (tests inject a fake; never spawns in unit tests).</param>
    public GpuCollector(ILogger<GpuCollector> logger, CollectorOptions options, SysFsReader sysfs, IProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sysfs);
        ArgumentNullException.ThrowIfNull(processRunner);

        _debugOnce = new DebugOnceLogger(logger);
        _options = options;
        _sysfs = sysfs;
        _processRunner = processRunner;
    }

    /// <inheritdoc />
    public string Name => CollectorName;

    /// <inheritdoc />
    public async Task<IReadOnlyList<HardwareSensor>> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!ComponentToggles.IsEnabled(_options, ComponentGroup.Gpu))
        {
            return [];
        }

        var sensors = new List<HardwareSensor>();
        var instance = 0;

        // AMD cards first (sorted), then NVIDIA GPUs continue the instance numbering.
        foreach (var cardPath in DiscoverAmdCards())
        {
            foreach (var reading in ReadAmdCard(cardPath))
            {
                sensors.Add(BuildSensor(instance, reading));
            }

            instance++; // the card occupies its index even when unreadable (stable keys)
        }

        var nvidiaRows = await QueryNvidiaAsync(cancellationToken).ConfigureAwait(false);
        if (nvidiaRows is not null)
        {
            foreach (var powerWatts in nvidiaRows)
            {
                if (powerWatts is double power)
                {
                    sensors.Add(BuildSensor(instance, new GpuSensorReading("core_power", power, "GPU Core Power")));
                }

                instance++; // every reported GPU occupies its index, even if unsupported
            }
        }

        return sensors;
    }

    /// <summary>
    /// <c>class/drm</c> card directories (exactly <c>card&lt;digits&gt;</c>) whose PCI vendor
    /// id identifies an AMD device, in sorted order.
    /// </summary>
    private List<string> DiscoverAmdCards()
    {
        var cards = new List<string>();
        var entries = _sysfs.ListDirectory(DrmPath);
        if (entries is null)
        {
            // Containers/VMs without DRM land here: zero sensors, one Debug line, no spam.
            _debugOnce.Log("gpu:no-drm", "GPU: no '{Path}' directory found — skipping sysfs GPU sensors.", DrmPath);
            return cards;
        }

        foreach (var entry in entries) // ordinal-sorted → stable instance order
        {
            if (!IsCardDeviceName(entry))
            {
                continue;
            }

            var cardPath = Path.Combine(DrmPath, entry);
            var vendor = _sysfs.ReadFileText(Path.Combine(cardPath, "device", "vendor"))?.Trim();
            if (vendor is null)
            {
                _debugOnce.Log($"gpu:no-vendor:{entry}", "GPU: skipping '{Card}' — PCI vendor id missing.", entry);
                continue;
            }

            if (string.Equals(vendor, AmdVendorId, StringComparison.OrdinalIgnoreCase))
            {
                cards.Add(cardPath);
            }

            // Non-AMD cards (e.g. NVIDIA under nvidia-drm) are covered by the nvidia-smi path;
            // under nouveau — where nvidia-smi is unavailable — they yield nothing (ticket #32
            // documented gap, see class remarks).
        }

        return cards;
    }

    /// <summary>Reads the power from one AMD card's hwmon device (temperature/fan files are no longer sensor inputs — ticket #45).</summary>
    private IReadOnlyList<GpuSensorReading> ReadAmdCard(string cardPath)
    {
        var readings = new List<GpuSensorReading>();
        var devicePath = Path.Combine(cardPath, "device");

        var hwmonDirs = (_sysfs.ListDirectory(Path.Combine(devicePath, "hwmon")) ?? [])
            .Where(SysFsDeviceNames.IsHwmonDeviceName)
            .ToArray();
        if (hwmonDirs.Length > 1)
        {
            // amdgpu registers one hwmon device per card; extra ones would risk duplicate
            // roles, so only the first (sorted) is used.
            _debugOnce.Log(
                $"gpu:multi-hwmon:{cardPath}",
                "GPU: '{Card}' exposes {Count} hwmon devices — using '{First}' only.",
                cardPath,
                hwmonDirs.Length,
                hwmonDirs[0]);
        }

        double? powerWatts = null;
        if (hwmonDirs.Length > 0)
        {
            var hwmonPath = Path.Combine(devicePath, "hwmon", hwmonDirs[0]);

            // Power: averaged value preferred (power1_average), instantaneous as fallback.
            // The average attempt stays silent on failure (logProblems: false) so a successful
            // power1_input fallback does not produce a misleading "unreadable" line (review n4);
            // if both fail, the instantaneous read logs the skip.
            powerWatts = ReadScaledValue(hwmonPath, "power1_average", SysFsScales.Micro, logProblems: false)
                          ?? ReadScaledValue(hwmonPath, "power1_input", SysFsScales.Micro);
        }

        // Ticket-literal fallback: some setups expose power1_average directly on the device.
        powerWatts ??= ReadScaledValue(devicePath, "power1_average", SysFsScales.Micro);
        if (powerWatts is double power)
        {
            readings.Add(new GpuSensorReading("core_power", power, "GPU Core Power"));
        }

        return readings;
    }

    /// <summary>
    /// One <c>nvidia-smi</c> query per cycle. Returns <c>null</c> when the tool is unavailable
    /// (not installed / failed / timed out — logged once per process); otherwise one value per
    /// reported GPU (<c>null</c> when unsupported, e.g. "[Not Supported]").
    /// </summary>
    private async Task<IReadOnlyList<double?>?> QueryNvidiaAsync(CancellationToken cancellationToken)
    {
        var stdout = await _processRunner
            .RunAsync(NvidiaSmiExecutable, NvidiaSmiArguments, NvidiaSmiTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (stdout is null)
        {
            _debugOnce.Log(
                "gpu:nvidia-unavailable",
                "GPU: nvidia-smi unavailable (not installed, failed or timed out) — skipping NVIDIA sensors.");
            return null;
        }

        var rows = new List<double?>();
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var fields = trimmed.Split(',');
            var power = fields.Length > 0 ? TryParseDoubleField(fields[0]) : null;
            if (power is null)
            {
                _debugOnce.Log(
                    "gpu:nvidia-unsupported",
                    "GPU: nvidia-smi reported a GPU with no power ('{Line}') — its index is kept for stability.",
                    trimmed);
            }

            rows.Add(power);
        }

        return rows;
    }

    private static HardwareSensor BuildSensor(int instance, GpuSensorReading reading) => new()
    {
        Key = SensorKeys.Build(ComponentGroup.Gpu, instance, reading.Role),
        Component = ComponentGroup.Gpu,
        Type = SensorType.Power, // power-only cut (ticket #45): the gpu collector emits power sensors only
        Value = reading.Value,
        Name = reading.Name,
    };

    /// <summary>
    /// Reads a sysfs value and scales it; <c>null</c> (with a debug-once log) when missing,
    /// unparseable or negative (GPU power is never negative). Set
    /// <paramref name="logProblems"/> to <c>false</c> for fallback attempts whose failure is
    /// not yet a problem (review n4 — e.g. power1_average when power1_input can still save it).
    /// </summary>
    private double? ReadScaledValue(string directoryPath, string file, double scale, bool logProblems = true)
    {
        var text = _sysfs.ReadFileText(Path.Combine(directoryPath, file));
        if (text is null
            || !long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var raw))
        {
            if (logProblems)
            {
                _debugOnce.Log(
                    $"gpu:unreadable:{directoryPath}/{file}",
                    "GPU: skipping '{File}' in '{Directory}' — value missing or not a number.",
                    file,
                    directoryPath);
            }

            return null;
        }

        if (raw < 0)
        {
            if (logProblems)
            {
                _debugOnce.Log(
                    $"gpu:negative:{directoryPath}/{file}",
                    "GPU: skipping '{File}' in '{Directory}' — negative value.",
                    file,
                    directoryPath);
            }

            return null;
        }

        return raw * scale;
    }

    /// <summary><c>card0</c>, <c>card12</c>, … — but not connector symlinks (<c>card0-DP-1</c>) or render nodes.</summary>
    private static bool IsCardDeviceName(string name) =>
        name.Length > "card".Length
        && name.StartsWith("card", StringComparison.Ordinal)
        && name["card".Length..].All(char.IsAsciiDigit);

    private static double? TryParseDoubleField(string field) =>
        double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    // Ticket #45 (power-only cut): the reading carries no SensorType — the gpu collector
    // emits power sensors only.
    private sealed record GpuSensorReading(string Role, double Value, string Name);
}
