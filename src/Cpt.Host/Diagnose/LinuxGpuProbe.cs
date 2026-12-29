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
/// <b>Driver-aware reporting (ticket #64):</b> radeon and amdgpu are both PCI <c>0x1002</c>,
/// so the card label and the missing-power reason are taken from the hwmon chip name the
/// driver registers — amdgpu → <c>"amdgpu"</c>, radeon → <c>"radeon"</c> (#32 verified
/// shapes; a card without chip-name evidence gets the vendor-level <c>"(AMD)"</c> label,
/// never an unearned driver claim). nouveau cards (PCI <c>0x10de</c> + a <c>"nouveau"</c>
/// hwmon chip — the proprietary driver registers no hwmon chip, so that evidence is
/// unambiguous) are surfaced as <c>PresentNotCollected</c> lines carrying the #32
/// documented-gap reason. These lines are REPORTING only: they contribute no keys and
/// consume no instance index (the collector never discovers 0x10de — the mirror contract
/// holds), and a 0x10de card without a nouveau chip is left to the nvidia-smi path.
/// </para>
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
    private const string NouveauVendorId = "0x10de"; // NVIDIA Corp — a nouveau-bound card carries a 'nouveau' hwmon chip
    private const string NouveauChipName = "nouveau"; // the hwmon chip the nouveau driver registers (#32 verified shape)
    private const string RadeonChipName = "radeon"; // the hwmon chip the radeon driver registers (#32 verified shape)
    private const string AmdVendorFallbackLabel = "AMD"; // vendor-level label when no hwmon chip names the driver

    /// <summary>The #32 documented-gap reason carried by every nouveau source line (ticket #64).</summary>
    private const string NouveauGapDetail =
        "GPU power via the nouveau driver is deliberately not collected — a known gap (ticket #32): "
        + "the power channel exists only on iccsense cards, and nvidia-smi needs the proprietary driver, which cannot run alongside nouveau.";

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

        // ---- Card discovery (sysfs, one pass): AMD (0x1002) and nouveau (0x10de + a
        // 'nouveau' hwmon chip); every other vendor belongs to the nvidia-smi path below.
        var drmEntries = _sysfs.ListDirectory(DrmPath);
        List<string> amdCards = [];
        List<string> nouveauCards = [];
        if (drmEntries is not null)
        {
            (amdCards, nouveauCards) = DiscoverCards(drmEntries);
        }

        // ---- AMD reporting — the key derivation is byte-identical to GpuCollector (ticket
        // #64 changes labels/reasons only); each card occupies its index even when unreadable.
        var amdReadable = 0;
        foreach (var cardPath in amdCards)
        {
            var chip = ResolveHwmonChipName(cardPath); // driver evidence for label + reason (#64)
            var powerFile = FindAmdPowerFile(cardPath);
            if (powerFile is null)
            {
                sources.Add(new DiagnoseSource(
                    CardLabel(cardPath, chip),
                    DiagnoseSourceStatus.PresentNotReadable,
                    DescribeMissingPower(chip),
                    []));
            }
            else
            {
                amdReadable++;
                sources.Add(new DiagnoseSource(
                    CardLabel(cardPath, chip),
                    DiagnoseSourceStatus.Readable,
                    $"{powerFile.Value.File} readable (averaged power preferred; instantaneous as fallback).",
                    [$"gpu-{instance.ToString(CultureInfo.InvariantCulture)}.core_power"]));
            }

            instance++; // the card occupies its index even when unreadable (stable keys)
        }

        // ---- nouveau reporting (ticket #64): surfaced lines ONLY — no keys and no instance
        // index (GpuCollector never discovers 0x10de, so the dry-run key space is untouched;
        // mirror contract). The detail carries the #32 documented-gap reason.
        foreach (var cardPath in nouveauCards)
        {
            sources.Add(new DiagnoseSource(
                CardLabel(cardPath, NouveauChipName),
                DiagnoseSourceStatus.PresentNotCollected,
                NouveauGapDetail,
                []));
        }

        // ---- NVIDIA (nvidia-smi) ----
        var nvidia = await ProbeNvidiaAsync(instance, sources, cancellationToken).ConfigureAwait(false);

        var verdict = BuildVerdict(drmEntries, amdCards.Count, amdReadable, nouveauCards.Count, nvidia);
        return new DiagnoseSection(SectionTitle, verdict, sources);
    }

    /// <summary>
    /// One pass over the <c>class/drm</c> card directories (exactly <c>card&lt;digits&gt;</c>,
    /// ordinal-sorted → stable order), split by PCI vendor (ticket #64):
    /// <list type="bullet">
    /// <item><description><b>AMD</b> (<c>0x1002</c>) — mirrors GpuCollector.DiscoverAmdCards
    /// exactly: a radeon card IS an AMD card as far as the key derivation goes (it is
    /// discovered and occupies its instance index); the hwmon chip name feeds only the
    /// report (label + reason), never the keys.</description></item>
    /// <item><description><b>nouveau</b> (<c>0x10de</c> + a hwmon chip named <c>nouveau</c>)
    /// — surfaced as a deliberately-not-collected line (#32 gap). The chip name is the
    /// binding evidence: only nouveau registers a <c>nouveau</c> hwmon chip — under the
    /// proprietary driver the card has no hwmon chip and belongs to the nvidia-smi path
    /// (the drivers are mutually exclusive).</description></item>
    /// </list>
    /// Cards of other vendors are left to the nvidia-smi path; cards without a vendor file
    /// cannot be identified and are skipped (the collector skips them too).
    /// </summary>
    private (List<string> Amd, List<string> Nouveau) DiscoverCards(string[] drmEntries)
    {
        var amdCards = new List<string>();
        var nouveauCards = new List<string>();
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
                amdCards.Add(cardPath);
            }
            else if (string.Equals(vendor, NouveauVendorId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(ResolveHwmonChipName(cardPath), NouveauChipName, StringComparison.OrdinalIgnoreCase))
            {
                nouveauCards.Add(cardPath);
            }
        }

        return (amdCards, nouveauCards);
    }

    /// <summary>
    /// The card's hwmon chip name (<c>device/hwmon/hwmon*/name</c>, first sorted device —
    /// the same device the power scan uses), or <c>null</c> when the card exposes no hwmon
    /// device or no name file. This is the probe's driver evidence (ticket #64): amdgpu
    /// registers <c>"amdgpu"</c>, radeon <c>"radeon"</c>, nouveau <c>"nouveau"</c> (#32
    /// verified shapes). The bound-driver symlink (<c>device/driver</c>) would be the
    /// canonical evidence, but resolving a symlink target is outside
    /// <see cref="SysFsReader"/>'s plain-file read seam — the chip name is the evidence
    /// available here, and <c>LinuxHwmonProbe</c> identifies the same drivers the same way.
    /// </summary>
    private string? ResolveHwmonChipName(string cardPath)
    {
        var hwmonDirs = (_sysfs.ListDirectory(Path.Combine(cardPath, "device", "hwmon")) ?? [])
            .Where(IsHwmonDeviceName)
            .ToArray();
        if (hwmonDirs.Length == 0)
        {
            return null;
        }

        var name = _sysfs.ReadFileText(Path.Combine(cardPath, "device", "hwmon", hwmonDirs[0], "name"))?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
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

    private static string BuildVerdict(string[]? drmEntries, int amdCardCount, int amdReadable, int nouveauCardCount, NvidiaProbeResult nvidia)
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

        // Ticket #64: a nouveau-only machine used to read as "no amdgpu cards found" +
        // nvidia-smi ABSENT with nothing explaining the card that IS there.
        var nouveauPart = nouveauCardCount > 0
            ? $" Nouveau: {nouveauCardCount.ToString(CultureInfo.InvariantCulture)} card(s) present — GPU power deliberately not collected (known gap, ticket #32)."
            : string.Empty;

        return amdPart + nouveauPart + " " + nvidia.VerdictFragment;
    }

    private static bool IsCardDeviceName(string name) =>
        name.Length > "card".Length
        && name.StartsWith("card", StringComparison.Ordinal)
        && name["card".Length..].All(char.IsAsciiDigit);

    private static bool IsHwmonDeviceName(string name) =>
        name.Length > "hwmon".Length
        && name.StartsWith("hwmon", StringComparison.Ordinal)
        && name["hwmon".Length..].All(char.IsAsciiDigit);

    private static string CardLabel(string cardPath, string? chip)
    {
        // The path ends in card<N> — use the leaf as the human label; the parenthetical
        // names the bound driver when the hwmon chip identifies it (ticket #64: the
        // unconditional "(amdgpu)" was the misleading case), else the PCI vendor level —
        // a driver claim the evidence does not carry is never made.
        var leaf = Path.GetFileName(cardPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(leaf))
        {
            leaf = cardPath;
        }

        return $"{leaf} ({chip ?? AmdVendorFallbackLabel})";
    }

    /// <summary>
    /// Why an AMD card exposes no readable power (ticket #64): radeon gets the structural
    /// reason — #32's verified shape says the radeon hwmon chip carries temperature/PWM/
    /// frequency/voltage attributes only, there is no power channel to read — plus the
    /// documented-gap pointer; every other driver keeps the file-candidate reason.
    /// </summary>
    private static string DescribeMissingPower(string? chip)
    {
        if (string.Equals(chip, RadeonChipName, StringComparison.OrdinalIgnoreCase))
        {
            return "radeon card present, but its hwmon chip carries no power channel "
                + "(temperature/PWM/frequency/voltage only) — GPU power via radeon is a deliberate, documented gap (ticket #32).";
        }

        return $"{chip ?? AmdVendorFallbackLabel} card present, but no readable power input "
            + "(power1_average / power1_input / device/power1_average missing, unreadable or negative).";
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
