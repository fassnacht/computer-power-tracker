using System.Globalization;
using Cpt.Collectors.Linux;

namespace Cpt.Host.Diagnose;

/// <summary>
/// GPU power probe for the diagnose report (ticket #46), split by vendor exactly like
/// <c>GpuCollector</c>: AMD cards via sysfs (<c>/sys/class/drm/card*</c> with PCI vendor
/// <c>0x1002</c>, power from the card's hwmon device — <c>power1_average</c> preferred,
/// <c>power1_input</c> as fallback, then the ticket-literal <c>device/power1_average</c>)
/// and NVIDIA via <c>nvidia-smi</c> (presence answered by a PATH lookup — no spawn —;
/// readability by one <c>power.draw</c> query through the injectable <see cref="IProcessRunner"/>).
/// <para>
/// <b>Keys mirror <c>GpuCollector</c></b> (duplicated standalone in this area per the
/// ownership boundary): instance indices run over AMD cards first (sorted card order — each
/// card occupies its index even when unreadable, for stable keys), then NVIDIA GPUs in
/// nvidia-smi row order; every readable power reading yields <c>gpu-N.core_power</c>.
/// Temperatures/fans are out of scope — the report is power-only (ticket #46).
/// </para>
/// <para>
/// <b>nvidia-smi query:</b> identical to the collector's post-#45 query
/// (<c>--query-gpu=power.draw --format=csv,noheader,nounits</c> — the temperature field was
/// cut with the power-only cut); "[Not Supported]"/unparseable → the GPU row is present but
/// its power is not readable. The tool is "present" when a file named <c>nvidia-smi</c> is
/// found on <c>PATH</c> (checked via <see cref="IDiagnoseFilesystem"/> without spawning); a
/// present tool whose query fails (driver mismatch, broken install) is reported as
/// unavailable with the reason, not silently absent.
/// </para>
/// <para>
/// All reads go through <see cref="SysFsReader"/>/<see cref="IProcessRunner"/> (never throw).
/// </para>
/// </summary>
public sealed class LinuxGpuProbe : IDiagnoseProbe
{
    private const string DrmPath = "class/drm";
    private const string AmdVendorId = "0x1002";
    private const string NvidiaSmiExecutable = "nvidia-smi";

    private static readonly IReadOnlyList<string> NvidiaSmiArguments =
    [
        "--query-gpu=power.draw",
        "--format=csv,noheader,nounits",
    ];

    private static readonly TimeSpan NvidiaSmiTimeout = TimeSpan.FromSeconds(5);

    private readonly SysFsReader _sysfs;
    private readonly IProcessRunner _processRunner;
    private readonly IDiagnoseFilesystem _filesystem;
    private readonly IReadOnlyList<string>? _searchPathDirectories;

    /// <param name="sysfs">Sysfs access seam (tests point it at a fixture tree).</param>
    /// <param name="processRunner">Process seam for nvidia-smi (tests inject a fake; never spawns in unit tests).</param>
    /// <param name="filesystem">File-existence seam for the PATH lookup.</param>
    /// <param name="searchPathDirectories">
    /// Test seam: explicit PATH directories instead of the <c>PATH</c> environment variable.
    /// </param>
    public LinuxGpuProbe(
        SysFsReader sysfs,
        IProcessRunner processRunner,
        IDiagnoseFilesystem filesystem,
        IReadOnlyList<string>? searchPathDirectories = null)
    {
        ArgumentNullException.ThrowIfNull(sysfs);
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(filesystem);
        _sysfs = sysfs;
        _processRunner = processRunner;
        _filesystem = filesystem;
        _searchPathDirectories = searchPathDirectories;
    }

    /// <inheritdoc />
    public string SectionTitle => "GPU power";

    /// <inheritdoc />
    public async Task<DiagnoseSection> ProbeAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sources = new List<DiagnoseSource>();
        var instance = 0; // collector rule: AMD cards first (sorted), NVIDIA rows continue the numbering

        // ---- AMD (sysfs) ----
        var drmEntries = _sysfs.ListDirectory(DrmPath);
        var amdCards = drmEntries is null ? [] : DiscoverAmdCards(drmEntries);
        var amdReadable = 0;
        foreach (var cardPath in amdCards)
        {
            var powerFile = FindAmdPowerFile(cardPath);
            if (powerFile is null)
            {
                sources.Add(new DiagnoseSource(
                    CardLabel(cardPath),
                    DiagnoseSourceStatus.PresentNotReadable,
                    "amdgpu card present, but no readable power input (power1_average / power1_input / device/power1_average missing, unreadable or negative).",
                    []));
            }
            else
            {
                amdReadable++;
                sources.Add(new DiagnoseSource(
                    CardLabel(cardPath),
                    DiagnoseSourceStatus.Readable,
                    $"{powerFile.Value.File} readable (averaged power preferred; instantaneous as fallback).",
                    [$"gpu-{instance.ToString(CultureInfo.InvariantCulture)}.core_power"]));
            }

            instance++; // the card occupies its index even when unreadable (stable keys)
        }

        // ---- NVIDIA (nvidia-smi) ----
        var nvidia = await ProbeNvidiaAsync(instance, sources, cancellationToken).ConfigureAwait(false);

        var verdict = BuildVerdict(drmEntries, amdCards.Count, amdReadable, nvidia);
        return new DiagnoseSection(SectionTitle, verdict, sources);
    }

    /// <summary>
    /// <c>class/drm</c> card directories (exactly <c>card&lt;digits&gt;</c>) whose PCI vendor
    /// id identifies an AMD device, in sorted order (mirrors GpuCollector.DiscoverAmdCards).
    /// Cards without a vendor file cannot be identified and are skipped (the collector skips
    /// them too); non-AMD cards are covered by the nvidia-smi path.
    /// </summary>
    private List<string> DiscoverAmdCards(string[] drmEntries)
    {
        var cards = new List<string>();
        foreach (var entry in drmEntries) // ordinal-sorted → stable instance order
        {
            if (!IsCardDeviceName(entry))
            {
                continue;
            }

            var cardPath = Path.Combine(DrmPath, entry);
            var vendor = _sysfs.ReadFileText(Path.Combine(cardPath, "device", "vendor"))?.Trim();
            if (string.Equals(vendor, AmdVendorId, StringComparison.OrdinalIgnoreCase))
            {
                cards.Add(cardPath);
            }
        }

        return cards;
    }

    /// <summary>
    /// Locates one AMD card's readable power file, preferring the averaged value exactly like
    /// GpuCollector.ReadAmdCard: the card hwmon device's <c>power1_average</c>, then its
    /// <c>power1_input</c>, then the ticket-literal <c>device/power1_average</c>. Returns
    /// the sysfs-relative path + file name of the first readable candidate (µW, non-negative).
    /// </summary>
    private (string File, string Name)? FindAmdPowerFile(string cardPath)
    {
        var devicePath = Path.Combine(cardPath, "device");
        var hwmonDirs = (_sysfs.ListDirectory(Path.Combine(devicePath, "hwmon")) ?? [])
            .Where(IsHwmonDeviceName)
            .ToArray();

        if (hwmonDirs.Length > 0)
        {
            // amdgpu registers one hwmon device per card; extra ones would risk duplicate
            // roles, so only the first (sorted) is used (collector rule).
            var hwmonPath = Path.Combine(devicePath, "hwmon", hwmonDirs[0]);
            if (ReadNonNegativeLong(Path.Combine(hwmonPath, "power1_average")) is not null)
            {
                return (Path.Combine(hwmonPath, "power1_average"), "power1_average");
            }

            if (ReadNonNegativeLong(Path.Combine(hwmonPath, "power1_input")) is not null)
            {
                return (Path.Combine(hwmonPath, "power1_input"), "power1_input");
            }
        }

        if (ReadNonNegativeLong(Path.Combine(devicePath, "power1_average")) is not null)
        {
            return (Path.Combine(devicePath, "power1_average"), "device/power1_average");
        }

        return null;
    }

    /// <summary>
    /// Probes nvidia-smi: presence via PATH lookup (no spawn), readability via one
    /// power.draw query. Adds the source lines (absent tool / failed query / per-GPU rows)
    /// and returns the row count (the instance-index advance) plus a verdict fragment.
    /// </summary>
    private async Task<NvidiaProbeResult> ProbeNvidiaAsync(int firstInstance, List<DiagnoseSource> sources, CancellationToken cancellationToken)
    {
        var toolPath = LocateOnSearchPath(NvidiaSmiExecutable);
        if (toolPath is null)
        {
            sources.Add(new DiagnoseSource(
                NvidiaSmiExecutable,
                DiagnoseSourceStatus.Absent,
                "not found on PATH — NVIDIA GPU power is unavailable (expected on non-NVIDIA machines).",
                []));
            return new NvidiaProbeResult(0, "NVIDIA: nvidia-smi not found on PATH.");
        }

        var stdout = await _processRunner
            .RunAsync(NvidiaSmiExecutable, NvidiaSmiArguments, NvidiaSmiTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (stdout is null)
        {
            sources.Add(new DiagnoseSource(
                NvidiaSmiExecutable,
                DiagnoseSourceStatus.Unavailable,
                $"present at '{toolPath}' but the power.draw query failed (driver mismatch or broken install — verify with 'nvidia-smi').",
                []));
            return new NvidiaProbeResult(0, $"NVIDIA: nvidia-smi present ({toolPath}) but the query failed.");
        }

        var rows = new List<(double? PowerWatts, string? RawField)>();
        foreach (var line in stdout.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var fields = trimmed.Split(',');
            var rawField = fields.Length > 0 ? fields[0].Trim() : null;
            rows.Add((TryParseDoubleField(rawField), rawField));
        }

        var readable = 0;
        for (var row = 0; row < rows.Count; row++)
        {
            var (powerWatts, rawField) = rows[row];
            var gpuIndex = firstInstance + row; // row order = stable PCI order (collector rule)
            if (powerWatts is not null)
            {
                readable++;
                sources.Add(new DiagnoseSource(
                    $"gpu {gpuIndex.ToString(CultureInfo.InvariantCulture)} (nvidia-smi)",
                    DiagnoseSourceStatus.Readable,
                    "power.draw readable.",
                    [$"gpu-{gpuIndex.ToString(CultureInfo.InvariantCulture)}.core_power"]));
            }
            else
            {
                sources.Add(new DiagnoseSource(
                    $"gpu {gpuIndex.ToString(CultureInfo.InvariantCulture)} (nvidia-smi)",
                    DiagnoseSourceStatus.PresentNotReadable,
                    $"power draw not reported ('{rawField ?? "empty"}' — unsupported GPU/driver or unparseable value).",
                    []));
            }
        }

        return new NvidiaProbeResult(rows.Count, $"NVIDIA: nvidia-smi present ({toolPath}) — {readable.ToString(CultureInfo.InvariantCulture)}/{rows.Count.ToString(CultureInfo.InvariantCulture)} GPU(s) power readable.");
    }

    /// <summary>Finds an executable file named <paramref name="toolName"/> on the search PATH (or the injected test directories).</summary>
    private string? LocateOnSearchPath(string toolName)
    {
        var directories = _searchPathDirectories ?? ResolvePathDirectories();
        foreach (var directory in directories)
        {
            if (directory.Length == 0)
            {
                continue;
            }

            // Linux-separator join: the searched PATH is the LINUX PATH (production:
            // Linux-only; tests: deterministic on ANY host). Path.Combine is
            // host-dependent and produced a backslash artifact on a Windows test host
            // (PR #51's first Windows CI run) that missed slash-registered paths;
            // TrimEnd+slash matches Path.Combine's LINUX semantics exactly, so the
            // queried candidate — and the verdict quoting it — is host-independent.
            var candidate = directory.TrimEnd('/') + "/" + toolName;
            if (_filesystem.FileExists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> ResolvePathDirectories()
    {
        // Linux PATH semantics (':' separators) — coherent with the Linux-separator join
        // in LocateOnSearchPath; on Linux Path.PathSeparator IS ':', so production is
        // unchanged (production never runs this probe off-Linux). On Windows test hosts
        // the result cannot affect any outcome: probe tests inject searchPathDirectories,
        // and the runner tests' empty fake filesystem answers Absent under any split.
        var path = Environment.GetEnvironmentVariable("PATH");
        return path?.Split(':') ?? [];
    }

    private static string BuildVerdict(string[]? drmEntries, int amdCardCount, int amdReadable, NvidiaProbeResult nvidia)
    {
        string amdPart;
        if (drmEntries is null)
        {
            amdPart = $"AMD: no {DrmPath} class — AMD GPU power via sysfs is unavailable (common in VMs/containers).";
        }
        else
        {
            amdPart = amdCardCount > 0
                ? $"AMD: {amdCardCount.ToString(CultureInfo.InvariantCulture)} card(s) — {amdReadable.ToString(CultureInfo.InvariantCulture)} power readable."
                : "AMD: no amdgpu cards found (class/drm present, but no card with PCI vendor 0x1002).";
        }

        return amdPart + " " + nvidia.VerdictFragment;
    }

    private static bool IsCardDeviceName(string name) =>
        name.Length > "card".Length
        && name.StartsWith("card", StringComparison.Ordinal)
        && name["card".Length..].All(char.IsAsciiDigit);

    private static bool IsHwmonDeviceName(string name) =>
        name.Length > "hwmon".Length
        && name.StartsWith("hwmon", StringComparison.Ordinal)
        && name["hwmon".Length..].All(char.IsAsciiDigit);

    private static string CardLabel(string cardPath)
    {
        // The path ends in card<N> — use the leaf as the human label.
        var leaf = Path.GetFileName(cardPath.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrEmpty(leaf) ? cardPath : $"{leaf} (amdgpu)";
    }

    private long? ReadNonNegativeLong(string relativePath)
    {
        var text = _sysfs.ReadFileText(relativePath);
        if (text is null
            || !long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value < 0)
        {
            return null;
        }

        return value;
    }

    private static double? TryParseDoubleField(string? field) =>
        field is not null && double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private readonly record struct NvidiaProbeResult(int GpuCount, string VerdictFragment);
}
