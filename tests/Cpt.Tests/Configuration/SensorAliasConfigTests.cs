using Cpt.Core.Configuration;

namespace Cpt.Tests.Configuration;

/// <summary>
/// Sensor alias config surface (ticket #83): the 1:1 rules are validated at config
/// load (precision bar #67 — no silent typos). A valid map binds; an unknown part
/// name, a part mapped by two keys, or a sensor key mapped twice is a config error.
/// Whether a mapped key actually exists on this machine is a runtime data condition
/// (#85 visibility, #87 formula wire-up), deliberately NOT a load-time concern.
/// </summary>
public class SensorAliasConfigTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private AppConfigLoadResult Load(string yaml)
    {
        var file = Path.Combine(_temp.RootPath, "config.yaml");
        File.WriteAllText(file, yaml);
        return new AppConfigLoader().Load(new AppConfigLoaderOptions { CliConfigPath = file });
    }

    [Fact]
    public void ValidOneToOneMap_Loads()
    {
        var result = Load("""
            aliases:
              cpu-0.package_power0: cpu_power
              gpu-0.gpu_package_power0: gpu_power
            """);

        Assert.Equal(2, result.Options.Aliases.Count);
        Assert.Equal("cpu_power", result.Options.Aliases["cpu-0.package_power0"]);
        Assert.Equal("gpu_power", result.Options.Aliases["gpu-0.gpu_package_power0"]);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void SinglePartMap_IsValid_TheOtherPartStaysUnmapped()
    {
        // 1:1 does not require every part to be mapped — what isn't mapped isn't used.
        var result = Load("""
            aliases:
              cpu-0.package_power0: cpu_power
            """);

        Assert.Equal("cpu_power", result.Options.Aliases["cpu-0.package_power0"]);
        Assert.Single(result.Options.Aliases);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void DuplicateKey_Fails_NamingTheKey()
    {
        // "One key → one part": the same sensor key mapped twice is a config error. The
        // YAML parser rejects duplicate mapping keys (a key occurs once per mapping), so
        // this surfaces as a parse error naming the key — it never silently last-wins.
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0: cpu_power
                  cpu-0.package_power0: gpu_power
                """));

        Assert.Equal(ConfigErrorKind.ParseError, exception.Kind);
        Assert.Contains("cpu-0.package_power0", exception.Message);
    }

    [Fact]
    public void DuplicatePart_Fails_NamingThePartAndBothKeys()
    {
        // "One part ← one key": no summing. Two different keys mapped to the same part
        // is a config error — the user picks the one sensor that represents the part.
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0: cpu_power
                  gpu-0.core_power: cpu_power
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("cpu_power", exception.Message);
        Assert.Contains("cpu-0.package_power0", exception.Message);
        Assert.Contains("gpu-0.core_power", exception.Message);
        Assert.Contains("more than one sensor key", exception.Message);
    }

    [Fact]
    public void UnknownPart_Fails_NamingTheKeyAndTheOffendingPart()
    {
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0: total_power
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("cpu-0.package_power0", exception.Message);
        Assert.Contains("total_power", exception.Message);
        Assert.Contains("unknown part", exception.Message);
    }

    [Fact]
    public void NullPartValue_Fails_NamingTheMissingValue_NotAnEmptyPart()
    {
        // Ticket #85 (carry-over from the #83 review): a YAML key with no value binds
        // to a null part. The error must name the actual defect ("maps to no part
        // value"), never the cryptic "unknown part ''" — the reviewer ruled against
        // pinning the imprecise message, so fix + pin land together.
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0:
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("cpu-0.package_power0", exception.Message);
        Assert.Contains("maps to no part value", exception.Message);
        Assert.Contains("cpu_power, gpu_power", exception.Message); // the expected parts are named
        Assert.DoesNotContain("unknown part ''", exception.Message);

        // Two value-less keys aggregate as two "no part value" errors — the 1:1 part
        // grouping must NOT add a cryptic "part ''" duplicate error: a missing value
        // is no part value, not a part two sensors claim.
        var doubleException = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0:
                  gpu-0.core_power:
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, doubleException.Kind);
        Assert.Contains("maps to no part value", doubleException.Message);
        Assert.DoesNotContain("more than one sensor key", doubleException.Message);
        Assert.DoesNotContain("unknown part ''", doubleException.Message);
    }

    [Theory]
    [InlineData("aliases: {}\n")]             // explicit empty map
    [InlineData("aliases:\n")]                // explicit empty (null) section
    [InlineData("mqtt:\n  host: broker\n")]   // section missing entirely
    public void EmptyOrMissingSection_IsValid(string yaml)
    {
        var result = Load(yaml);

        Assert.Empty(result.Options.Aliases);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void PartNames_AreMatchedExactly_CaseSensitive()
    {
        // The fixed parts list is matched exactly — an uppercase variant is unknown.
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0: CPU_POWER
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        Assert.Contains("CPU_POWER", exception.Message);
    }

    [Fact]
    public void MappedKeyAbsentOnThisMachine_IsNotALoadTimeConcern()
    {
        // A well-formed key this machine does not have is a runtime data condition
        // (#85 visibility, #87 failure semantics), not a config error — a config
        // written for one machine can run on another.
        var result = Load("""
            aliases:
              storage-7.nvme_power0: cpu_power
            """);

        Assert.Equal("cpu_power", result.Options.Aliases["storage-7.nvme_power0"]);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Validation_AggregatesAllAliasErrors()
    {
        var exception = Assert.Throws<ConfigFileException>(
            () => Load("""
                aliases:
                  cpu-0.package_power0: total_power
                  gpu-0.core_power: total_power
                """));

        Assert.Equal(ConfigErrorKind.ValidationFailed, exception.Kind);
        // Both keys map to the unknown part "total_power" ...
        Assert.Contains("cpu-0.package_power0", exception.Message);
        Assert.Contains("gpu-0.core_power", exception.Message);
        Assert.Contains("total_power", exception.Message);
        // ... and "total_power" is mapped by two keys (the 1:1 part rule).
        Assert.Contains("more than one sensor key", exception.Message);
    }
}
