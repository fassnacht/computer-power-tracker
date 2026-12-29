using Cpt.Collectors.Linux;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Mirror-drift contract tests (ticket #49): the diagnose probes under <c>Cpt.Host/Diagnose</c>
/// mirror the collectors' power-key derivation as standalone duplicated code (the deliberate
/// ownership-boundary trade of #46 — probes reuse only public collector seams). Duplicated
/// logic drifts: #45's power-only cut changed <see cref="HwmonCollector"/>'s key derivation
/// without the probe's mirror noticing (review findings D1 — hwmon group membership, and N4 —
/// the value-conditional <c>directPowerChannels</c> rule). These tests are the mechanical
/// drift guard: they run the REAL collectors and the REAL probes against the SAME
/// <see cref="SysFsFixture"/> tree and diff the keys the collector PUBLISHES against the keys
/// the probe's dry run CLAIMS it would publish. If a mirror rule drifts — the collector's
/// group naming, index rules or pairing change without the probe's mirror following — the
/// diff fails. The literal expectation per scenario additionally pins today's derivation, so
/// a change that moves BOTH standalone copies in the same (wrong) direction is caught too.
/// <para>
/// Scenario matrix (scoped by #49's comments — the two natural cases where drift
/// materialized — plus the baseline mirror surface):
/// <list type="bullet">
/// <item><description><b>D1 counterexample</b> (hwmon membership): a temp-only device
/// (<c>acpitz</c>) shares the hwmon tree with a power device; the flip side pins the
/// V×I-membership half of the rule (a voltage-only device DOES occupy an index slot).</description></item>
/// <item><description><b>N4 glitch+rail combos</b> (value-conditional pairing): negative /
/// unparseable / unreadable direct power × valid rails — the computed <c>powerN</c> must
/// publish on BOTH sides (the channel never joins <c>directPowerChannels</c> without value
/// survival).</description></item>
/// <item><description><b>Baseline hwmon surface</b>: direct power, computed pairing, direct-blocks-computed,
/// nvme* → storage mapping, per-group indices, GPU-owned-chip skip, nameless-device skip.</description></item>
/// <item><description><b>RAPL mirror</b>: flat + nested layouts, sub-domain skip, and index
/// stability when a domain's energy counter is unreadable (slot kept, key index unchanged).</description></item>
/// <item><description><b>GPU mirror</b>: AMD card discovery + fallback chain, cross-vendor
/// instance continuation, index slots kept for unreadable cards and unsupported nvidia-smi
/// rows, tool-present-but-query-failed.</description></item>
/// </list>
/// Note on the D1 fixture: #49's issue body quotes the pre-#45 expectation
/// (acpitz + nct6775 → <c>motherboard-1.power1</c>, because temperature-only devices used to
/// occupy an index slot). #45's power-only cut flipped that rule — temp*/fan* files now
/// confer nothing — so today's correct agreement is <c>motherboard-0.power1</c>; the
/// contract pins the AGREEMENT and the current derivation, which is what catches the drift
/// in either direction (one side re-admitting temp-only membership, or dropping V×I membership).
/// </para>
/// </summary>
public class MirrorContractTests
{
    private const string FakeBin = "/fake/bin";

    /// <summary>
    /// Theory marker for the "unreadable" glitch mode: a failed read cannot be expressed as
    /// file content, so the fixture stands a DIRECTORY in for the file (SysFsReader degrades
    /// the read to null while ListDirectory still reports the entry).
    /// </summary>
    private const string UnreadableMarker = "<unreadable>";

    // ---- key extraction ----

    /// <summary>The keys the collector actually publishes (sorted ordinally for a stable diff).</summary>
    private static IReadOnlyList<string> PublishedKeys(IReadOnlyList<HardwareSensor> sensors) =>
        sensors
            .Select(sensor => sensor.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The keys the probe's dry run claims (sorted ordinally). Taken across ALL sources:
    /// <see cref="DiagnoseSource.Keys"/> is only populated for Readable sources by contract —
    /// a key surfacing on any other status is itself a drift the diff must see.
    /// </summary>
    private static IReadOnlyList<string> DryRunKeys(DiagnoseSection section) =>
        section.Sources
            .SelectMany(source => source.Keys)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// The contract itself (ticket #49): the keys the collector publishes and the keys the
    /// probe's dry run claims must be IDENTICAL — that equality is the drift guard. The
    /// literal additionally pins today's derivation (the scenario matrix), catching a change
    /// that moves both standalone copies in the same direction.
    /// </summary>
    private static void AssertContract(IReadOnlyList<string> published, IReadOnlyList<string> dryRun, params string[] expected)
    {
        Assert.Equal(published, dryRun); // collector published keys == probe dry-run keys
        Assert.Equal(expected, published); // pin the current derivation
    }

    // ---- hwmon: HwmonCollector <-> LinuxHwmonProbe ----

    private static async Task<(IReadOnlyList<string> Published, IReadOnlyList<string> DryRun)> RunHwmonAsync(SysFsFixture fixture)
    {
        var collector = new HwmonCollector(new CapturingLogger<HwmonCollector>(), new CollectorOptions(), fixture.Reader);
        var probe = new LinuxHwmonProbe(fixture.Reader);
        return (PublishedKeys(await collector.ReadAsync()), DryRunKeys(await probe.ProbeAsync()));
    }

    private static void WriteChip(SysFsFixture fixture, string device, string chip, params (string File, string Content)[] files)
    {
        fixture.WriteFile($"class/hwmon/{device}/name", chip);
        foreach (var (file, content) in files)
        {
            fixture.WriteFile($"class/hwmon/{device}/{file}", content);
        }
    }

    /// <summary>
    /// D1 counterexample (the issue's first case): a temperature-only device (<c>acpitz</c>)
    /// next to a power device. Drift detection: if either side re-admits temp-only devices
    /// to the power-group index space (the pre-#45 rule the probe originally mirrored), the
    /// power device's index shifts on exactly one side and the diff fails; the literal pins
    /// the post-#45 agreement (<c>motherboard-0.power1</c> — temp files confer nothing).
    /// </summary>
    [Fact]
    public async Task Hwmon_TempOnlyDevice_OccupiesNoIndexOnBothSides()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "acpitz", ("temp1_input", "45000"));
        WriteChip(fixture, "hwmon1", "nct6775", ("power1_input", "12500000"));

        var (published, dryRun) = await RunHwmonAsync(fixture);
        AssertContract(published, dryRun, "motherboard-0.power1");
    }

    /// <summary>
    /// The flip side of the D1 membership rule: a device takes an index slot iff it exposes
    /// power/current/voltage inputs — V×I confers membership (in* feeds the computed pairing),
    /// so a VOLTAGE-ONLY device occupies a slot without publishing a key. Drift detection:
    /// if the probe's membership regresses to power/current-only (the original D1 bug shape),
    /// the probe assigns the power device index 0 while the collector keeps index 1 — the
    /// diff fails; the literal pins the current agreement.
    /// </summary>
    [Fact]
    public async Task Hwmon_VoltageOnlyDevice_OccupiesIndexSlotOnBothSides()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775", ("in1_input", "12000")); // voltage-only — occupies slot 0, no line/key
        WriteChip(fixture, "hwmon1", "nct6779d", ("power1_input", "3000000"));

        var (published, dryRun) = await RunHwmonAsync(fixture);
        AssertContract(published, dryRun, "motherboard-1.power1");
    }

    /// <summary>
    /// N4 glitch+rail combos (the #46 re-review's second natural case): the collector's
    /// <c>directPowerChannels</c> rule is VALUE-CONDITIONAL (#45) — a direct power file that
    /// reads negative / unparseable / unreadable does NOT block the V×I computed pairing
    /// (pre-prune the file presence blocked it; the probe originally mirrored the stale
    /// rule). Drift detection: if either side reverts to the presence-based rule, the
    /// collector publishes the computed <c>motherboard-0.power1</c> while the glitching side
    /// publishes nothing — the diff fails; the literal pins the value-survival agreement.
    /// </summary>
    [Theory]
    [InlineData("-5")] // negative — parses, but power cannot be negative
    [InlineData("garbage")] // unparseable — no value at all
    [InlineData(UnreadableMarker)] // the file cannot be read at all (directory placeholder)
    public async Task Hwmon_GlitchedDirectPower_FallsThroughToComputedPairingOnBothSides(string directPowerContent)
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "nct6775",
            ("in1_input", "12000"), // valid 12 V rail
            ("curr1_input", "2000")); // valid 2 A rail → 24 W computed
        if (directPowerContent == UnreadableMarker)
        {
            // "unreadable": a DIRECTORY stands in for the file — SysFsReader degrades the
            // failed read to null (EACCES-like) while ListDirectory still reports the entry.
            Directory.CreateDirectory(Path.Combine(fixture.RootPath, "class/hwmon/hwmon0/power1_input"));
        }
        else
        {
            fixture.WriteFile("class/hwmon/hwmon0/power1_input", directPowerContent);
        }

        var (published, dryRun) = await RunHwmonAsync(fixture);
        AssertContract(published, dryRun, "motherboard-0.power1"); // the rails still pair — glitched direct file publishes nothing, blocks nothing
    }

    /// <summary>
    /// Baseline mirror surface on one natural machine tree: temp/fan-only device (confers
    /// nothing), direct power blocking the same-channel computed twin, nvme* → storage group
    /// mapping, computed V×I pairing, per-group indices, GPU-owned-chip skip (amdgpu belongs
    /// to the GPU section on both sides) and nameless-device skip. Drift detection: any rule
    /// change on one side (group naming, index counting, pairing, GPU-chip ownership, name
    /// requirement) diverges the key sets.
    /// </summary>
    [Fact]
    public async Task Hwmon_MixedDeviceTree_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        WriteChip(fixture, "hwmon0", "acpitz", ("temp1_input", "45000"), ("fan1_input", "1200")); // temp/fan-only — confers nothing (D1 rule)
        WriteChip(fixture, "hwmon1", "nct6775",
            ("power1_input", "12500000"),
            ("in1_input", "12000"),
            ("curr1_input", "2000")); // direct power1 survives → channel 1 joins directPowerChannels → computed twin blocked
        WriteChip(fixture, "hwmon2", "nvme0", ("power1_input", "5000000")); // nvme* → storage group
        WriteChip(fixture, "hwmon3", "nct6779d", ("in0_input", "3300"), ("curr0_input", "4000")); // computed power0 (V×I)
        WriteChip(fixture, "hwmon4", "amdgpu", ("power1_average", "15000000")); // GPU-owned chip — the hwmon section skips it on both sides
        fixture.WriteFile("class/hwmon/hwmon5/power1_input", "7000000"); // nameless device — skipped on both sides

        var (published, dryRun) = await RunHwmonAsync(fixture);
        AssertContract(published, dryRun,
            "motherboard-0.power1", // nct6775 (first motherboard contributor — acpitz took no slot)
            "motherboard-1.power0", // nct6779d (second motherboard contributor — computed power0 from in0 × curr0)
            "storage-0.power1"); // nvme0 (storage group — the storage device does not inflate the motherboard indices)
    }

    // ---- RAPL: RaplCollector <-> LinuxRaplProbe ----

    private static async Task<(IReadOnlyList<string> Published, IReadOnlyList<string> DryRun)> RunRaplAsync(SysFsFixture fixture)
    {
        var time = new FakeTimeProvider();
        var collector = new RaplCollector(new CapturingLogger<RaplCollector>(), new CollectorOptions(), fixture.Reader, time);
        var probe = new LinuxRaplProbe(fixture.Reader);

        // The collector derives power from the counter's delta: cycle 1 only records
        // baselines (a runtime detail — the probe reports the would-publish keys on any pass).
        await collector.ReadAsync();
        time.Advance(TimeSpan.FromSeconds(10));

        return (PublishedKeys(await collector.ReadAsync()), DryRunKeys(await probe.ProbeAsync()));
    }

    /// <summary>
    /// Flat layout, two packages: both sides must agree on <c>cpu-0</c>/<c>cpu-1</c>
    /// (sorted discovery order). Drift detection: any divergence in domain naming rules
    /// (vendor prefixes, level parsing) or index assignment shows up in the diff.
    /// </summary>
    [ColonNameFact]
    public async Task Rapl_FlatLayout_TwoPackages_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "0");
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "100000000");

        var (published, dryRun) = await RunRaplAsync(fixture);
        AssertContract(published, dryRun, "cpu-0.package_power", "cpu-1.package_power");
    }

    /// <summary>
    /// Nested container layout: the package domain is collected, sub-domains (core/uncore)
    /// are deliberately not (double-count guard). Drift detection: if either side starts
    /// counting sub-domains (level parsing drift) the key sets diverge.
    /// </summary>
    [ColonNameFact]
    public async Task Rapl_NestedLayout_SubDomainsSkipped_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0/energy_uj", "0");
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0:0/energy_uj", "0"); // core domain — not collected
        fixture.WriteFile("class/powercap/intel-rapl/intel-rapl:0:1/energy_uj", "0"); // uncore domain — not collected

        var (published, dryRun) = await RunRaplAsync(fixture);
        AssertContract(published, dryRun, "cpu-0.package_power");
    }

    /// <summary>
    /// Index stability under an unreadable counter: <c>intel-rapl:0</c>'s energy file exists
    /// but is garbage — the domain keeps its index slot and publishes nothing, so the
    /// readable <c>intel-rapl:1</c> keeps <c>cpu-1</c>. Drift detection: if either side drops
    /// unreadable domains from the index space (keys shift to cpu-0), the diff fails; the
    /// literal pins the slot-keeping agreement (the D1-class rule for the RAPL mirror).
    /// </summary>
    [ColonNameFact]
    public async Task Rapl_UnreadableCounter_KeepsIndexSlot_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "garbage"); // unparseable — keeps its slot, publishes nothing
        fixture.WriteFile("class/powercap/intel-rapl:1/energy_uj", "100000000");

        var (published, dryRun) = await RunRaplAsync(fixture);
        AssertContract(published, dryRun, "cpu-1.package_power");
    }

    // ---- GPU: GpuCollector <-> LinuxGpuProbe ----

    private static async Task<(IReadOnlyList<string> Published, IReadOnlyList<string> DryRun)> RunGpuAsync(
        SysFsFixture fixture,
        string? nvidiaSmiStdout,
        bool nvidiaToolOnPath)
    {
        // One process-runner double for both sides (the same production seam); the probe only
        // queries when the tool is found on PATH, the collector always queries — the stdout
        // is kept consistent with the registered tool path so the sides answer the same world.
        var processRunner = new FakeProcessRunner(nvidiaSmiStdout);
        var collector = new GpuCollector(new CapturingLogger<GpuCollector>(), new CollectorOptions(), fixture.Reader, processRunner);
        var probe = new LinuxGpuProbe(
            fixture.Reader,
            processRunner,
            nvidiaToolOnPath ? new FakeDiagnoseFilesystem($"{FakeBin}/nvidia-smi") : new FakeDiagnoseFilesystem(),
            [FakeBin]);

        return (PublishedKeys(await collector.ReadAsync()), DryRunKeys(await probe.ProbeAsync()));
    }

    /// <summary>
    /// AMD card with readable averaged power (instantaneous present as a decoy — averaged is
    /// preferred). Drift detection: a fallback-chain change on one side (e.g. the probe
    /// reordering power1_average/power1_input/device-literal, or a vendor-gate drift) shows up
    /// in the diff; the literal pins the key.
    /// </summary>
    [Fact]
    public async Task Gpu_AmdCardReadable_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x1002");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "15000000");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_input", "14000000");

        var (published, dryRun) = await RunGpuAsync(fixture, nvidiaSmiStdout: null, nvidiaToolOnPath: false);
        AssertContract(published, dryRun, "gpu-0.core_power");
    }

    /// <summary>
    /// Cross-vendor index continuation: an unreadable AMD card keeps its gpu-0 slot (stable
    /// keys), the NVIDIA row continues at gpu-1. Drift detection: if either side drops
    /// unreadable cards from the instance space, the NVIDIA key shifts to gpu-0 — the diff
    /// fails; the literal pins the slot-keeping agreement.
    /// </summary>
    [Fact]
    public async Task Gpu_UnreadableAmdCard_NvidiaRowContinuesIndex_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x1002"); // no power files — the card occupies gpu-0 unreadable

        var (published, dryRun) = await RunGpuAsync(fixture, "42.5", nvidiaToolOnPath: true);
        AssertContract(published, dryRun, "gpu-1.core_power");
    }

    /// <summary>
    /// Unsupported nvidia-smi row keeps its index slot: row 0 ("[Not Supported]") occupies
    /// gpu-1 without a key, the readable row 1 continues at gpu-2. Drift detection: if either
    /// side stops advancing the index on unsupported rows, the readable row shifts to gpu-1 —
    /// the diff fails; the literal (gpu-2, NOT gpu-1) also catches a coordinated change.
    /// </summary>
    [Fact]
    public async Task Gpu_UnsupportedNvidiaRow_KeepsIndexSlot_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x1002");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_average", "15000000");

        var (published, dryRun) = await RunGpuAsync(fixture, "[Not Supported]\n42.5", nvidiaToolOnPath: true);
        AssertContract(published, dryRun, "gpu-0.core_power", "gpu-2.core_power");
    }

    /// <summary>
    /// Tool present but the query fails (driver mismatch): the probe reports Unavailable and
    /// the collector gets null stdout — neither side may publish a key. Drift detection: if
    /// either side starts claiming keys for a failed query, the diff fails.
    /// </summary>
    [Fact]
    public async Task Gpu_ToolPresentButQueryFails_NoKeysOnEitherSide()
    {
        using var fixture = new SysFsFixture(); // no drm class either — nothing to publish

        var (published, dryRun) = await RunGpuAsync(fixture, nvidiaSmiStdout: null, nvidiaToolOnPath: true);
        AssertContract(published, dryRun);
    }
}
