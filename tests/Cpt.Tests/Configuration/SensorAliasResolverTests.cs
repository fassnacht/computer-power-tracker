using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// The part-resolution helper (ticket #85): for every fixed formula part — is its
/// mapped key present among the sensors the machine actually publishes (mapped +
/// present), is it absent (mapped + absent), or is nothing mapped (unmapped)? Pure
/// read-only logic: zero aliases is a valid state (#83 — everything unmapped), and
/// the helper never warns or logs (the single warn-once channel is #87).
/// </summary>
public class SensorAliasResolverTests
{
    // Fake-hardware-shaped keys — deterministic, no hardware involved.
    private const string CpuPackageKey = "cpu-0.package_power0";
    private const string GpuCoreKey = "gpu-0.core_power";

    private static Dictionary<string, string> Aliases(params (string Key, string Part)[] pairs)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, part) in pairs)
        {
            aliases[key] = part;
        }

        return aliases;
    }

    private static SensorAliasPartResolution PartOf(
        IReadOnlyList<SensorAliasPartResolution> resolutions,
        string part) => resolutions.Single(resolution => resolution.Part == part);

    [Fact]
    public void MappedKeyPresent_ResolvesToMappedPresent()
    {
        var resolutions = SensorAliasResolver.Resolve(
            Aliases((CpuPackageKey, "cpu_power")),
            new[] { CpuPackageKey, GpuCoreKey });

        var cpu = PartOf(resolutions, "cpu_power");
        Assert.Equal(SensorAliasPartState.MappedPresent, cpu.State);
        Assert.Equal(CpuPackageKey, cpu.MappedKey);
    }

    [Fact]
    public void MappedKeyAbsent_ResolvesToMappedAbsent()
    {
        // The config maps a key this machine does not publish — a runtime data
        // condition (#85 visibility, #87 failure semantics), NOT a resolution failure.
        var resolutions = SensorAliasResolver.Resolve(
            Aliases((GpuCoreKey, "gpu_power")),
            new[] { CpuPackageKey });

        var gpu = PartOf(resolutions, "gpu_power");
        Assert.Equal(SensorAliasPartState.MappedAbsent, gpu.State);
        Assert.Equal(GpuCoreKey, gpu.MappedKey); // the configured key is still named
    }

    [Fact]
    public void NoMappedKey_ResolvesToUnmapped()
    {
        // Only cpu_power is mapped — gpu_power stays unmapped (1:1 does not require
        // every part to be mapped: what isn't mapped isn't used).
        var resolutions = SensorAliasResolver.Resolve(
            Aliases((CpuPackageKey, "cpu_power")),
            new[] { CpuPackageKey, GpuCoreKey });

        var gpu = PartOf(resolutions, "gpu_power");
        Assert.Equal(SensorAliasPartState.Unmapped, gpu.State);
        Assert.Null(gpu.MappedKey);
    }

    [Fact]
    public void ZeroAliases_LeavesEveryPartUnmapped()
    {
        // The valid #83 state: no aliases configured — every part is unmapped.
        var resolutions = SensorAliasResolver.Resolve(
            new Dictionary<string, string>(StringComparer.Ordinal),
            new[] { CpuPackageKey, GpuCoreKey });

        Assert.All(resolutions, resolution =>
        {
            Assert.Equal(SensorAliasPartState.Unmapped, resolution.State);
            Assert.Null(resolution.MappedKey);
        });
    }

    [Fact]
    public void Rows_FollowKnownPartsOrder()
    {
        var resolutions = SensorAliasResolver.Resolve(Aliases(), new[] { CpuPackageKey });

        Assert.Equal(
            SensorAliases.KnownParts,
            resolutions.Select(resolution => resolution.Part));
    }

    [Fact]
    public void UnvalidatedMultiMapping_PicksTheOrdinallyFirstKey()
    {
        // 1:1 (one part ← one key) is guaranteed by config-load validation (#83), so an
        // unvalidated map can never reach production here; defensively the helper stays
        // deterministic — the ordinally-first key wins.
        var resolutions = SensorAliasResolver.Resolve(
            Aliases(("b-0.power", "cpu_power"), ("a-0.power", "cpu_power")),
            new[] { "a-0.power" });

        var cpu = PartOf(resolutions, "cpu_power");
        Assert.Equal("a-0.power", cpu.MappedKey);
        Assert.Equal(SensorAliasPartState.MappedPresent, cpu.State);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() =>
            SensorAliasResolver.Resolve(null!, new[] { CpuPackageKey }));
        Assert.Throws<ArgumentNullException>(() =>
            SensorAliasResolver.Resolve(Aliases(), null!));
    }
}
