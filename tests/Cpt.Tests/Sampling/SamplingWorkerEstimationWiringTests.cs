using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
using Cpt.Core.Sensors;
using Cpt.Host;
using Cpt.Tests.Mqtt;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cpt.Tests.Sampling;

/// <summary>
/// Host wiring of the formula engine (tickets #86/#87/#116): the sampling loop resolves the
/// alias parts (config <c>aliases</c>, #83/#85) and evaluates <see cref="FormulaEngine"/>
/// between the filter pipeline and everything downstream — once the MANDATORY cpu_power
/// part resolves (#116 cpu gating), the
/// overall joins the cycle's set as a REGULAR sensor (<c>calculated.system.overall</c>,
/// the #84 calculated contract: the stdout table, the per-sensor debug lines and the
/// publisher hand-off all see it); an unresolved OPTIONAL part is EXCLUDED from the
/// measured sum (the overall publishes WITHOUT it) + warns once; the mandatory part
/// unresolved publishes NOTHING + warns once per part (the #53 blocking posture, the
/// two advice variants distinguished); the
/// remaining conditions (non-finite result, invalid fixed watts, topic-key collision with
/// the overall key) follow their established warn-once postures. Both engine inputs come
/// from ONE cycle's publishable set (the engine's value-source contract). The estimation
/// config AND the alias map flow from the same <see cref="AppOptions"/> snapshot as
/// everything else.
/// <para>
/// The internal worker seam defaults the estimation to DISABLED (the wiring posture the
/// pre-#87 wiring tests pin — see the seam constructor's remarks); these tests pass
/// <see cref="EstimationOptions"/> / the alias map explicitly.
/// </para>
/// </summary>
public class SamplingWorkerEstimationWiringTests
{
    private static readonly SensorSample CpuPower =
        SamplingTestDoubles.Sensor("cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, 62.5, "CPU Package Power");

    private static readonly SensorSample GpuPower =
        SamplingTestDoubles.Sensor("gpu-0.core_power", ComponentGroup.Gpu, SensorType.Power, 45.0, "GPU Core Power");

    private static readonly SensorSample BoardPower =
        SamplingTestDoubles.Sensor("motherboard-0.power1", ComponentGroup.Motherboard, SensorType.Power, 10.0, "Board Power");

    private static readonly string OverallKey = SamplingWorker.OverallSensorKey; // calculated.system.overall

    // Both parts mapped 1:1 to the cycle's sensors (the happy-path alias config).
    private static Dictionary<string, string> BothPartsMapped() => new(StringComparer.Ordinal)
    {
        ["cpu-0.package_power0"] = "cpu_power",
        ["gpu-0.core_power"] = "gpu_power",
    };

    // Default estimation config: efficiency 0.9, fixed watts ram 5 + storage 3 +
    // fans 4 + usb_peripherals 2 = 14 W.
    private static EstimationOptions DefaultEstimation() => new();

    // Ticket #88: the publish config that restores the PRE-#88 visibility posture (every
    // collected sensor reaches the publisher/table): the raw UNALIASED hardware sensors
    // are OFF by default now. These tests pin the FORMULA wiring, not the publish gate,
    // so the tests whose assertions depend on unaliased raw sensors appearing opt them
    // back in explicitly. (Tests where every asserted sensor is aliased — or the gate is
    // the point — need no shift; the gate's own pins live in
    // SamplingWorkerPublishDefaultsTests.)
    private static PublishOptions PublishRaw() => new() { Hardware = true };

    [Fact]
    public async Task ExecuteAsync_InjectsTheOverallSensor_Everywhere()
    {
        // (62.5 + 45) / 0.9 + 14 — the overall reaches the publisher AND the stdout
        // table AND the per-sensor debug line, as a regular Power sensor (unit W,
        // kind Calculated — the #84 calculated contract).
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: BothPartsMapped());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(
            () => publisher.Batches.Count >= 2,
            because: "every cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        // Every cycle's batch carries the measured sensors AND the overall.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");
            var overall = Assert.Single(batch, s => s.Key == OverallKey);
            Assert.Equal(107.5 / 0.9 + 14, overall.Value); // exact double expression
            Assert.Equal(SensorType.Power, overall.Type);
            Assert.Equal("W", overall.Unit); // Type-derived: the HA device-class contract
            Assert.Equal(SensorKind.Calculated, overall.Kind);
            Assert.Equal("System Overall Power", overall.Name);
        });

        // ...and so does the stdout table (the first cycle's table — the loop keeps
        // ticking, so later cycles add further entries).
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Contains(OverallKey, information.Message, StringComparison.Ordinal);

        // The per-sensor debug line carries the overall at display precision (2
        // decimals, SensorTableFormatter.FormatValue): 107.5/0.9 + 14 = 133.444...
        var debug = logger.Entries.First(e =>
            e.Level == LogLevel.Debug && e.Message.Contains(OverallKey, StringComparison.Ordinal));
        Assert.Contains("133.44", debug.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_UnmappedOptionalPart_PublishesTheOverallWithoutIt_AndWarns()
    {
        // #116 cpu gating: only the cpu part is mapped — the gpu part is UNMAPPED,
        // so it is EXCLUDED from the measured sum: the overall publishes WITHOUT it
        // (62.5 / 0.9 + 14 — no zero-fill, no fabrication) + a warning per unresolved
        // optional part (once per RUN: the #19 gate suppresses identical repeats
        // until the backoff) — "computed WITHOUT it", NOT "NOT published". The
        // RESOLVED part never warns — only the unresolved one is a condition.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cpu-0.package_power0"] = "cpu_power", // gpu_power: nothing mapped
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: aliases, publishOptions: PublishRaw()); // the gpu sensor is UNALIASED — opt the raw set in

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // The measured sensors publish AND the overall — computed without the gpu part.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");
            var overall = Assert.Single(batch, s => s.Key == OverallKey);
            Assert.Equal(62.5 / 0.9 + 14, overall.Value); // exact double expression
        });

        // The unmapped-optional-part warning: once per RUN, with the "add an alias"
        // advice + the "computed WITHOUT it" consequence — and ONLY for the
        // unresolved part.
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var unmapped = Assert.Single(warnings, w => w.Message.Contains("formula part 'gpu_power'", StringComparison.Ordinal));
        Assert.Contains("No sensor is mapped to formula part 'gpu_power'", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("add an alias", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("computed WITHOUT", unmapped.Message, StringComparison.Ordinal); // #116 consequence
        Assert.DoesNotContain("NOT published", unmapped.Message, StringComparison.Ordinal); // optional — not blocking
        Assert.Contains(OverallKey, unmapped.Message, StringComparison.Ordinal); // the consequence is named
        Assert.DoesNotContain(warnings, w => w.Message.Contains("'cpu_power'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_MappedAbsentOptionalKey_PublishesTheOverallWithoutIt_AndWarnsWithTheHardwareVariant()
    {
        // #116 cpu gating: the alias for gpu_power points at a key this machine does
        // not publish (a config written for another machine — a runtime data
        // condition, not a config error): the optional part is EXCLUDED from the
        // measured sum — the overall publishes WITHOUT it (62.5 / 0.9 + 14) — with
        // the MAPPED-ABSENT advice variant (check hardware/config — NOT "add
        // an alias"), once per RUN, and the #116 "computed WITHOUT it" consequence.
        var collector = new StubSensorCollector("stub", CpuPower); // no gpu sensor at all
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cpu-0.package_power0"] = "cpu_power",
            ["gpu-0.absent_power"] = "gpu_power", // mapped, but absent on this machine
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: aliases);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            var overall = Assert.Single(batch, s => s.Key == OverallKey);
            Assert.Equal(62.5 / 0.9 + 14, overall.Value); // the gpu part excluded (0 W)
        });

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var absent = Assert.Single(warnings, w => w.Message.Contains("formula part 'gpu_power'", StringComparison.Ordinal));
        Assert.Contains(
            "Mapped sensor key 'gpu-0.absent_power' for formula part 'gpu_power' is absent on this machine",
            absent.Message, StringComparison.Ordinal);
        Assert.Contains("check the hardware", absent.Message, StringComparison.Ordinal);
        Assert.Contains("computed WITHOUT", absent.Message, StringComparison.Ordinal); // #116 consequence
        Assert.DoesNotContain("add an alias", absent.Message, StringComparison.Ordinal); // the variants stay distinct
    }

    [Fact]
    public async Task ExecuteAsync_UnmappedCpuPart_PublishesNothing_AndWarnsBlocking()
    {
        // #116 cpu gating, blocking side: cpu_power is MANDATORY — unmapped, the
        // cycle publishes NO overall (no zero-fill, no fabrication) + the blocking
        // warning ("MANDATORY" + "NOT published"), once per RUN. gpu_power resolving
        // does NOT unblock — the mandatory part is the gate.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gpu-0.core_power"] = "gpu_power", // cpu_power: nothing mapped
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: aliases);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.DoesNotContain(batch, s => s.Key == OverallKey));

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var unmapped = Assert.Single(warnings, w => w.Message.Contains("formula part 'cpu_power'", StringComparison.Ordinal));
        Assert.Contains("No sensor is mapped to formula part 'cpu_power'", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("MANDATORY", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("add an alias", unmapped.Message, StringComparison.Ordinal);
        Assert.Contains("NOT published", unmapped.Message, StringComparison.Ordinal); // blocking consequence
        Assert.Contains(OverallKey, unmapped.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_MappedAbsentCpuKey_PublishesNothing_AndWarnsBlocking()
    {
        // #116 cpu gating, blocking side (mapped-absent variant): the cpu alias
        // points at a key this machine does not publish — the mandatory part's data
        // is missing, so NO overall + the blocking MAPPED-ABSENT advice variant.
        var collector = new StubSensorCollector("stub", GpuPower); // no cpu sensor at all
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["cpu-0.absent_power"] = "cpu_power", // mapped, but absent on this machine
            ["gpu-0.core_power"] = "gpu_power",
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: aliases);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch => Assert.DoesNotContain(batch, s => s.Key == OverallKey));

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var absent = Assert.Single(warnings, w => w.Message.Contains("formula part 'cpu_power'", StringComparison.Ordinal));
        Assert.Contains(
            "Mapped sensor key 'cpu-0.absent_power' for formula part 'cpu_power'",
            absent.Message, StringComparison.Ordinal);
        Assert.Contains("MANDATORY", absent.Message, StringComparison.Ordinal);
        Assert.Contains("check the hardware", absent.Message, StringComparison.Ordinal);
        Assert.Contains("NOT published", absent.Message, StringComparison.Ordinal); // blocking consequence
    }

    [Fact]
    public async Task ExecuteAsync_EstimationDisabled_NoOverallAndSilent()
    {
        // estimation.enabled: false — no overall anywhere and NOT EVEN the
        // unresolved-part warnings (a disabled engine is a decision, not a
        // condition). No aliases are configured: with estimation ENABLED this is
        // exactly the unmapped-part posture (no overall + warnings); disabled = silent.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: new EstimationOptions { Enabled = false },
            publishOptions: PublishRaw()); // no aliases configured — the raw sensors are the assertion's subject

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 2, because: "cycles keep running");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0");
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power");
            Assert.DoesNotContain(batch, s => s.Key == OverallKey);
        });
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Message.Contains(OverallKey, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ExecuteAsync_DuplicateKeys_DroppedFromTheFormulaInput()
    {
        // Two collectors claim one key (the registration bug the duplicate-key guard
        // warns about): the publisher drops BOTH copies — and the formula must not
        // feed on what the publisher drops either (the engine's input is the
        // PUBLISHABLE set): the mapped cpu key is absent there, so the MANDATORY
        // part (#116) resolves MAPPED-ABSENT and the cycle publishes NO overall.
        var first = new StubSensorCollector("first", CpuPower);
        var second = new StubSensorCollector("second", CpuPower, GpuPower); // same key claimed twice
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [first, second], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: BothPartsMapped(), publishOptions: PublishRaw()); // the drop being pinned is the GUARD's, not the gate's

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => first.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == "cpu-0.package_power0"); // guard drops both
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "gpu-0.core_power"); // the unambiguous sensor publishes
            Assert.DoesNotContain(batch, s => s.Key == OverallKey);
        });

        var absent = Assert.Single(
            logger.Entries.Where(e => e.Level == LogLevel.Warning),
            w => w.Message.Contains("formula part 'cpu_power'", StringComparison.Ordinal));
        Assert.Contains(
            "Mapped sensor key 'cpu-0.package_power0' for formula part 'cpu_power'",
            absent.Message, StringComparison.Ordinal);
        Assert.Contains("is absent on this machine", absent.Message, StringComparison.Ordinal);
        Assert.Contains("MANDATORY", absent.Message, StringComparison.Ordinal);     // #116: the blocking marker
        Assert.Contains("NOT published", absent.Message, StringComparison.Ordinal); // ...and its consequence
    }

    [Fact]
    public async Task ExecuteAsync_TopicKeyCollisionWithTheOverall_SkipsInjectionAndWarnsOnce()
    {
        // An explicit user topic_key override resolving to the overall key wins (the
        // established "explicit user intent beats a default rule" posture): the
        // override sensor is published under the overall key, the INJECTED overall
        // is skipped (no duplicate topic/entity) + a Warning, once per run. The
        // overridden sensor is a NON-part sensor (motherboard), so both formula
        // parts still resolve and the collision check is reached.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower, BoardPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var options = new CollectorOptions();
        options.SensorFilters.Overrides["motherboard-0.power1"] = new SensorOverrideOptions
        {
            TopicKey = OverallKey,
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher, options, DefaultEstimation(),
            aliases: BothPartsMapped(), publishOptions: PublishRaw()); // the claimant is unaliased (its POST-override key)

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // The override sensor is published under the overall key — but the INJECTED
        // overall (its own name) is not: exactly one sensor per key, no duplicate topic.
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.DoesNotContain(batch, s => s.Name == "System Overall Power");
            var claimant = Assert.Single(batch, s => s.Key == OverallKey);
            Assert.Equal(10.0, claimant.Value); // the override sensor, not the estimate
        });

        // The collision warning: once per RUN.
        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("already uses the overall key", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);

        // The table carries the override sensor under the overall key — ONE row.
        var information = logger.Entries.First(e => e.Level == LogLevel.Information);
        Assert.Equal(1, CountOccurrences(information.Message, OverallKey));
    }

    [Fact]
    public async Task ExecuteAsync_NonFiniteResult_SuppressesTheOverallAndWarns()
    {
        // Obligation of the #86 review: the engine passes readings through as given
        // and CAN return a non-finite overall (a non-finite sensor value — a
        // collector bug — or an overflow). The wiring must never let a non-finite
        // value reach the state payload: the overall is suppressed for the cycle +
        // warned (#19 gate). The suppression is scoped to the overall — the
        // (buggy) measured reading keeps publishing like any other sensor.
        var brokenCpu = SamplingTestDoubles.Sensor(
            "cpu-0.package_power0", ComponentGroup.Cpu, SensorType.Power, double.PositiveInfinity, "CPU Package Power");
        var collector = new StubSensorCollector("stub", brokenCpu, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: DefaultEstimation(),
            aliases: BothPartsMapped());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 2, because: "cycles keep running");
        await worker.StopAsync(CancellationToken.None);

        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            Assert.Contains(batch, s => s.Key == "cpu-0.package_power0"); // the reading publishes ...
            Assert.DoesNotContain(batch, s => s.Key == OverallKey);       // ... the non-finite overall does not
        });

        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("not finite", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(warnings);
        Assert.All(warnings, w => Assert.Contains(OverallKey, w.Message, StringComparison.Ordinal)); // the consequence is named
    }

    [Fact]
    public async Task ExecuteAsync_InvalidFixedWatts_ContributesZeroAndWarnsOncePerRun()
    {
        // Obligation of the #86 review: the loader filters fixed watts by KEYS only —
        // the VALUES pass through, so an invalid entry is production-reachable. The
        // engine contributes 0 W for it silently (no diagnostic channel); the
        // WIRING warns (once per RUN — a static config condition) and the rest of
        // the formula is unaffected.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var estimation = new EstimationOptions
        {
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal) { ["ram"] = -5 },
        };
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), estimationOptions: estimation,
            aliases: BothPartsMapped());

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => collector.ReadCount >= 3, because: "several cycles must run");
        await worker.StopAsync(CancellationToken.None);

        // The overall is still published — 107.5 / 0.9 + 0 (the invalid ram entry
        // contributes 0 W; no other fixed entries are configured).
        Assert.NotEmpty(publisher.Batches);
        Assert.All(publisher.Batches, batch =>
        {
            var overall = Assert.Single(batch, s => s.Key == OverallKey);
            Assert.Equal(107.5 / 0.9, overall.Value);
        });

        // The warning: once per RUN.
        var warnings = logger.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Message.Contains("estimation.fixed_watts.ram", StringComparison.Ordinal))
            .ToList();
        Assert.Single(warnings);
        Assert.Contains("is invalid", warnings[0].Message, StringComparison.Ordinal);
        Assert.Contains("contributes 0 W", warnings[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublicConstructor_UsesTheEstimationAndAliasConfigFromOptions()
    {
        // The DI constructor reads the estimation section AND the alias map from the
        // SAME IOptions snapshot as the interval and the filter config: a custom
        // efficiency (0.5), a custom fixed map ({ram: 10}) and both aliases flow into
        // the published overall — (62.5 + 45) / 0.5 + 10 = 225.
        var estimation = new EstimationOptions
        {
            VrmEfficiency = 0.5,
            FixedWatts = new Dictionary<string, double>(StringComparer.Ordinal) { ["ram"] = 10 },
        };
        var options = Options.Create(new AppOptions { Estimation = estimation, Aliases = BothPartsMapped() });
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker([collector], options, logger, publisher);

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => publisher.Batches.Count >= 1, because: "the first cycle should run immediately");
        await worker.StopAsync(CancellationToken.None);

        var overall = Assert.Single(publisher.Batches[0], s => s.Key == OverallKey);
        Assert.Equal(107.5 / 0.5 + 10, overall.Value);
    }

    [Fact]
    public async Task SeamConstructor_WithoutEstimationOptions_DoesNotProduceOverall()
    {
        // Pins the documented seam default: no estimationOptions → the estimation is
        // DISABLED (the wiring posture the pre-#87 tests pin) — even with aliases
        // configured, no overall appears and nothing is logged about it.
        var collector = new StubSensorCollector("stub", CpuPower, GpuPower);
        var publisher = new RecordingSensorPublisher();
        var logger = new CapturingLogger();
        var worker = new SamplingWorker(
            [collector], TimeSpan.FromMilliseconds(30), logger, publisher,
            collectorOptions: new CollectorOptions(), aliases: BothPartsMapped()); // no estimationOptions

        await worker.StartAsync(CancellationToken.None);
        await SamplingTestDoubles.WaitUntilAsync(() => publisher.Batches.Count >= 1, because: "the cycle should enqueue");
        await worker.StopAsync(CancellationToken.None);

        Assert.DoesNotContain(publisher.AllSensors, s => s.Key == OverallKey);
        Assert.DoesNotContain(
            logger.Entries,
            e => e.Message.Contains(OverallKey, StringComparison.Ordinal));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }
}