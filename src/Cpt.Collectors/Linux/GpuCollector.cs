using System.Globalization;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Microsoft.Extensions.Logging;

namespace Cpt.Collectors.Linux;

/// <summary>
/// Discrete GPU sensors on Linux (ticket #3), split by vendor because the sources differ:
/// <list type="bullet">
/// <item><description>
/// <b>AMD (amdgpu)</b> via sysfs: <c>/sys/class/drm/card*</c> directories (exactly
/// <c>card&lt;digits&gt;</c> — connector symlinks like <c>card0-DP-1</c> are ignored) whose
/// PCI <c>device/vendor</c> is <c>0x1002</c>. Power comes from the card's hwmon device
/// (<c>device/hwmon/hwmon*/power1_average</c>, µW, preferred — the averaged value; falling
/// back to the instantaneous <c>power1_input</c>, then to the ticket's literal
/// <c>device/power1_average</c> path). Temperatures (<c>temp1..3_input</c>, millidegrees)
/// and the fan (<c>fan*_input</c>, RPM) are read from the same hwmon device; amdgpu's
/// channel numbering is mapped to semantic roles (1 → edge, 2 → junction, 3 → memory).
/// </description></item>
/// <item><description>
/// <b>NVIDIA</b> via <c>nvidia-smi --query-gpu=power.draw,temperature.gpu --format=csv,noheader,nounits</c>
/// (through the injectable <see cref="IProcessRunner"/>, one call per sampling cycle).
/// "[Not Supported]"/unparseable fields skip just that quantity. Without the tool
/// (most AMD-only machines) the collector simply logs once at Debug and moves on.
/// </description></item>
/// </list>
/// <para>
/// <b>Keys:</b> instance indices run over AMD cards first (sorted card order), then NVIDIA
/// GPUs in <c>nvidia-smi</c> row order (which is stable PCI order) — hybrid AMD-iGPU +
/// NVIDIA-dGPU machines therefore get <c>gpu-0.*</c>/<c>gpu-1.*</c> without collisions.
/// The gpu collector owns the GPU key space exclusively: the hwmon collector skips
/// amdgpu/nvidia-family chips for exactly this reason. Known overlap (accepted, review m2):
/// with <c>fake_hardware: true</c> on a machine with real GPUs, the fake collector emits the
/// same <c>gpu-0.core_power</c>/<c>gpu-0.memory_temperature</c> roles — the host then warns
/// about duplicate keys. Demo mode + real hardware is an edge case; the roles deliberately
/// mirror the fake collector's key space (renaming would break its tests for no real-world gain).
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
        "--query-gpu=power.draw,temperature.gpu",
        "--format=csv,noheader,nounits",
    ];

    private static readonly TimeSpan NvidiaSmiTimeout = TimeSpan.FromSeconds(5);

    /// <summary>amdgpu hwmon temperature channel → semantic role/default name (kernel-documented numbering).</summary>
    private static readonly Dictionary<int, (string Role, string DefaultName)> AmdTemperatureChannels = new()
    {
        [1] = ("edge_temperature", "GPU Edge Temperature"),
        [2] = ("junction_temperature", "GPU Junction Temperature"),
        [3] = ("memory_temperature", "GPU Memory Temperature"),
    };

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
            foreach (var (powerWatts, temperatureC) in nvidiaRows)
            {
                if (powerWatts is double power)
                {
                    sensors.Add(BuildSensor(instance, new GpuSensorReading("core_power", SensorType.Power, power, "GPU Core Power")));
                }

                if (temperatureC is double temperature)
                {
                    sensors.Add(BuildSensor(instance, new GpuSensorReading("temperature", SensorType.Temperature, temperature, "GPU Temperature")));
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

            // Non-AMD cards (e.g. NVIDIA under nvidia-drm) are covered by the nvidia-smi path.
        }

        return cards;
    }

    /// <summary>Reads power, temperatures and fan from one AMD card's hwmon device.</summary>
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

            // Temperatures (semantic roles per amdgpu's documented channel numbering; unknown
            // channels fall back to temperature<N>) and fans (stem-based roles, RPM as-is).
            foreach (var file in _sysfs.ListDirectory(hwmonPath) ?? [])
            {
                if (TryParseChannelFile(file, "temp", out var channel))
                {
                    var temperatureC = ReadScaledValue(hwmonPath, file, SysFsScales.Milli);
                    if (temperatureC is double value)
                    {
                        var (role, defaultName) = AmdTemperatureChannels.TryGetValue(channel, out var mapped)
                            ? mapped
                            : ($"temperature{channel.ToString(CultureInfo.InvariantCulture)}", $"GPU Temperature {channel.ToString(CultureInfo.InvariantCulture)}");
                        readings.Add(new GpuSensorReading(role, SensorType.Temperature, value, ReadLabel(hwmonPath, file) ?? defaultName));
                    }
                }
                else if (TryParseChannelFile(file, "fan", out _))
                {
                    var rpm = ReadScaledValue(hwmonPath, file, 1.0);
                    if (rpm is double value)
                    {
                        // Role = file stem without "_input" (fan1, fan2, …).
                        var role = file[..^"_input".Length];
                        readings.Add(new GpuSensorReading(role, SensorType.Fan, value, ReadLabel(hwmonPath, file) ?? "GPU Fan"));
                    }
                }
            }
        }

        // Ticket-literal fallback: some setups expose power1_average directly on the device.
        powerWatts ??= ReadScaledValue(devicePath, "power1_average", SysFsScales.Micro);
        if (powerWatts is double power)
        {
            readings.Add(new GpuSensorReading("core_power", SensorType.Power, power, "GPU Core Power"));
        }

        return readings;
    }

    /// <summary>
    /// One <c>nvidia-smi</c> query per cycle. Returns <c>null</c> when the tool is unavailable
    /// (not installed / failed / timed out — logged once per process); otherwise one tuple per
    /// reported GPU (each field <c>null</c> when unsupported, e.g. "[Not Supported]").
    /// </summary>
    private async Task<IReadOnlyList<(double? PowerWatts, double? TemperatureC)>?> QueryNvidiaAsync(CancellationToken cancellationToken)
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

        var rows = new List<(double?, double?)>();
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var fields = trimmed.Split(',');
            var power = fields.Length > 0 ? TryParseDoubleField(fields[0]) : null;
            var temperature = fields.Length > 1 ? TryParseDoubleField(fields[1]) : null;
            if (power is null && temperature is null)
            {
                _debugOnce.Log(
                    "gpu:nvidia-unsupported",
                    "GPU: nvidia-smi reported a GPU with neither power nor temperature ('{Line}') — its index is kept for stability.",
                    trimmed);
            }

            rows.Add((power, temperature));
        }

        return rows;
    }

    private static HardwareSensor BuildSensor(int instance, GpuSensorReading reading) => new()
    {
        Key = SensorKeys.Build(ComponentGroup.Gpu, instance, reading.Role),
        Component = ComponentGroup.Gpu,
        Type = reading.Type,
        Value = reading.Value,
        Name = reading.Name,
    };

    /// <summary>
    /// Reads a sysfs value and scales it; <c>null</c> (with a debug-once log) when missing,
    /// unparseable or negative (GPU power/temperature/fan are never negative). Set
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

    private string? ReadLabel(string directoryPath, string file) =>
        _sysfs.ReadFileText(Path.Combine(directoryPath, file[..^"_input".Length] + "_label"))?.Trim() is { Length: > 0 } label
            ? label
            : null;

    /// <summary><c>card0</c>, <c>card12</c>, … — but not connector symlinks (<c>card0-DP-1</c>) or render nodes.</summary>
    private static bool IsCardDeviceName(string name) =>
        name.Length > "card".Length
        && name.StartsWith("card", StringComparison.Ordinal)
        && name["card".Length..].All(char.IsAsciiDigit);

    /// <summary>Parses <c>temp1_input</c>/<c>fan2_input</c>-style names into prefix + channel number.</summary>
    private static bool TryParseChannelFile(string fileName, string prefix, out int channel)
    {
        channel = -1;

        const string inputSuffix = "_input";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(inputSuffix, StringComparison.Ordinal)
            || fileName.Length <= prefix.Length + inputSuffix.Length)
        {
            return false;
        }

        var digits = fileName[prefix.Length..^inputSuffix.Length];
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit) || (digits.Length > 1 && digits[0] == '0'))
        {
            return false; // reject empty/garbled channels and leading zeros
        }

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out channel);
    }

    private static double? TryParseDoubleField(string field) =>
        double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private sealed record GpuSensorReading(string Role, SensorType Type, double Value, string Name);
}
