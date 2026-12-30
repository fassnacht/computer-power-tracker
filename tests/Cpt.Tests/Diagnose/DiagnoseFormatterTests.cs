using Cpt.Host.Diagnose;

namespace Cpt.Tests.Diagnose;

/// <summary>
/// Diagnose report rendering (ticket #46): header/platform lines, per-section verdicts and
/// aligned source lines (status column, keys arrow), the would-publish dry-run block
/// (including the zero-source verdict + the permissions hint) and the coverage note.
/// Hand-built reports — the runner's composition is covered separately.
/// </summary>
public class DiagnoseFormatterTests
{
    private static DiagnoseReport SampleReport() => new(
        "Linux",
        [
            new DiagnoseSection(
                "CPU package power (RAPL / powercap)",
                "class/powercap: 1 RAPL zone(s) — 1 package domain(s), 0 sub-domain(s); 1 package domain(s) readable.",
                [new DiagnoseSource("intel-rapl:0", DiagnoseSourceStatus.Readable, "energy counter readable.", ["cpu-0.package_power"])]),
            new DiagnoseSection(
                "GPU power",
                "AMD: no amdgpu cards found. NVIDIA: nvidia-smi not found on PATH.",
                [new DiagnoseSource("nvidia-smi", DiagnoseSourceStatus.Absent, "not found on PATH — expected on non-NVIDIA machines.", [])]),
        ],
        ["cpu-0.package_power"]);

    // The formatter joins its lines with Environment.NewLine (platform-native console
    // output — CRLF on Windows, by design); structural assertions that compare whole
    // lines normalize to LF first so they hold on every host.
    private static string LF(string text) => text.Replace("\r\n", "\n");

    [Fact]
    public void Format_RendersHeaderPlatformAndSections()
    {
        var text = LF(DiagnoseFormatter.Format(SampleReport()));
        var lines = text.Split('\n');

        Assert.StartsWith("computer-power-tracker — power source diagnostics", lines[0]);
        Assert.Equal(new string('=', lines[0].Length), lines[1]);
        Assert.Contains("Platform: Linux", lines);
        Assert.Contains("CPU package power (RAPL / powercap)", lines);
        Assert.Contains("  class/powercap: 1 RAPL zone(s) — 1 package domain(s), 0 sub-domain(s); 1 package domain(s) readable.", lines);
        Assert.Contains("GPU power", lines);
    }

    [Fact]
    public void Format_SourceLines_CarryNameStatusDetailAndKeys()
    {
        var text = DiagnoseFormatter.Format(SampleReport());
        var lines = text.Split('\n');

        var raplLine = lines.Single(line => line.TrimStart().StartsWith("intel-rapl:0"));
        Assert.StartsWith("  intel-rapl:0", raplLine);
        Assert.Contains("READABLE", raplLine);
        Assert.Contains("energy counter readable.", raplLine);
        Assert.Contains("→ cpu-0.package_power", raplLine);

        var smiLine = lines.Single(line => line.TrimStart().StartsWith("nvidia-smi"));
        Assert.Contains("ABSENT", smiLine);
        Assert.DoesNotContain("→", smiLine); // absent sources carry no keys
    }

    [Fact]
    public void Format_StatusColumn_IsAlignedAcrossNameWidths()
    {
        var report = new DiagnoseReport(
            "Linux",
            [new DiagnoseSection(
                "Test",
                "verdict",
                [
                    new DiagnoseSource("a", DiagnoseSourceStatus.Readable, "detail-a", []),
                    new DiagnoseSource("a-much-longer-device-name", DiagnoseSourceStatus.Readable, "detail-b", []),
                ])],
            []);

        var lines = DiagnoseFormatter.Format(report).Split('\n');
        var lineA = lines.Single(line => line.Contains("detail-a"));
        var lineB = lines.Single(line => line.Contains("detail-b"));

        // Both status tokens start at the same column (name column padded to the longest name).
        Assert.Equal(lineA.IndexOf("READABLE", StringComparison.Ordinal), lineB.IndexOf("READABLE", StringComparison.Ordinal));
        Assert.True(lineA.IndexOf("READABLE", StringComparison.Ordinal) > 0);
    }

    [Theory]
    [InlineData(DiagnoseSourceStatus.Readable, "READABLE")]
    [InlineData(DiagnoseSourceStatus.PresentNotReadable, "NOT READABLE")]
    [InlineData(DiagnoseSourceStatus.PresentNotCollected, "NOT COLLECTED")]
    [InlineData(DiagnoseSourceStatus.Unavailable, "UNAVAILABLE")]
    [InlineData(DiagnoseSourceStatus.Absent, "ABSENT")]
    public void Format_StatusVocabulary(DiagnoseSourceStatus status, string expected)
    {
        var report = new DiagnoseReport(
            "Linux",
            [new DiagnoseSection("Test", "verdict", [new DiagnoseSource("src", status, "detail", [])])],
            []);

        Assert.Contains(expected, DiagnoseFormatter.Format(report));
    }

    [Fact]
    public void Format_WouldPublishBlock_ListsKeysOnePerLine()
    {
        var report = new DiagnoseReport(
            "Linux",
            [new DiagnoseSection("Test", "verdict", [])],
            ["cpu-0.package_power", "gpu-0.core_power"]);

        var lines = LF(DiagnoseFormatter.Format(report)).Split('\n'); // whole-line comparisons — see LF
        var index = Array.IndexOf(lines, "Would publish (power sensors — dry run)");

        Assert.True(index >= 0);
        Assert.Equal("  2 power sensor(s):", lines[index + 1]);
        Assert.Equal("    cpu-0.package_power", lines[index + 2]);
        Assert.Equal("    gpu-0.core_power", lines[index + 3]);
    }

    [Fact]
    public void Format_NoReadableSource_SaysNoneAndHintsAtPermissions()
    {
        var report = new DiagnoseReport(
            "Linux",
            [new DiagnoseSection(
                "Test",
                "verdict",
                [
                    new DiagnoseSource("rapl-zone", DiagnoseSourceStatus.PresentNotReadable, "unreadable", []),
                    new DiagnoseSource("other", DiagnoseSourceStatus.PresentNotReadable, "unreadable", []),
                ])],
            []);

        var text = DiagnoseFormatter.Format(report);

        Assert.Contains("none — no readable power source found on this machine.", text);
        Assert.Contains("hint: 2 source(s) exist but could not be read", text);
        Assert.Contains("permissions", text);
    }

    [Fact]
    public void Format_NoReadableSourceWithoutBlockedSources_NoHint()
    {
        var report = new DiagnoseReport(
            "Linux",
            [new DiagnoseSection("Test", "verdict", [new DiagnoseSource("absent-thing", DiagnoseSourceStatus.Absent, "gone", [])])],
            []);

        var text = DiagnoseFormatter.Format(report);

        Assert.Contains("none — no readable power source found on this machine.", text);
        Assert.DoesNotContain("hint:", text);
    }

    [Fact]
    public void Format_AlwaysIncludesTheCoverageNote()
    {
        var text = DiagnoseFormatter.Format(SampleReport());

        Assert.Contains("Coverage", text);
        Assert.Contains("hardware sensor or counter", text); // N3: keys are backed by sensors/counters ...
        Assert.Contains("energy-counter delta", text);        // ... RAPL power being a counter delta, not a direct watt reading
        Assert.Contains("derivation caveats", text);          // the caveat framing (ticket #111: the note grew platform-specific clauses)
        Assert.Contains("energy-model estimates", text);      // ... macOS cpu/gpu power being powermetrics estimates, not metrology
        Assert.Contains("AppleSmartBattery PMU telemetry", text); // ... the macOS system-power key's source (#118)
        Assert.Contains("empirical consistency check (#53/#118)", text); // ... under the #53 validation
        Assert.Contains("calculated.system.overall", text);  // the #87 formula engine's overall is named ...
        Assert.Contains("config-free by design (#46)", text); // ... and the config-free diagnose posture is stated (no alias resolution here)
        Assert.DoesNotContain("roadmap", text);               // the stale "planned / roadmap Phase 5" framing must not regress
        Assert.Contains("no estimated", text);          // (fragments — the note wraps across lines)
        Assert.Contains("values are part of this report", text);
        Assert.Contains("--list-sensors", text);        // the pointer to the full alias view
        Assert.Contains("reports no sample values", text);
        Assert.Contains("default collector.components toggles", text); // N2: the dry-run's toggle assumption
    }

    [Fact]
    public void Format_UnsupportedPlatformSection_Renders()
    {
        // The gap verdict's shape on a platform without probes (post-#111: Linux, Windows
        // AND macOS have probes — the gap is for the remaining platforms).
        var report = new DiagnoseReport(
            "Darwin Kernel Version 99",
            [new DiagnoseSection("Platform support", "No power-source probes for Darwin yet — nothing can be diagnosed on this platform.", [])],
            []);

        var text = DiagnoseFormatter.Format(report);

        Assert.Contains("Platform: Darwin Kernel Version 99", text);
        Assert.Contains("Platform support", text);
        Assert.Contains("none — no readable power source found on this machine.", text);
    }

    [Fact]
    public void Format_NullReport_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => DiagnoseFormatter.Format(null!));
    }
}
