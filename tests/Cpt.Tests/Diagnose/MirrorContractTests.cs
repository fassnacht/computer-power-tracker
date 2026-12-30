using Cpt.Collectors.Linux;
using Cpt.Collectors.macOS;
using Cpt.Collectors.Windows;
using Cpt.Core.Configuration;
using Cpt.Core.Sensors;
using Cpt.Host.Diagnose;
using Cpt.Tests.Collectors.Linux;
using Cpt.Tests.Collectors.macOS;
using Cpt.Tests.Collectors.Windows;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Mirror-drift contract tests (ticket #49; extended to the Windows LHM mirror by #60): the
/// diagnose probes under <c>Cpt.Host/Diagnose</c> mirror the collectors' power-key derivation
/// as standalone duplicated code (the deliberate ownership-boundary trade of #46 — probes
/// reuse only public collector seams). Duplicated logic drifts: #45's power-only cut changed
/// <see cref="HwmonCollector"/>'s key derivation without the probe's mirror noticing (review
/// findings D1 — hwmon group membership, and N4 — the value-conditional
/// <c>directPowerChannels</c> rule). These tests are the mechanical drift guard: they run the
/// REAL collectors and the REAL probes against the SAME fake tree (<see cref="SysFsFixture"/>
/// for the Linux collectors; one shared <see cref="FakeHardwareMonitor"/> snapshot for the
/// Windows LHM pair) and diff the keys the collector PUBLISHES against the keys the probe's
/// dry run CLAIMS it would publish. If a mirror rule drifts — the collector's group naming,
/// index rules or pairing change without the probe's mirror following — the diff fails. The
/// literal expectation per scenario additionally pins today's derivation, so a change that
/// moves BOTH standalone copies in the same (wrong) direction is caught too.
/// <para>
/// Scenario matrix (scoped by #49's comments — the two natural cases where drift
/// materialized — plus the baseline mirror surface; #60 adds the LHM mirror rows):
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
/// rows, tool-present-but-query-failed — plus the #32 gap shapes' key-space silence that
/// #64's new reporting lines must preserve (radeon slot-keeping; iccsense nouveau power
/// never leaking into the dry run).</description></item>
/// <item><description><b>LHM mirror</b> (#60 — the Windows surface, the last standalone
/// mirror without a guard): the power-only cut's membership rule (temp/fan/voltage-only nodes
/// confer nothing — this mirror's D1-class rule), null-valued readings keeping group index
/// AND role slot, role numbering over power candidates only (the pre-cut all-sensors
/// assignment — this mirror's documented drift shape), occurrence suffixes + kind-slug
/// fallback, refresh-failed nodes keeping their index, glitch values publishing nothing,
/// identifier-sorted hardware with Super I/O + mainboard sharing the motherboard index space,
/// the unavailable-monitor case (#36 — the WMI fallback stays identity-only, never a key)
/// and the fabricated-zero case (#53 F1 warn-only / #56 F5 text-only flag — the keys stay
/// on both sides).</description></item>
/// <item><description><b>macOS mirror</b> (#111 — the SystemPowerCollector pair): the
/// state machine's per-scenario agreement (valid wall input on AC, consistency failure,
/// telemetry block missing, battery discharge, incoherent amperage, ioreg unavailable, no
/// battery node, unreadable ExternalConnected) — one machine, one possible key, so the
/// contract pins the AGREEMENT per power-state scenario plus the literal derivation.</description></item>
/// </list>
/// Note on the D1 fixture: #49's issue body quotes the pre-#45 expectation
/// (acpitz + nct6775 → <c>motherboard-1.power1</c>, because temperature-only devices used to
/// occupy an index slot). #45's power-only cut flipped that rule — temp*/fan* files now
/// confer nothing — so today's correct agreement is <c>motherboard-0.power1</c>; the
/// contract pins the AGREEMENT and the current derivation, which is what catches the drift
/// in either direction (one side re-admitting temp-only membership, or dropping V×I membership).
/// </para>
/// <para>
/// Note on calculated keys (#84): the <c>calculated.&lt;subsystem&gt;.&lt;name&gt;</c> key
/// shape is deliberately OUTSIDE this mirror contract — calculated sensors are derived
/// readings (formula engine #86 / test feed), produced by NEITHER the collectors NOR the
/// diagnose probes, so the collector-vs-dry-run key space never carries them and the diff
/// below is unaffected by the new grammar. The calculated contract is pinned where the
/// shape lives (SensorKeysTests), on the publication surfaces it flows through
/// (MqttTopicLayoutTests / HaDiscoveryConfigBuilderTests / FilterServiceTests) and in the
/// end-to-end test feed (EndToEndPipelineTests); if a future ticket ever makes a probe
/// claim calculated keys, THIS is the test that must grow the row.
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
    private static IReadOnlyList<string> PublishedKeys(IReadOnlyList<SensorSample> sensors) =>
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

    // ---- LHM (Windows): LhmCollector <-> WindowsLhmProbe ----

    /// <summary>
    /// Runs the REAL collector and the REAL probe against the SAME <see cref="FakeHardwareMonitor"/>
    /// double — the production seam both sides consume (the Windows analogue of #49's shared
    /// sysfs tree / process runner): the collector reads the snapshot first, the probe's one-shot
    /// read sees the same world afterwards. The WMI double carries a reportable identity — in the
    /// open-failure case that proves the #36 fallback stays identity-only (no sensor ever enters
    /// the key space); with the monitor open it is never queried. The probe is config-agnostic
    /// (the dry run answers "what WOULD the collector publish"), so the collector runs with
    /// default options — every group enabled; the contract is about key derivation, the toggles
    /// are collector configuration behavior (pinned by the unit suites). No <see cref="ColonNameFact"/>
    /// is needed here: the fixture is in-memory (LHM identifier paths like <c>/intelcpu/0</c>
    /// never touch a filesystem, so the <c>:</c>-in-names Windows boundary does not apply).
    /// </summary>
    private static async Task<(IReadOnlyList<string> Published, IReadOnlyList<string> DryRun)> RunLhmAsync(FakeHardwareMonitor monitor)
    {
        var collector = new LhmCollector(
            new CapturingLogger<LhmCollector>(),
            new CollectorOptions(),
            monitor,
            new FakeWmiSystemInfo(new WmiSystemInfoSnapshot("AMD Ryzen 7 5800X", "Microsoft Windows 11 Pro")));
        var probe = new WindowsLhmProbe(monitor);

        return (PublishedKeys(await collector.ReadAsync()), DryRunKeys(await probe.ProbeAsync()));
    }

    /// <summary>
    /// The LHM mirror's D1-class rule (membership by exposure, #45 power-only cut): a
    /// temperature-only Super I/O node sorted BEFORE a power-exposing one must occupy no index
    /// slot. Drift detection: if either side re-admits non-power sensors to the group membership
    /// (the pre-#45 rule the probe originally mirrored), the power node's index shifts to
    /// motherboard-1 on exactly one side and the diff fails; the literal pins the post-#45
    /// agreement (<c>motherboard-0.board_power</c> — temp files confer nothing).
    /// </summary>
    [Fact]
    public async Task Lhm_TempOnlyNode_OccupiesNoIndexOnBothSides()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/it8665e/0", "Nuviton NCT69XX",
                HardwareFixture.Temperature("/lpc/it8665e/0/temperature/0", "Temperature", 40.0)), // sorts first — confers nothing
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/nct6797d/0", "Nuvoton NCT6797D",
                HardwareFixture.Power("/lpc/nct6797d/0/power/0", "Board Power", 18.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "motherboard-0.board_power");
    }

    /// <summary>
    /// Stability rule (the mirror's answer to N4 — read success must not shift keys): a
    /// null-valued reading (MSR/ECE power without admin) keeps its node's ROLE slot — role
    /// numbering runs over all candidates, nulls included. Two same-named power sensors, the
    /// first unreadable: the readable one keeps <c>…power1</c>. Drift detection: if either side
    /// numbers roles over SURVIVING sensors only, the readable sensor becomes the bare role —
    /// the diff fails; the literal (…power1, NOT …power) also catches a coordinated change.
    /// </summary>
    [Fact]
    public async Task Lhm_NullValuedSensor_KeepsRoleSlot_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", null), // MSR/ECE needs admin — consumes role0
                HardwareFixture.Power("/amdcpu/0/power/1", "CPU Package Power", 50.0)), // keeps role1
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "cpu-0.cpu_package_power1");
    }

    /// <summary>
    /// Stability rule, group-index half: a node whose power reading is null (the MSR/ECE-without-admin
    /// case) keeps its group index — membership is decided by EXPOSURE, not survival. The readable
    /// <c>/amdcpu/1</c> keeps <c>cpu-1</c>. Drift detection: if either side drops unreadable nodes
    /// from the index space, the readable key shifts to cpu-0 — the diff fails; the literal pins
    /// the slot-keeping agreement (the D1-class rule for the LHM mirror's index space).
    /// </summary>
    [Fact]
    public async Task Lhm_UnreadableNode_KeepsGroupIndex_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", null)), // occupies cpu-0, publishes nothing
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/1", "AMD Ryzen 9 7950X",
                HardwareFixture.Power("/amdcpu/1/power/0", "CPU Package Power", 50.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "cpu-1.cpu_package_power");
    }

    /// <summary>
    /// Role numbering counts POWER candidates only (the post-#45 cut — this mirror's documented
    /// drift shape: the pre-cut probe mirrored the all-sensors assignment). A same-named
    /// temperature sensor must not consume the bare role and suffix the power sensor. Drift
    /// detection: if either side regresses to all-sensors role numbering, the power key becomes
    /// <c>package_power0</c> on that side — the diff fails; the literal pins the bare role.
    /// </summary>
    [Fact]
    public async Task Lhm_SameNamedTemperatureSensor_DoesNotConsumeRoleSlot_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "Package Power", 55.0), // same name — not a candidate
                HardwareFixture.Power("/intelcpu/0/power/0", "Package Power", 65.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "cpu-0.package_power");
    }

    /// <summary>
    /// Occurrence suffixes for repeated roles, in stable sensor-identifier order (deliberately
    /// unsorted enumeration: <c>…/power/1</c> is listed FIRST). Drift detection: a side that
    /// stops suffixing repeated roles (bare collisions) diverges from the other; the literal
    /// pins the numbered pair. Note the contract pins the key SET — which sensor carries which
    /// suffix (the enumeration-order mapping) is pinned per side by the unit suites
    /// (LhmCollectorTests / WindowsLhmProbeTests value assertions).
    /// </summary>
    [Fact]
    public async Task Lhm_RepeatedPowerRoles_GetNumberedSuffixes_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/it8665e/0", "Nuviton NCT69XX",
                HardwareFixture.Power("/lpc/it8665e/0/power/1", "Power", 45.0), // enumerated first — still power1
                HardwareFixture.Power("/lpc/it8665e/0/power/0", "Power", 40.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "motherboard-0.power0", "motherboard-0.power1");
    }

    /// <summary>
    /// Kind-slug fallback: sensor names that sanitize to nothing (<c>"???"</c>, empty) fall back
    /// to the kind slug ("power" post-#45) — and the two fallback roles collide, so they get
    /// occurrence suffixes. Drift detection: a side that drops the slug fallback (or stops
    /// numbering the collided fallback roles) diverges — the diff fails; the literal pins the
    /// numbered slug pair.
    /// </summary>
    [Fact]
    public async Task Lhm_UnsanitizableNames_FallBackToKindSlug_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Motherboard, "/motherboard", "ASUS ROG STRIX",
                HardwareFixture.Power("/motherboard/power/0", "???", 40.0),
                HardwareFixture.Power("/motherboard/power/1", string.Empty, 41.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "motherboard-0.power0", "motherboard-0.power1");
    }

    /// <summary>
    /// Refresh-failed node keeps its group index (its sensor set is unknown until the refresh
    /// succeeds — the known review-m2 limit): the failed GPU occupies gpu-0, the readable GPU
    /// continues at gpu-1. Drift detection: if either side drops refresh-failed nodes from the
    /// index space, the readable key shifts to gpu-0 — the diff fails; the literal pins the
    /// slot-keeping agreement.
    /// </summary>
    [Fact]
    public async Task Lhm_RefreshFailedNode_KeepsGroupIndex_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.FailedUpdate(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090"),
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/1", "NVIDIA GeForce RTX 4080",
                HardwareFixture.Power("/gpu-nvidia/1/power/0", "GPU Package", 180.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "gpu-1.gpu_package");
    }

    /// <summary>
    /// Glitch values publish nothing on either side (the collector's validation, mirrored inline
    /// by the probe): negative power is a glitch (#45 — power-only cut, the pre-cut temperature
    /// exception is gone), non-finite values are glitches; the healthy sibling still publishes.
    /// Drift detection: a validation rule change on one side (negative tolerated, non-finite
    /// passed through) publishes/claims a key the other side lacks — the diff fails; the literal
    /// pins the surviving healthy key alone.
    /// </summary>
    [Fact]
    public async Task Lhm_GlitchValues_PublishNothingOnEitherSide_HealthySurvives()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Power("/intelcpu/0/power/0", "Negative Power", -5.0),      // glitch — power cannot be negative
                HardwareFixture.Power("/intelcpu/0/power/1", "NonFinite Power", double.NaN), // glitch — non-finite
                HardwareFixture.Power("/intelcpu/0/power/2", "Valid Power", 65.0)),
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "cpu-0.valid_power");
    }

    /// <summary>
    /// Baseline mirror surface on one natural machine tree (deliberately unsorted hardware list):
    /// identifier-sorted instances, per-group indices over the contributing nodes, membership by
    /// exposure (the null-valued AMD CPU holds cpu-0 — Intel continues at cpu-1), temp/fan/voltage-
    /// only nodes conferring nothing (#45 cut — the temp-only GPU and the fan/voltage-only Super
    /// I/O chip take no slot), Super I/O + mainboard kinds sharing the motherboard index space,
    /// the memory node (DIMM temperature) contributing nothing (no memory power source), and the
    /// storage group. Drift detection: any rule change on one side (ordering, membership, group
    /// mapping, index counting) diverges the key sets.
    /// </summary>
    [Fact]
    public async Task Lhm_MixedHardwareTree_BothSidesAgree()
    {
        var monitor = new FakeHardwareMonitor(hardware:
        [
            HardwareFixture.Hardware(MonitorHardwareKind.Storage, "/nvme/0", "Samsung SSD 990 PRO",
                HardwareFixture.Power("/nvme/0/power/0", "Composite Power", 4.5)),
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                HardwareFixture.Temperature("/intelcpu/0/temperature/0", "CPU Package", 55.0),
                HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 125.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Motherboard, "/motherboard", "ASUS ROG STRIX",
                HardwareFixture.Power("/motherboard/power/0", "System Power", 12.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/nct6797d/0", "Nuvoton NCT6797D",
                HardwareFixture.Power("/lpc/nct6797d/0/power/0", "Board Power", 18.0),
                HardwareFixture.Fan("/lpc/nct6797d/0/fan/1", "System Fan #1", 900.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/1", "NVIDIA GeForce RTX 4080",
                HardwareFixture.Power("/gpu-nvidia/1/power/0", "GPU Package", 180.0)),
            HardwareFixture.Hardware(MonitorHardwareKind.Memory, "/memory/channelA-d", "Team Group DDR5",
                HardwareFixture.Temperature("/memory/channelA-d/temperature/0", "Temperature", 42.0)), // no power source — nothing
            HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/amdcpu/0", "AMD Ryzen 7 7800X3D",
                HardwareFixture.Power("/amdcpu/0/power/0", "CPU Package Power", null)), // holds cpu-0, publishes nothing
            HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                HardwareFixture.Temperature("/gpu-nvidia/0/temperature/7", "GPU Hot Spot", 70.0)), // temp-only — no gpu slot
            HardwareFixture.Hardware(MonitorHardwareKind.SuperIO, "/lpc/it8665e/0", "Nuviton NCT69XX",
                HardwareFixture.Fan("/lpc/it8665e/0/fan/0", "Chassis Fan", 1100.0),
                HardwareFixture.Voltage("/lpc/it8665e/0/voltage/0", "+12 V", 12.1)), // fan/voltage-only — confers nothing
        ]);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun,
            "cpu-1.cpu_package_power",     // /amdcpu/0 (null power) holds cpu-0 — Intel continues at cpu-1
            "gpu-0.gpu_package",           // /gpu-nvidia/0 exposes temperature only — no gpu slot; the RTX 4080 takes gpu-0
            "motherboard-0.board_power",   // Super I/O + mainboard kinds share the motherboard index space …
            "motherboard-1.system_power",  // … the fan/voltage-only chip took no slot
            "storage-0.composite_power");  // the storage device does not inflate the other groups' indices
    }

    /// <summary>
    /// Monitor unavailable (the VM/locked-down case — #36's surface): the collector's WMI
    /// fallback reports basic identity ONLY (no sensor ever enters the key space) and the probe
    /// reports the unavailable section with no sources — neither side may publish a key. Drift
    /// detection: if either side starts claiming keys for a dead monitor (e.g. the fallback
    /// leaking identity as sensors), the diff fails.
    /// </summary>
    [Fact]
    public async Task Lhm_MonitorUnavailable_NoKeysOnEitherSide()
    {
        var monitor = new FakeHardwareMonitor(openSucceeds: false, unavailableReason: "AccessException: driver load denied");

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun);
    }

    /// <summary>
    /// Fabricated zeros (the #53 F1 / #56 F5 surface): PawnIO definitively absent — LHM
    /// zero-fills the CPU-side reads. Today's contract: the collector PUBLISHES the fabricated
    /// 0 W (warn-once, never suppress — F1) and the probe KEEPS the dry-run keys, flagging only
    /// the report text (#56 F5 — suppression is F2a/upstream territory). Drift detection: a
    /// suppression implemented on one side only, or the all-zero flag leaking into key
    /// derivation, diverges the key sets — the diff fails; the literal pins the both-sides
    /// agreement (the GPU key rides the unaffected user-mode path).
    /// </summary>
    [Fact]
    public async Task Lhm_FabricatedZeroCpu_Ring0Absent_KeysStayOnBothSides()
    {
        var monitor = new FakeHardwareMonitor(
            hardware:
            [
                HardwareFixture.Hardware(MonitorHardwareKind.Cpu, "/intelcpu/0", "Intel Core i9-14900K",
                    HardwareFixture.Power("/intelcpu/0/power/0", "CPU Package Power", 0.0)), // the fabricated read
                HardwareFixture.Hardware(MonitorHardwareKind.Gpu, "/gpu-nvidia/0", "NVIDIA GeForce RTX 4090",
                    HardwareFixture.Power("/gpu-nvidia/0/power/0", "GPU Package", 250.0)),    // user-mode path — unaffected
            ],
            ring0DriverInstalled: false);

        var (published, dryRun) = await RunLhmAsync(monitor);
        AssertContract(published, dryRun, "cpu-0.cpu_package_power", "gpu-0.gpu_package");
    }

    /// <summary>
    /// Radeon card (#32 gap shape, #64 reporting): the collector discovers it (PCI 0x1002)
    /// but every power read misses — the radeon hwmon chip carries no power channel — so the
    /// card keeps its gpu-0 slot and the nvidia-smi row continues at gpu-1 on BOTH sides.
    /// Drift detection: if the probe's driver-aware reporting starts claiming keys for a
    /// radeon card (or drops the card's slot), the diff fails; the literal pins the
    /// slot-keeping agreement that #64's new label/detail lines must not disturb.
    /// </summary>
    [Fact]
    public async Task Gpu_RadeonCard_KeepsIndexSlot_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x1002");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/name", "radeon");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/temp1_input", "61000"); // #32 verified shape:
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/pwm1", "128"); // temperature/PWM/
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/freq1_input", "840000000"); // frequency/voltage
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/in0_input", "1050"); // — and NO power file

        var (published, dryRun) = await RunGpuAsync(fixture, "42.5", nvidiaToolOnPath: true);
        AssertContract(published, dryRun, "gpu-1.core_power");
    }

    /// <summary>
    /// iccsense nouveau card (#32 shape, #64 surfacing): the kernel DOES expose
    /// power1_input on the nouveau hwmon chip — but the collector never discovers 0x10de,
    /// so neither side may publish it, and the probe's new NOT COLLECTED line consumes no
    /// instance index (the smi row stays gpu-0). Drift detection: if the probe's nouveau
    /// line starts claiming the iccsense power — or consumes an index slot, shifting the
    /// smi key — the diff fails. This is the contract math for #64's reporting lines.
    /// </summary>
    [Fact]
    public async Task Gpu_NouveauIccsensePower_NeverLeaksToKeys_BothSidesAgree()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/drm/card0/device/vendor", "0x10de");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/name", "nouveau");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/temp1_input", "52000");
        fixture.WriteFile("class/drm/card0/device/hwmon/hwmon0/power1_input", "65000000"); // exists — deliberately not collected (#32)

        var (published, dryRun) = await RunGpuAsync(fixture, "42.5", nvidiaToolOnPath: true);
        AssertContract(published, dryRun, "gpu-0.core_power"); // the smi row — the nouveau line contributed nothing and took no slot
    }

    // ---- macOS (#111): SystemPowerCollector <-> MacOSSystemPowerProbe ----
    //
    // The macOS mirror's shape differs from the enumerated ones above: there is exactly ONE
    // machine (one possible key — system-0.system_power, index 0 by construction) and the
    // selection is a STATE MACHINE over the ioreg facts, not a discovery enumeration. The
    // contract therefore pins the AGREEMENT per power-state scenario: the collector
    // publishes the key iff the probe's dry run claims it. Both sides run against the SAME
    // FakeProcessRunner stdout (the #118 dump fixtures — shared with the collector suite)
    // and the probe is config-agnostic (the collector runs with default options — every
    // group enabled, the mirror contract's established posture). The literal expectations
    // additionally pin today's derivation (the state machine's table).

    private static async Task<(IReadOnlyList<string> Published, IReadOnlyList<string> DryRun)> RunSystemPowerAsync(string? stdout)
    {
        // One process-runner double for both sides (the same production seam): the
        // collector and the probe answer the SAME ioreg world.
        var processRunner = new FakeProcessRunner(stdout);
        var collector = new SystemPowerCollector(
            new CapturingLogger<SystemPowerCollector>(),
            new CollectorOptions(),
            processRunner);
        var probe = new MacOSSystemPowerProbe(processRunner);

        return (PublishedKeys(await collector.ReadAsync()), DryRunKeys(await probe.ProbeAsync()));
    }

    /// <summary>
    /// The AC branch's happy path (the ticket's table, row "On AC"): wall input selected,
    /// #53 consistency check passed → both sides publish <c>system-0.system_power</c>.
    /// Drift detection: a selection/validation rule change on one side (the probe reordering
    /// the checks, the collector widening the bounds) diverges the key sets.
    /// </summary>
    [Fact]
    public async Task MacOS_OnAC_ValidTelemetry_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            isCharging: "No",
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        AssertContract(published, dryRun, "system-0.system_power");
    }

    /// <summary>
    /// The #53 consistency check failing: the collector trusts nothing and publishes
    /// nothing — the probe must claim NOTHING either (a dry run that claimed the key here
    /// would promise a sensor the collector never emits). Drift detection: the probe
    /// dropping the consistency rule (or the collector keeping a lenient variant) diverges.
    /// </summary>
    [Fact]
    public async Task MacOS_OnAC_ConsistencyFailed_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            systemPowerIn: "10000",
            systemVoltageIn: "20000",
            systemCurrentIn: "100")); // 2000 mW product vs 10000 mW reading — far outside tolerance

        AssertContract(published, dryRun);
    }

    /// <summary>
    /// The version-volatile telemetry layout missing on AC: neither side may publish (the
    /// wall-input source cannot deliver). Drift detection: either side inventing a value
    /// (a zero-fill, a guessed default) diverges — the #53 never-fabricate rule on both.
    /// </summary>
    [Fact]
    public async Task MacOS_OnAC_TelemetryBlockMissing_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "Yes",
            includeTelemetryBlock: false));

        AssertContract(published, dryRun);
    }

    /// <summary>
    /// The battery branch's happy path (the ticket's table, row "On battery"): discharge
    /// selected (negative amperage, in-band facts) → both sides publish. Drift detection:
    /// a sign/band rule change on one side diverges the key sets.
    /// </summary>
    [Fact]
    public async Task MacOS_OnBattery_Discharging_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: "-3000"));

        AssertContract(published, dryRun, "system-0.system_power");
    }

    /// <summary>
    /// The battery branch's incoherence defense: ExternalConnected = No with a non-negative
    /// amperage contradicts the state (a battery-powered machine always draws current) —
    /// neither side publishes. Drift detection: the probe dropping the incoherence rule
    /// (claiming a key the collector degrades on) diverges.
    /// </summary>
    [Fact]
    public async Task MacOS_OnBattery_IncoherentAmperage_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "No",
            voltage: "12000",
            instantAmperage: "0")); // zero on battery — state-incoherent

        AssertContract(published, dryRun);
    }

    /// <summary>
    /// The tool unavailable (ioreg missing/failed/timed out): the collector degrades to no
    /// sensor, the probe to its verdict-only section — neither side may publish. Drift
    /// detection: either side claiming a key for a failed tool run diverges.
    /// </summary>
    [Fact]
    public async Task MacOS_IRegUnavailable_NoKeysOnEitherSide()
    {
        var (published, dryRun) = await RunSystemPowerAsync(stdout: null);

        AssertContract(published, dryRun);
    }

    /// <summary>
    /// The desktop-Mac shape (no AppleSmartBattery node in the dump): the collector's facts
    /// are all unreadable → no sensor; the probe reports the absent node → no keys. Drift
    /// detection: either side anchoring on a look-alike node (AppleSmartBatteryPack) and
    /// publishing diverges.
    /// </summary>
    [Fact]
    public async Task MacOS_NoBatteryNode_NoKeysOnEitherSide()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(includeBatteryNode: false));

        AssertContract(published, dryRun);
    }

    /// <summary>
    /// The state machine's anchor fact unreadable (no ExternalConnected): neither source can
    /// be selected — the collector degrades ("never guessed"), the probe claims nothing.
    /// Drift detection: either side guessing a source (e.g. defaulting to wall input)
    /// diverges the key sets.
    /// </summary>
    [Fact]
    public async Task MacOS_ExternalConnectedUnreadable_BothSidesAgree()
    {
        var (published, dryRun) = await RunSystemPowerAsync(SystemPowerCollectorTests.IRegDump(
            externalConnected: "0", // an integer shape — the parsers only accept Yes/No
            voltage: "12000",
            instantAmperage: "-3000",
            systemPowerIn: "2695",
            systemVoltageIn: "20030",
            systemCurrentIn: "134"));

        AssertContract(published, dryRun);
    }
}
