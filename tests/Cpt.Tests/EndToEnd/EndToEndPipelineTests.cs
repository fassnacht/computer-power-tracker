using Cpt.Collectors;
using Cpt.Core.Configuration;
using Cpt.Core.Estimation;
using Cpt.HomeAssistant;
using Cpt.Host;
using Cpt.Mqtt;
using Cpt.Tests.Mqtt;
using Cpt.Tests.Sampling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet.Protocol;
using System.Reflection;

namespace Cpt.Tests.EndToEnd;

/// <summary>
/// The end-to-end pipeline suite (ticket #8): the WHOLE product pipeline — fake hardware
/// collector → sampling loop → filter pipeline → formula engine (overall) → MQTT
/// publishing → Home Assistant discovery — runs IN-PROCESS against MQTTnet's embedded
/// broker (no docker, no network, no real hardware; deterministic on every platform and
/// CI runner).
/// <para>
/// <b>Wiring:</b> the production DI extensions (<c>AddMqttPublishing</c>,
/// <c>AddHomeAssistantDiscovery</c>, <c>AddHostedService&lt;SamplingWorker&gt;</c>) in the
/// production registration order (publishing → discovery → sampling; stop order is the
/// reverse), with the fault-injecting fake registered as the single <c>ISensorCollector</c>.
/// The non-production seams: the embedded broker on a random free loopback port, the pinned
/// device identity (config <c>mqtt.device_name</c> — a production feature, so the runner's
/// hostname never leaks into the topics) and <see cref="OutageInjectingFakeCollector"/>'s
/// fault knobs. The config is built as the same <see cref="AppOptions"/> POCO graph the YAML
/// loader produces (the loader itself is covered by the configuration tests).
/// </para>
/// <para>
/// <b>Timing posture (the repo's hard-won convention — ticket #61's flake classes):</b>
/// every wait is cycle-count-driven — broker-side state groups (one shared timestamp = one
/// sampling cycle), the collector's attempted-read count, or broker-side discovery-burst
/// state. The startup discovery burst is SIZE-NONDETERMINISTIC (the connect-vs-cycle-1
/// race): the first connect re-publishes ALL tracked configs (ticket #5), so the burst is
/// the 5 fresh configs when the connect wins it, or 10 (every config twice) when cycle 1's
/// TrackBatch wins — a count-sensitive settle signal must not assume either size, and the
/// first overall-config capture is NOT a full-burst signal (in the 10-config burst the
/// overall topic is captured twice — the first capture lands mid-burst). The
/// full-burst settle is the drain-empty state PLUS the broker-side total-count
/// discriminator (5 or 10): the drain dequeues a config BEFORE awaiting its publish, so
/// "pending count == 0" alone empties one publish-round-trip BEFORE the last capture and
/// is NOT a settle signal on its own — it only settles the steady-state test's
/// no-new-configs-expected checks. The sampling interval is the config-validated minimum
/// (1 s), the first cycle runs immediately at startup; no assertion depends on
/// wall-clock pacing. The episode arithmetic of every wait is traced in the comments (the
/// shape of <c>SamplingWorkerWarningDedupTests</c> / the #42 integration test).
/// </para>
/// <para>
/// <b>Scenarios:</b>
/// <list type="number">
/// <item><description>The happy path: fake sensors (with the filter pipeline's exclude
/// glob + name/multiplier overrides applied) and the formula engine's calculated overall
/// reach the broker as state topics + retained discovery configs; the formula (1:1 over
/// the ALIASED parts) is verified from the cycle's own published values; graceful
/// shutdown announces <c>offline</c> cleanly.</description></item>
/// <item><description>Steady state: the loop keeps publishing (new cycle groups), the
/// discovery configs do NOT flood (first-seen-keys-only), and the overall recomputes
/// from each cycle's live jittered values.</description></item>
/// <item><description>Ticket #42 through the full loop: a failing collector freezes the
/// discovery absence counting (NO entity removal during the outage — the pre-#42 behavior
/// would have destroyed every entity of the failing collector), the loop survives and keeps
/// warning (ticket #19: exactly one plain warning), and after recovery only the GENUINELY
/// vanished sensor is removed (2-cycle grace) — the overall is unaffected (the formula is
/// 1:1 over the mapped parts; the vanished sensor was never part of it).</description></item>
/// <item><description>Ticket #84's calculated test feed: a second source producing
/// <c>calculated.system.overall</c> flows through the full publication path — state topics +
/// HA discovery configs under the new key grammar (the engine is disabled for the run to
/// isolate the feed's contract — the wire-up is LIVE since #87; the other scenarios and
/// the worker wiring tests pin the engine's live semantics).</description></item>
/// <item><description>Ticket #88's DEFAULT publish set broker-side: with the built-in
/// publish defaults (no <c>publish</c> section in play), the cycle publishes
/// {aliased hardware} ∪ {calculated} only — the raw unaliased sensors never reach the
/// broker (no state topic, no discovery config), the formula still resolves, and every
/// published sample/config carries its <c>kind</c> (the other scenarios opt the raw
/// sensors in explicitly — <c>publish.hardware: true</c> — to pin the full pipeline
/// contract).</description></item>
/// </list>
/// </para>
/// </summary>
public class EndToEndPipelineTests
{
    // The fake sensor set (FakeHardwareCollector's table) after the E2E filter config:
    // sata is excluded (glob), the cpu package sensor carries the name+multiplier override.
    // Internal: the harness's config factory builds the same filter config from these keys.
    internal const string CpuPackageKey = "cpu-0.package_power0";
    internal const string CpuCoreKey = "cpu-0.core_power0";
    internal const string GpuKey = "gpu-0.core_power";
    internal const string NvmeKey = "storage-0.nvme0_power";
    internal const string SataKey = "storage-0.sata0_power"; // excluded — must NEVER be published
    internal const string SystemKey = "system-0.system_power"; // ticket #118: the fake's whole-system power sensor
    internal static readonly string OverallKey = SamplingWorker.OverallSensorKey; // calculated.system.overall — the #87 wiring's production constant

    /// <summary>The keys every complete cycle publishes (5 measured + the calculated overall).</summary>
    private static readonly string[] PublishedKeys = [CpuPackageKey, CpuCoreKey, GpuKey, NvmeKey, SystemKey, OverallKey];

    /// <summary>The keys the DEFAULT publish set (#88) publishes per complete cycle:
    /// {aliased hardware} ∪ {calculated} — the two aliased sensors + the overall; the
    /// raw unaliased sensors (cpu core, nvme) never reach the broker.</summary>
    private static readonly string[] DefaultPublishKeys = [CpuPackageKey, GpuKey, OverallKey];

    /// <summary>The keys every complete cycle publishes in the #84 calculated test-feed
    /// scenario (5 measured + the feed; the engine is disabled in that scenario — see
    /// <see cref="EndToEndPipeline.StartAsync"/>).</summary>
    private const int CalculatedCycleKeyCount = 6;

    // The default estimation config (EstimationOptions defaults): efficiency 0.9, fixed
    // watts ram 5 + storage 3 + fans 4 + usb_peripherals 2 = 14 W.
    private const double Efficiency = 0.9;
    private const double FixedWatts = 14.0;

    [Fact]
    public async Task FullPipeline_FakeHardwareThroughEstimationToBroker_StatesDiscoveryAndGracefulShutdown()
    {
        await using var pipeline = await EndToEndPipeline.StartAsync("cpt-e2e-main");
        var broker = pipeline.Broker;

        // CYCLE ARITHMETIC: the worker's first cycle runs immediately at startup (the
        // PeriodicTimer fires its first tick right away); a complete cycle is a group of 6
        // states sharing ONE timestamp (5 measured sensors — incl. the #118 system-power
        // sensor — + the calculated overall).
        //
        // The discovery conjunct is the broker-side overall-config capture: cycle 1's
        // discovery configs have flowed. That is all THIS test needs — every discovery
        // assertion below is a per-topic contract check on `.First(...)` (count-
        // insensitive: a duplicated config is invisible to them), never a count
        // invariance. It is NOT a full-burst settle signal, though: the startup burst is
        // size-nondeterministic (the connect-vs-cycle-1 race — 6 configs, or 12 when the
        // first connect re-queues all tracked configs; the overall topic is then captured
        // TWICE and its FIRST capture lands mid-burst). The outage test's per-topic
        // snapshot therefore settles on the drain-empty + total-discriminator condition
        // instead (phase A there). (The #42-style ">= 2 configs per topic" fix does NOT
        // transfer here either: the startup config count is nondeterministic — 6 vs 12.)
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Any(group => group.Count == PublishedKeys.Length)
                 && broker.CapturedDiscovery.Any(message => message.Topic == DiscoveryTopicOf(OverallKey)),
            timeoutMilliseconds: 5000,
            because: "cycle 1 (5 measured sensors + the calculated overall) should reach the broker, and cycle 1's discovery configs should be flowing broker-side");

        // --- Cycle 1's state payloads: the full contract per sensor. ---
        var cycle1 = GroupedCycles(broker).First(group => group.Count == PublishedKeys.Length);
        var samples = cycle1.ToDictionary(sample => SensorKeyOf(sample.Topic), sample => sample);
        Assert.Equal(PublishedKeys.Length, samples.Count);
        Assert.False(samples.ContainsKey(SataKey), "the exclude glob must keep the excluded sensor out of the published set");

        foreach (var key in PublishedKeys)
        {
            var sample = samples[key];
            Assert.Equal(StateTopicOf(key), sample.Topic);
            Assert.Equal("W", sample.Unit); // Power type → unit W (SensorTypeExtensions)
            Assert.Equal("power", sample.Type); // the payload's lower-cased type string
            // Ticket #88: the origin taxonomy rides the payload's `kind` field — the
            // measured sensors are hardware, the formula's overall is calculated.
            Assert.Equal(key == OverallKey ? "calculated" : "hardware", sample.Kind);
        }

        // Names: the override folded into the cpu package sensor (stage 3), the rest carry
        // the collector's names, the overall the fixed one.
        Assert.Equal("CPU Package (E2E)", samples[CpuPackageKey].Name);
        Assert.Equal("CPU Core Power", samples[CpuCoreKey].Name);
        Assert.Equal("GPU Core Power", samples[GpuKey].Name);
        Assert.Equal("NVMe 0 Power", samples[NvmeKey].Name);
        Assert.Equal("System Power", samples[SystemKey].Name); // ticket #118: the fake's whole-system sensor
        Assert.Equal("System Overall Power", samples[OverallKey].Name);

        // Components (the payload's group keys — the overall's component surface is
        // Motherboard, the established home of system-wide derived readings; #88
        // exposed the origin taxonomy via the `kind` field WITHOUT reshaping this
        // surface — it stays as documented).
        Assert.Equal("cpu", samples[CpuPackageKey].Component);
        Assert.Equal("cpu", samples[CpuCoreKey].Component);
        Assert.Equal("gpu", samples[GpuKey].Component);
        Assert.Equal("storage", samples[NvmeKey].Component);
        Assert.Equal("system", samples[SystemKey].Component); // ticket #118: the new component group
        Assert.Equal("motherboard", samples[OverallKey].Component);

        // Broker-side message flags: mqtt.retain defaults to true, mqtt.qos defaults to 1,
        // everything published by the pinned client.
        foreach (var key in PublishedKeys)
        {
            var first = broker.CapturedStates.First(message => message.Topic == StateTopicOf(key));
            Assert.True(first.Retain, "mqtt.retain defaults to true — states are retained");
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, first.Qos);
            Assert.Equal("cpt-e2e-main", first.ClientId);
        }

        // Values: the fake collector's seeded jitter bands (base ± jitter — see
        // FakeHardwareCollector's table), with the cpu package sensor's published value
        // being the CALIBRATED one (the filter's multiplier folded in: 62.5 ± 8 → ×2).
        Assert.InRange(samples[CpuPackageKey].Value, 109.0, 141.0); // (62.5 ± 8) × 2
        Assert.InRange(samples[CpuCoreKey].Value, 42.0, 54.0); // 48 ± 6
        Assert.InRange(samples[GpuKey].Value, 270.0, 300.0); // 285 ± 15
        Assert.InRange(samples[NvmeKey].Value, 3.2, 5.2); // 4.2 ± 1
        Assert.InRange(samples[SystemKey].Value, 40.0, 50.0); // 45 ± 5 (ticket #118)

        // The formula — verified against the SAME cycle's published values (the engine's
        // input is the publishable set): the parts are the ALIASED sensors, 1:1 — the cpu
        // package + the gpu core (the cpu core and the nvme sensor are published but NOT
        // mapped, so they do NOT contribute): (cpu + gpu) / efficiency + fixed watts.
        // This pins the whole formula path broker-side: filter → resolve → evaluate →
        // inject → publish.
        var measured = samples[CpuPackageKey].Value + samples[GpuKey].Value;
        Assert.Equal(measured / Efficiency + FixedWatts, samples[OverallKey].Value, precision: 6);

        // --- Discovery configs (the HA contract, broker-side): one per published sensor. ---
        var gpuRaw = broker.CapturedDiscovery.First(message => message.Topic == DiscoveryTopicOf(GpuKey));
        var gpuConfig = DiscoveryConfigPayload.FromCaptured(gpuRaw);
        Assert.True(gpuRaw.Retain, "discovery configs are always retained (HA needs them after a restart)");
        Assert.Equal("GPU Core Power", gpuConfig.Name);
        Assert.Equal($"cpt_{EndToEndPipeline.HostSegment}_{GpuKey}", gpuConfig.UniqueId); // the RAW key (dots kept)
        Assert.Equal(StateTopicOf(GpuKey), gpuConfig.StateTopic); // the state topic the entity subscribes to
        Assert.Equal("{{ value_json.value }}", gpuConfig.ValueTemplate); // extracts the numeric reading
        Assert.Equal("W", gpuConfig.UnitOfMeasurement);
        Assert.Equal("power", gpuConfig.DeviceClass);
        Assert.Equal("measurement", gpuConfig.StateClass);
        Assert.Equal("hardware", gpuConfig.Kind); // ticket #88: the CPT-specific origin attribute (HA ignores it)
        Assert.Equal($"cpt/{EndToEndPipeline.HostSegment}/availability", gpuConfig.AvailabilityTopic);
        Assert.Equal(30, gpuConfig.ExpireAfter); // max(3 × 1 s interval, the 30 s floor)
        Assert.Equal("computer-power-tracker", gpuConfig.Origin.Name);
        Assert.Equal("https://github.com/fassnacht/computer-power-tracker", gpuConfig.Origin.SupportUrl);
        Assert.Equal(["computer-power-tracker-" + EndToEndPipeline.HostSegment], gpuConfig.Device.Identifiers);
        Assert.Equal("E2E Test Host", gpuConfig.Device.Name); // the pinned mqtt.device_name
        Assert.Equal("computer-power-tracker", gpuConfig.Device.Manufacturer);
        Assert.False(string.IsNullOrWhiteSpace(gpuConfig.Device.Model), "the model carries the platform family + architecture");
        // sw_version is the assembly's InformationalVersion (HaDiscoveryPublisher's
        // ReadSwVersion — SDK-generated from <Version> + the source revision). DERIVED
        // here, not hardcoded: a literal pin breaks at every version bump (the v0.6.0
        // bump exposed exactly that — the old "0.4.0" literal had gone stale the moment
        // the props moved past it).
        var expectedSwVersion = typeof(HaDiscoveryPublisher).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.False(string.IsNullOrWhiteSpace(expectedSwVersion), "the build embeds an InformationalVersion");
        Assert.StartsWith(expectedSwVersion, gpuConfig.Device.SwVersion, StringComparison.Ordinal);

        // The calculated overall reaches discovery like ANY other sensor (ticket #87's
        // "no further wiring" contract — the #84 calculated identity: the RAW key in the
        // unique id, dots kept) — and the override's resolved name/topic shows up.
        var overallConfig = DiscoveryConfigPayload.FromCaptured(
            broker.CapturedDiscovery.First(message => message.Topic == DiscoveryTopicOf(OverallKey)));
        Assert.Equal("System Overall Power", overallConfig.Name);
        Assert.Equal($"cpt_{EndToEndPipeline.HostSegment}_{OverallKey}", overallConfig.UniqueId);
        Assert.Equal("power", overallConfig.DeviceClass);
        Assert.Equal("calculated", overallConfig.Kind); // ticket #88: the origin attribute — device_class stays the QUANTITY class
        var cpuConfig = DiscoveryConfigPayload.FromCaptured(
            broker.CapturedDiscovery.First(message => message.Topic == DiscoveryTopicOf(CpuPackageKey)));
        Assert.Equal("CPU Package (E2E)", cpuConfig.Name); // the override folded into the config too

        // The excluded sensor has NO discovery config — and never had one.
        Assert.DoesNotContain(broker.CapturedDiscovery, message => message.Topic.Contains("sata0_power", StringComparison.Ordinal));

        // --- Availability: 'online' (retained) announced on the first connect. ---
        var online = Assert.Single(broker.CapturedAvailability, message => message.Payload == MqttTopicLayout.OnlinePayload);
        Assert.Equal($"cpt/{EndToEndPipeline.HostSegment}/availability", online.Topic);
        Assert.True(online.Retain, "availability announcements are retained for late subscribers");

        // --- Graceful shutdown: the host stops in REVERSE registration order (sampling
        // stops enqueuing first, discovery next, the publisher winds down last): the
        // publisher drains, announces 'offline' explicitly and disconnects cleanly — the
        // last-will never fires for a planned stop (ticket #4's contract, end to end). ---
        await pipeline.StopHostAsync();
        var availability = broker.CapturedAvailability;
        Assert.Equal(MqttTopicLayout.OnlinePayload, availability[0].Payload);
        Assert.Equal(MqttTopicLayout.OfflinePayload, availability[^1].Payload);
        Assert.Equal(2, availability.Count); // 'online' on connect + explicit 'offline' — no last will
    }

    [Fact]
    public async Task SteadyState_CyclesKeepPublishing_WithoutDiscoveryConfigFlood()
    {
        await using var pipeline = await EndToEndPipeline.StartAsync("cpt-e2e-steady");
        var broker = pipeline.Broker;

        // Two COMPLETE cycles (groups of 5 states — one shared timestamp per cycle): the
        // loop keeps publishing, and the overall recomputes from each cycle's LIVE
        // (jittered) values — the formula holds for every complete cycle group observed.
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Count(group => group.Count == PublishedKeys.Length) >= 2,
            timeoutMilliseconds: 8000,
            because: "at least two complete cycles should reach the broker (1 s interval)");

        foreach (var cycle in GroupedCycles(broker).Where(group => group.Count == PublishedKeys.Length))
        {
            var samples = cycle.ToDictionary(sample => SensorKeyOf(sample.Topic), sample => sample);
            var measured = samples[CpuPackageKey].Value + samples[GpuKey].Value; // the ALIASED parts, 1:1
            Assert.Equal(measured / Efficiency + FixedWatts, samples[OverallKey].Value, precision: 6);
        }

        // No config flood: discovery configs are queued for FIRST-SEEN keys only — after
        // the initial burst settled, later cycles add nothing. The settle signal is
        // deterministic (the drain loop's pending count back to zero), not a wall-clock
        // window.
        await SamplingTestDoubles.WaitUntilAsync(
            () => pipeline.Discovery.PendingConfigCount == 0,
            timeoutMilliseconds: 5000,
            because: "the discovery drain loop should have published everything queued");
        var configsAfterSettle = broker.CapturedDiscovery.Count;

        // A third complete cycle lands, the drain settles again — the broker-side config
        // count must be UNCHANGED (no per-cycle re-publish, no reconnect re-queue).
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Count(group => group.Count == PublishedKeys.Length) >= 3,
            timeoutMilliseconds: 8000,
            because: "a third complete cycle should reach the broker");
        await SamplingTestDoubles.WaitUntilAsync(
            () => pipeline.Discovery.PendingConfigCount == 0,
            timeoutMilliseconds: 5000,
            because: "the drain loop should be idle again (later cycles queued no new configs)");

        Assert.Equal(configsAfterSettle, broker.CapturedDiscovery.Count);
    }

    [Fact]
    public async Task CalculatedTestFeed_FlowsThroughStateTopicsAndDiscovery_WithoutTouchingEstimation()
    {
        // Ticket #84's contract proof: the calculated test feed (a second source producing
        // calculated.system.overall every cycle) flows through the FULL publication path —
        // sampler → filter → MQTT publisher → broker state topics + HA discovery configs —
        // exactly like a hardware sensor, with the engine disabled for the run (see
        // EndToEndPipeline.StartAsync: the wire-up is LIVE since #87 — with the suite's
        // aliases configured an enabled engine would collide with the feed's key and be
        // skipped; the scenario keeps the engine OFF to isolate the feed's contract proof).
        await using var pipeline = await EndToEndPipeline.StartAsync("cpt-e2e-calc-feed", withCalculatedTestFeed: true);
        var broker = pipeline.Broker;

        // CYCLE ARITHMETIC: the first cycle runs immediately at startup; a complete cycle is
        // a group of 5 states sharing ONE timestamp (4 measured sensors — sata excluded by
        // the glob — + the calculated feed; no engine overall — it is disabled).
        // The settle conjunct differs from the other scenarios': the calculated key sorts
        // FIRST ordinally (the sampler's stable key sort), so its discovery config is the
        // FIRST message of the startup burst — its capture says nothing about the others.
        // The cycle-group conjunct (a group of 5) is therefore the real settle signal; the
        // config capture is asserted on its own (the feed's contract is the calculated
        // config, not the burst order).
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Any(group => group.Count == CalculatedCycleKeyCount)
                 && broker.CapturedDiscovery.Any(message => message.Topic == DiscoveryTopicOf(CalculatedTestFeedCollector.OverallKey)),
            timeoutMilliseconds: 5000,
            because: "cycle 1 (4 measured sensors + the calculated test feed) should reach the broker, and the calculated discovery config should be captured");

        // --- The calculated sample broker-side: the new key grammar through the real topics. ---
        var cycle = GroupedCycles(broker).First(group => group.Count == CalculatedCycleKeyCount);
        var samples = cycle.ToDictionary(sample => SensorKeyOf(sample.Topic), sample => sample);
        Assert.Equal(CalculatedCycleKeyCount, samples.Count);
        Assert.True(samples.ContainsKey(CalculatedTestFeedCollector.OverallKey), "the calculated feed must publish alongside the hardware sensors");
        Assert.False(samples.ContainsKey(SataKey), "the exclude glob must keep the excluded sensor out of the published set");

        var calculated = samples[CalculatedTestFeedCollector.OverallKey];
        Assert.Equal(StateTopicOf(CalculatedTestFeedCollector.OverallKey), calculated.Topic); // cpt/<host>/calculated.system.overall/state — the SAME layout, disjoint grammar
        Assert.Equal(CalculatedTestFeedCollector.OverallValue, calculated.Value); // the feed's fixed value, verbatim (no jitter, no calibration)
        Assert.Equal("W", calculated.Unit); // Power type → unit W (SensorTypeExtensions)
        Assert.Equal("power", calculated.Type); // the payload's lower-cased type string (QUANTITY axis)
        Assert.Equal("calculated", calculated.Kind); // ticket #88: the ORIGIN axis rides its own `kind` field
        Assert.Equal(CalculatedTestFeedCollector.OverallName, calculated.Name);
        Assert.Equal("motherboard", calculated.Component); // the fixture's group choice — see CalculatedTestFeedCollector

        // The hardware sensors flow unchanged next to the feed (the filter pipeline ran with
        // it: the exclude glob + the cpu package override still hold).
        Assert.Equal("CPU Package (E2E)", samples[CpuPackageKey].Name);
        Assert.InRange(samples[GpuKey].Value, 270.0, 300.0); // 285 ± 15 — the fake's seeded jitter band

        // Broker-side message flags for the calculated state: mqtt.retain defaults to true,
        // mqtt.qos defaults to 1, published by the pinned client (the established pattern).
        var firstCalculatedState = broker.CapturedStates.First(message => message.Topic == calculated.Topic);
        Assert.True(firstCalculatedState.Retain, "mqtt.retain defaults to true — states are retained");
        Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, firstCalculatedState.Qos);
        Assert.Equal("cpt-e2e-calc-feed", firstCalculatedState.ClientId);

        // --- The calculated discovery config broker-side: stable identity for the new shape. ---
        var calculatedRaw = broker.CapturedDiscovery.First(message => message.Topic == DiscoveryTopicOf(CalculatedTestFeedCollector.OverallKey));
        var calculatedConfig = DiscoveryConfigPayload.FromCaptured(calculatedRaw);
        Assert.True(calculatedRaw.Retain, "discovery configs are always retained (HA needs them after a restart)");
        Assert.Equal(CalculatedTestFeedCollector.OverallName, calculatedConfig.Name);
        Assert.Equal($"cpt_{EndToEndPipeline.HostSegment}_{CalculatedTestFeedCollector.OverallKey}", calculatedConfig.UniqueId); // the RAW key (both dots kept)
        Assert.Equal(StateTopicOf(CalculatedTestFeedCollector.OverallKey), calculatedConfig.StateTopic); // the entity subscribes to the raw-key state topic
        Assert.Equal("{{ value_json.value }}", calculatedConfig.ValueTemplate);
        Assert.Equal("W", calculatedConfig.UnitOfMeasurement);
        Assert.Equal("power", calculatedConfig.DeviceClass); // Power type → HA device class power (the kind changes NOTHING in the HA-spec fields)
        Assert.Equal("measurement", calculatedConfig.StateClass);
        Assert.Equal("calculated", calculatedConfig.Kind); // ticket #88: the origin rides the CPT-specific `kind` attribute
        Assert.Equal($"cpt/{EndToEndPipeline.HostSegment}/availability", calculatedConfig.AvailabilityTopic);

        // The discovery TOPIC sanitizes both dots (HA's matcher accepts [a-zA-Z0-9_-] only):
        // homeassistant/sensor/<host>/calculated_system_overall/config — distinct from every
        // hardware discovery level (the disjointness is pinned at the builder level too).
        Assert.Equal($"homeassistant/sensor/{EndToEndPipeline.HostSegment}/calculated_system_overall/config", calculatedRaw.Topic);

        // Negative pins: the engine is disabled in this scenario — it contributes nothing
        // (the feed's 42.0, asserted verbatim above, is the cycle's ONLY overall value),
        // and a disabled engine is silent: no unresolved-part warnings (a decision, not a
        // condition) — the scenario's log carries no warnings at all. (The retired sum-all
        // key has no producer anywhere in the product since #87 — the calculated grammar
        // is produced by the feed alone here.)
        Assert.DoesNotContain(pipeline.LoggerProvider.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task FailingCollector_NoRemovalDuringTheOutage_RemovalOnlyForTheGenuinelyVanishedSensor()
    {
        await using var pipeline = await EndToEndPipeline.StartAsync("cpt-e2e-outage");
        var broker = pipeline.Broker;
        var collector = pipeline.Collector;

        // PHASE A — complete collection (cycle 1) + the FULLY CAPTURED startup discovery
        // burst: the per-topic config counts are snapshotted for the outage-phase
        // invariance check, so the settle signal must guarantee that EVERY burst config
        // reached the broker. The burst SIZE is nondeterministic (the connect-vs-cycle-1
        // race): the first connect wins → its re-publish-on-connect re-queue sees an
        // empty tracked set → the burst is the 5 fresh configs (overall last — the
        // injected sensor is appended after the sorted set); cycle 1's TrackBatch wins →
        // the connect re-queues all 5 tracked configs → the burst is 10 (every config
        // twice — the same double-publish the #42 integration test pins as its
        // deterministic baseline). The overall-capture signal is NOT a full-burst
        // settle for the 10-config burst: the overall topic is captured TWICE and its
        // FIRST capture (burst position 5) lands while the re-queue tail is still in
        // flight — a mid-burst snapshot undercounts, and the quiet-window invariance
        // check then fails on the tail landing (the captured #61 flake: Expected 1,
        // Actual 2).
        //
        // Burst-size-agnostic settle: the drain is single-consumer FIFO and awaits each
        // publish before dequeuing the next, and the broker-side capture precedes the
        // client's publish-await resumption (PUBACK) — so "PendingConfigCount == 0"
        // leaves at most the LAST config in flight (everything before it captured). The
        // total-count discriminator closes that one-round-trip gap: a drain-empty
        // mid-burst snapshot reads total 4 (5-config case: the overall in flight) or 9
        // (10-config case: the last re-queue in flight) — neither 5 nor 10 — while
        // total == 5 or == 10 with the drain empty means the WHOLE burst is captured.
        // Accepted residual (review N1 — strictly narrower than the flake this
        // replaces): the enumeration assumes the whole burst is enqueued when the drain
        // idles. One narrow interleaving breaks that: the drain finishing all 5 fresh
        // publishes BEFORE the connect thread enqueues its re-queue (the µs-scale
        // pure-CPU window preempted longer than 5 PUBACK round-trips, poll tick inside)
        // leaves a drain-empty total-5 snapshot on the FIRST HALF of a 10-burst — the
        // settle can pass there, and the late tail then reproduces the captured
        // signature (the test fails loudly; never a silently wrong assertion). Pre-fix,
        // by contrast, the signal fired mid-burst DETERMINISTICALLY in the dominant
        // 14/15 case; post-fix 0/25 under load. A reconnect-class burst (15 configs)
        // fails loud on the timeout instead — #61 watch item.
        // Nothing can arrive after the burst (every key is tracked → later cycles queue
        // no fresh configs; the outage freezes removals), so the snapshot below is the
        // final pre-outage state. The cycle-1 state group stays as the phase-B
        // arithmetic anchor (FailReads is set only after cycle 1 reached the broker).
        await SamplingTestDoubles.WaitUntilAsync(
            () =>
            {
                var capturedDiscovery = broker.CapturedDiscovery.Count; // ONE consistent broker-side read
                return GroupedCycles(broker).Any(group => group.Count == PublishedKeys.Length)
                     && pipeline.Discovery.PendingConfigCount == 0
                     && (capturedDiscovery == PublishedKeys.Length || capturedDiscovery == 2 * PublishedKeys.Length);
            },
            timeoutMilliseconds: 5000,
            because: "cycle 1 should publish, and the discovery burst should be FULLY captured broker-side (drain empty + total 5 or 10) — the snapshot must be complete whichever side the connect-vs-cycle-1 race produced");
        var configsPerTopic = broker.CapturedDiscovery
            .GroupBy(message => message.Topic)
            .ToDictionary(group => group.Key, group => group.Count());

        // PHASE B — THE OUTAGE (ticket #42 through the full loop): the fake collector
        // starts failing. CYCLE ARITHMETIC (1 s period, first cycle immediate): waiting for
        // read 5 means reads 1-5 were ATTEMPTED — cycles 1-4 COMPLETED (cycle 5 in flight).
        // The flag is set right after phase A (< 1 s in), so at worst cycle 2 slipped in
        // before it: reads 3-5 fail → cycles 3 AND 4 completed with failed batches — ≥ 2
        // incomplete cycles enqueued, past the 2-cycle removal grace window. A pre-#42 loop
        // would have removed every tracked entity by now. (The failed cycles' batches ARE
        // empty: with no sensor readings no formula part resolves and no overall is
        // injected — the empty, incomplete batch still carries the failed-collector
        // provenance, so the removal freeze asserted below is unaffected.)
        collector.FailReads(fail: true);
        await SamplingTestDoubles.WaitUntilAsync(
            () => collector.ReadCount >= 5,
            timeoutMilliseconds: 10000,
            because: "cycles 2-5 must run (the outage must not kill the loop)");

        // The outage is the user-facing Warning condition (ticket #19's dedup gate): the
        // FIRST failing cycle (2 or 3 — whichever ran after the flag was set) logged it
        // immediately; identical repeats are suppressed until the backoff re-report
        // (cycle ~12 — well past this test). Happens-before: the warning of cycles 2-3 was
        // logged before those cycles completed, and cycles 1-4 have completed (read 5 ran).
        var failureWarnings = pipeline.LoggerProvider.Entries
            .Where(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("failed to read sensors", StringComparison.Ordinal))
            .ToList();
        Assert.Single(failureWarnings);
        Assert.Contains("Collector 'fake' failed to read sensors", failureWarnings[0].Message, StringComparison.Ordinal);
        Assert.DoesNotContain("(repeated", failureWarnings[0].Message, StringComparison.Ordinal); // the first occurrence, not a re-report

        // Deterministic internal lines FIRST (the established #42 pattern): the freeze held
        // the removals back INSIDE the discovery layer — nothing was queued, nothing untracked.
        Assert.DoesNotContain(pipeline.Discovery.PendingConfigs, config => config.Payload.Length == 0);
        foreach (var key in PublishedKeys)
        {
            Assert.True(pipeline.Discovery.TrackedSensors.ContainsKey(key), $"the freeze must keep '{key}' tracked during the outage");
        }

        // Broker-side quiet window (the #42 integration test's shape): the in-flight cycle 5
        // enqueue is ALSO incomplete (frozen) — nothing about the discovery topics can
        // change during the outage.
        await Task.Delay(500);
        Assert.DoesNotContain(broker.CapturedDiscovery, message => message.Payload.Length == 0);
        foreach (var (topic, count) in configsPerTopic)
        {
            Assert.Equal(count, broker.CapturedDiscovery.Count(message => message.Topic == topic));
        }

        // PHASE C — RECOVERY: collection is complete again, but the nvme sensor GENUINELY
        // vanished (simulated: the fake no longer reports it). The freeze retained no
        // progress (nvme was present in every pre-outage cycle — absence count zero), so
        // counting resumes from zero: the 2-cycle grace window applies post-recovery, then
        // the removal (EMPTY retained payload — HA's documented mechanism) reaches the broker.
        collector.FailReads(fail: false);
        collector.SuppressKeys(NvmeKey);

        await SamplingTestDoubles.WaitUntilAsync(
            () => broker.CapturedDiscovery.Any(message => message.Topic == DiscoveryTopicOf(NvmeKey) && message.Payload.Length == 0 && message.Retain),
            timeoutMilliseconds: 10000,
            because: "the vanished sensor's removal should reach the broker after the 2-cycle grace window");

        // Internal state after the removal: ONLY the genuinely vanished sensor is gone.
        Assert.DoesNotContain(NvmeKey, pipeline.Discovery.TrackedSensors.Keys);
        foreach (var key in PublishedKeys.Where(key => key != NvmeKey))
        {
            Assert.True(pipeline.Discovery.TrackedSensors.ContainsKey(key), $"'{key}' is still present — it must not be removed");
        }

        // No OTHER entity was removed (the outage froze everything; only nvme truly vanished).
        Assert.DoesNotContain(
            broker.CapturedDiscovery,
            message => message.Payload.Length == 0 && message.Topic != DiscoveryTopicOf(NvmeKey));

        // The pipeline resumed: the recovery cycles publish the REMAINING sensors + the
        // recomputed overall. Cycle groups are unambiguous by size (5 before the outage,
        // 4 after — nvme is gone from the published set). The overall is UNAFFECTED by
        // the vanished sensor: the formula is 1:1 over the ALIASED parts (cpu + gpu) —
        // the nvme sensor was never part of it.
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Any(group => group.Count == PublishedKeys.Length - 1),
            timeoutMilliseconds: 8000,
            because: "a complete recovery cycle (3 measured sensors + the overall) should reach the broker");

        var recoveryCycle = GroupedCycles(broker).First(group => group.Count == PublishedKeys.Length - 1);
        var recoverySamples = recoveryCycle.ToDictionary(sample => SensorKeyOf(sample.Topic), sample => sample);
        Assert.DoesNotContain(NvmeKey, recoverySamples.Keys);
        var measured = recoverySamples[CpuPackageKey].Value + recoverySamples[GpuKey].Value;
        Assert.Equal(measured / Efficiency + FixedWatts, recoverySamples[OverallKey].Value, precision: 6);
    }

    [Fact]
    public async Task DefaultPublishSet_OnlyAliasedHardwareAndCalculatedReachTheBroker()
    {
        // Ticket #88's DEFAULT publish set, broker-side (breaking, no migration): with
        // the built-in publish defaults in play, the cycle publishes {aliased hardware}
        // ∪ {calculated} — the two aliased sensors + the formula's overall — and the RAW
        // unaliased sensors never reach the broker (no state topic, no discovery
        // config). (Every other scenario opts the raw sensors in — the outage scenario's
        // removal contract needs the raw nvme sensor published; this scenario is the
        // default set's own proof.)
        await using var pipeline = await EndToEndPipeline.StartAsync("cpt-e2e-default-publish", defaultPublishSet: true);
        var broker = pipeline.Broker;

        // CYCLE ARITHMETIC: the first cycle runs immediately at startup; a complete cycle
        // is a group of 3 states sharing ONE timestamp (the default publish set: cpu
        // package + gpu — the two ALIASED sensors — + the calculated overall).
        //
        // Settle = the cycle-group conjunct + the broker-side overall-config capture
        // (size-insensitive, the established shape): the startup burst is 3 fresh configs
        // or 6 (connect-vs-cycle-1 re-queue), and the raw keys are NEVER tracked — no
        // config can arrive for them at any burst stage — so the absence pins below are
        // race-free whatever the burst state is.
        await SamplingTestDoubles.WaitUntilAsync(
            () => GroupedCycles(broker).Any(group => group.Count == DefaultPublishKeys.Length)
                 && broker.CapturedDiscovery.Any(message => message.Topic == DiscoveryTopicOf(OverallKey)),
            timeoutMilliseconds: 5000,
            because: "cycle 1 (2 aliased sensors + the calculated overall) should reach the broker, and cycle 1's discovery configs should be flowing");

        var cycle = GroupedCycles(broker).First(group => group.Count == DefaultPublishKeys.Length);
        var samples = cycle.ToDictionary(sample => SensorKeyOf(sample.Topic), sample => sample);
        Assert.Equal(DefaultPublishKeys.Length, samples.Count);

        // The default publish set IS {aliased hardware} ∪ {calculated}: ...
        foreach (var key in DefaultPublishKeys)
        {
            Assert.True(samples.ContainsKey(key), $"'{key}' is in the default publish set — it must reach the broker");
        }

        // ...and the raw UNALIASED sensors are suppressed (the opt-in is
        // publish.hardware: true — NOT in play here). The exclude glob still holds.
        Assert.False(samples.ContainsKey(CpuCoreKey), "the raw cpu-core sensor must not publish (unaliased, hardware off by default)");
        Assert.False(samples.ContainsKey(NvmeKey), "the raw nvme sensor must not publish (unaliased, hardware off by default)");
        Assert.False(samples.ContainsKey(SataKey), "the exclude glob must keep the excluded sensor out");

        // The origin taxonomy broker-side (ticket #88): every published sample carries
        // its `kind` — hardware for the aliased sensors, calculated for the overall.
        Assert.Equal("hardware", samples[CpuPackageKey].Kind);
        Assert.Equal("hardware", samples[GpuKey].Kind);
        Assert.Equal("calculated", samples[OverallKey].Kind);

        // The formula STILL resolves — the gate is purely DOWNSTREAM (the engine
        // consumes the pre-gate set): the overall is computed from the aliased parts
        // exactly like every other scenario.
        var measured = samples[CpuPackageKey].Value + samples[GpuKey].Value;
        Assert.Equal(measured / Efficiency + FixedWatts, samples[OverallKey].Value, precision: 6);

        // The raw keys never reach the broker AT ALL — no state topic, no discovery
        // config (race-free: they are never tracked, so no config can be queued for
        // them at any point — the absence holds for the WHOLE capture).
        Assert.DoesNotContain(
            broker.CapturedStates,
            message => SensorKeyOf(message.Topic) == CpuCoreKey || SensorKeyOf(message.Topic) == NvmeKey);
        Assert.DoesNotContain(
            broker.CapturedDiscovery,
            message => message.Topic == DiscoveryTopicOf(CpuCoreKey) || message.Topic == DiscoveryTopicOf(NvmeKey));

        // The overall's discovery config carries the calculated kind attribute (the
        // CPT-specific extension — the HA-spec fields are untouched).
        var overallConfig = DiscoveryConfigPayload.FromCaptured(
            broker.CapturedDiscovery.First(message => message.Topic == DiscoveryTopicOf(OverallKey)));
        Assert.Equal("calculated", overallConfig.Kind);
        Assert.Equal("power", overallConfig.DeviceClass); // device_class stays the QUANTITY class for every kind
    }

    /// <summary>The captured states grouped into sampling cycles (one shared timestamp per cycle).</summary>
    private static IReadOnlyList<IReadOnlyList<StateSample>> GroupedCycles(EmbeddedBroker broker) =>
        CapturedStateSamples.GroupByCycle(broker.CapturedStates);

    /// <summary>The sensor key of a state topic (<c>&lt;prefix&gt;/&lt;host&gt;/&lt;key&gt;/state</c>).</summary>
    private static string SensorKeyOf(string stateTopic)
    {
        var parts = stateTopic.Split('/');
        return parts[2];
    }

    private static string StateTopicOf(string sensorKey) =>
        MqttTopicLayout.StateTopic("cpt", EndToEndPipeline.HostSegment, sensorKey);

    // HA's discovery-topic matcher accepts [a-zA-Z0-9_-] — every key's single '.' becomes
    // '_' (the builder's sanitizing; collision-free for the scheme's keys — see
    // HaDiscoveryConfigBuilder).
    private static string DiscoveryTopicOf(string sensorKey) =>
        $"homeassistant/sensor/{EndToEndPipeline.HostSegment}/{sensorKey.Replace('.', '_')}/config";
}

/// <summary>
/// The end-to-end harness (ticket #8): one embedded broker + one fully wired production
/// host (fake-hardware collector → sampling loop → filter → formula engine → MQTT
/// publisher → HA discovery) per test. The registration order mirrors <c>Program.cs</c>
/// (publishing → discovery → sampling; the generic host constructs ALL hosted services
/// before starting any — the discovery subscriptions are in place before the first
/// connect — and stops in reverse order, so sampling stops enqueuing before the publisher
/// winds down). The collector is the fault-injecting fake registered as the single
/// <see cref="ISensorCollector"/>.
/// </summary>
internal sealed class EndToEndPipeline : IAsyncDisposable
{
    /// <summary>The pinned device identity (config <c>mqtt.device_name</c>) — the topic host
    /// segment, the derived client id and the HA device all derive from it
    /// (<see cref="DeviceIdentity"/>); sanitized: "E2E Test Host" → "e2e_test_host". The
    /// runner's hostname never leaks into the assertions.</summary>
    private const string DeviceName = "E2E Test Host";

    /// <summary>The sanitized host segment every topic of the suite carries
    /// (<see cref="MqttTopicLayout.SanitizeHostSegment"/>: spaces collapse to <c>_</c>).</summary>
    public const string HostSegment = "e2e_test_host";

    private EndToEndPipeline(IHost host, EmbeddedBroker broker, OutageInjectingFakeCollector collector, EndToEndLoggerProvider loggerProvider)
    {
        Host = host;
        Broker = broker;
        Collector = collector;
        LoggerProvider = loggerProvider;
        Discovery = host.Services.GetRequiredService<HaDiscoveryPublisher>(); // the SAME instance the host runs
    }

    /// <summary>The running host (start the suite's lifecycle through it; stopping goes through
    /// <see cref="StopHostAsync"/> so the graceful-shutdown contract is observable and idempotent).</summary>
    public IHost Host { get; }

    /// <summary>The embedded broker (broker-side capture of every publish + disconnect).</summary>
    public EmbeddedBroker Broker { get; }

    /// <summary>The fault-injecting fake-hardware collector the host registered.</summary>
    public OutageInjectingFakeCollector Collector { get; }

    /// <summary>The capturing logger provider (every host log event).</summary>
    public EndToEndLoggerProvider LoggerProvider { get; }

    /// <summary>The discovery publisher instance (its test seams assert the internal tracking state).</summary>
    public HaDiscoveryPublisher Discovery { get; }

    private bool _stopped;

    /// <summary>
    /// Stops the host through the graceful-shutdown contract (reverse registration order:
    /// sampling stops enqueuing, discovery next, the publisher drains + announces
    /// <c>offline</c> + disconnects cleanly last). Idempotent — <see cref="DisposeAsync"/>
    /// calls it when the test did not stop the host itself.
    /// </summary>
    public async Task StopHostAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await Host.StopAsync(CancellationToken.None);
    }

    /// <summary>
    /// Starts a broker + the fully wired host on it. The client id is pinned per test (the
    /// broker is per-test too, but the pinned id keeps the broker-side <c>ClientId</c>
    /// assertions exact).
    /// <para>
    /// <paramref name="withCalculatedTestFeed"/> (ticket #84) registers the
    /// <see cref="CalculatedTestFeedCollector"/> as a SECOND source next to the fake
    /// hardware and DISABLES the estimation for the run: the feed proves the calculated
    /// key's publication contract (topics + discovery) through the real pipeline, and
    /// the disabled engine keeps the cycle's published set unambiguous. (The wire-up is
    /// LIVE since #87: with the suite's aliases configured, an enabled engine would
    /// produce the overall too — colliding with the feed's key, the feed winning and the
    /// injection skipped with a warning. The scenario pins the feed's contract in
    /// isolation; the engine's live semantics are pinned by the other scenarios and the
    /// worker wiring tests.)
    /// <para>
    /// <paramref name="defaultPublishSet"/> (ticket #88) keeps the BUILT-IN publish
    /// defaults (<c>publish</c>: hardware false / aliases true / calculated true): the
    /// cycle publishes {aliased hardware} ∪ {calculated} only — the raw unaliased
    /// sensors never reach the broker. Every OTHER scenario opts the raw sensors in
    /// explicitly (<c>publish.hardware: true</c>) — they pin the FULL pipeline contract
    /// (the outage scenario's vanished-sensor removal needs the raw nvme sensor in the
    /// published set); this scenario pins the default set itself.
    /// </para>
    /// </summary>
    public static async Task<EndToEndPipeline> StartAsync(string clientId, bool withCalculatedTestFeed = false, bool defaultPublishSet = false)
    {
        var port = MqttTestInfrastructure.GetFreeTcpPort();
        var broker = await EmbeddedBroker.StartAsync(port);
        IHost? host = null;
        try
        {
            var options = CreateOptions(port, clientId, withCalculatedTestFeed, defaultPublishSet);
            var collector = new OutageInjectingFakeCollector();
            var loggerProvider = new EndToEndLoggerProvider();

            host = new HostBuilder()
                .ConfigureServices(services =>
                {
                    services.AddLogging(logging => logging.AddProvider(loggerProvider));
                    services.AddOptions<AppOptions>().Configure(configured => configured.CopyFrom(options));
                    // The hardware source: the fault-injecting fake (wrapping the REAL seeded
                    // FakeHardwareCollector — same name/key space). Registered directly instead
                    // of via AddSensorCollectors: the production fake-selection branch is
                    // unit-covered (CollectorRegistrationTests), and the E2E needs the fault
                    // knobs on the collector the loop reads.
                    services.AddSingleton<ISensorCollector>(collector);
                    if (withCalculatedTestFeed)
                    {
                        // The #84 calculated test feed — a second source producing
                        // calculated.system.overall every cycle (the sampler sorts the merged
                        // set by key, so registration order does not drive the publication
                        // order; the feed's key sorts FIRST ordinally).
                        services.AddSingleton<ISensorCollector>(new CalculatedTestFeedCollector());
                    }
                    services.AddMqttPublishing(options.Mqtt);
                    services.AddHomeAssistantDiscovery(options);
                    services.AddHostedService<SamplingWorker>();
                })
                .Build();

            var pipeline = new EndToEndPipeline(host, broker, collector, loggerProvider);
            await host.StartAsync(CancellationToken.None);
            return pipeline;
        }
        catch
        {
            host?.Dispose(); // a partially built/started host must not leak its services (test failure path)
            await broker.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync(); // stops the host (reverse order) if still running
        Host.Dispose(); // disposes the DI container
        await Broker.DisposeAsync();
    }

    /// <summary>
    /// The E2E config — the same <see cref="AppOptions"/> graph the YAML loader produces,
    /// with the production feature <c>mqtt.device_name</c> pinning the identity:
    /// <list type="bullet">
    /// <item><description>literal loopback IPv4 + the random free port (the established
    /// broker pattern — "localhost" must never resolve to ::1 first);</description></item>
    /// <item><description>the 1 s sampling interval (the config-validated minimum —
    /// production-faithful pacing; the first cycle runs immediately);</description></item>
    /// <item><description>the filter pipeline exercised end to end: the exclude glob drops
    /// the fake's zero-value SATA edge case, the override folds a name + a 2× multiplier
    /// into the cpu package sensor (the published value is the calibrated one).</description></item>
    /// <item><description>the formula inputs (ticket #87): the aliases map both fixed parts
    /// 1:1 — cpu_power ← the cpu package sensor (the CALIBRATED value the formula
    /// consumes), gpu_power ← the gpu sensor; the cpu core + nvme sensors stay published
    /// but unmapped (they never contribute).</description></item>
    /// <item><description>the estimation: enabled (the defaults) EXCEPT in the calculated
    /// test-feed scenario, where it is disabled — see <see cref="StartAsync"/>.</description></item>
    /// <item><description>the publish defaults (ticket #88): the RAW sensors are opted
    /// in (<c>publish.hardware: true</c>) so the scenarios pin the FULL pipeline contract
    /// — EXCEPT in the default-publish-set scenario, which keeps the built-in defaults
    /// (hardware false / aliases true / calculated true) and pins the default set
    /// itself — see <see cref="StartAsync"/>.</description></item>
    /// </list>
    /// </summary>
    private static AppOptions CreateOptions(int port, string clientId, bool withCalculatedTestFeed, bool defaultPublishSet) => new()
    {
        Mqtt = new MqttOptions
        {
            Host = "127.0.0.1",
            Port = port,
            DeviceName = DeviceName,
            ClientId = clientId,
            TopicPrefix = "cpt",
            Qos = 1,
            Retain = true,
        },
        Collector = new CollectorOptions
        {
            IntervalSeconds = 1,
            FakeHardware = true,
            SensorFilters = new SensorFilterOptions
            {
                Exclude = [EndToEndPipelineTests.SataKey],
                Overrides =
                {
                    [EndToEndPipelineTests.CpuPackageKey] = new SensorOverrideOptions
                    {
                        Name = "CPU Package (E2E)",
                        Multiplier = 2.0,
                    },
                },
            },
        },
        Estimation = withCalculatedTestFeed
            ? new EstimationOptions { Enabled = false } // the #84 feed scenario — see StartAsync
            : new EstimationOptions(), // defaults: enabled, efficiency 0.9, fixed watts 5+3+4+2 = 14
        Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            // The suite's 1:1 mapping (the part names are the fixed KnownParts).
            [EndToEndPipelineTests.CpuPackageKey] = "cpu_power",
            [EndToEndPipelineTests.GpuKey] = "gpu_power",
        },
        Publish = defaultPublishSet
            ? new PublishOptions() // the built-in defaults: hardware false / aliases true / calculated true
            : new PublishOptions { Hardware = true }, // the full-pipeline scenarios: raw sensors on (see StartAsync)
    };
}
