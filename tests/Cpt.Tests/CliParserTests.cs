using Cpt.Host;

namespace Cpt.Tests;

/// <summary>
/// Command-line parsing (ticket #1 scope: --config plus -h/--help;
/// ticket #2 adds --list-sensors; ticket #46 adds --diagnose;
/// ticket #98 adds --version).
/// </summary>
public class CliParserTests
{
    [Fact]
    public void Parse_NoArguments_SucceedsWithoutConfigPath()
    {
        var result = CliParser.Parse([]);

        Assert.True(result.Success);
        Assert.Null(result.ConfigPath);
        Assert.False(result.HelpRequested);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Parse_ConfigWithSeparateValue()
    {
        var result = CliParser.Parse(["--config", "/path/to/config.yaml"]);

        Assert.True(result.Success);
        Assert.Equal("/path/to/config.yaml", result.ConfigPath);
    }

    [Fact]
    public void Parse_ConfigWithInlineValue()
    {
        var result = CliParser.Parse(["--config=/path/to/config.yaml"]);

        Assert.True(result.Success);
        Assert.Equal("/path/to/config.yaml", result.ConfigPath);
    }

    [Fact]
    public void Parse_DuplicateConfigOption_LastOneWins()
    {
        var result = CliParser.Parse(["--config", "/first.yaml", "--config", "/second.yaml"]);

        Assert.True(result.Success);
        Assert.Equal("/second.yaml", result.ConfigPath);
    }

    public static IEnumerable<object[]> ConfigWithoutUsableValueCases()
    {
        yield return new object[] { new[] { "--config" } };
        yield return new object[] { new[] { "--config", "" } };
        yield return new object[] { new[] { "--config", "   " } };
        yield return new object[] { new[] { "--config=" } };
        yield return new object[] { new[] { "--config", "--other" } };
    }

    [Theory]
    [MemberData(nameof(ConfigWithoutUsableValueCases))]
    public void Parse_ConfigWithoutUsableValue_Fails(string[] args)
    {
        var result = CliParser.Parse(args);

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Contains("--config", result.Error);
    }

    [Theory]
    [InlineData("--verbose")]
    [InlineData("-x")]
    public void Parse_UnknownOption_WarnsButSucceeds(string unknown)
    {
        var result = CliParser.Parse([unknown]);

        Assert.True(result.Success);
        Assert.Null(result.ConfigPath);
        Assert.Contains(result.Warnings, warning => warning.Contains(unknown));
    }

    [Fact]
    public void Parse_PositionalArgument_WarnsButSucceeds()
    {
        var result = CliParser.Parse(["leftover"]);

        Assert.True(result.Success);
        Assert.Contains(result.Warnings, warning => warning.Contains("leftover"));
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void Parse_HelpFlag_IsRecognized(string flag)
    {
        var result = CliParser.Parse([flag]);

        Assert.True(result.Success);
        Assert.True(result.HelpRequested);
    }

    [Fact]
    public void Parse_HelpWithConfig_HelpWins()
    {
        var result = CliParser.Parse(["--help", "--config", "/x.yaml"]);

        Assert.True(result.Success);
        Assert.True(result.HelpRequested);
        Assert.Equal("/x.yaml", result.ConfigPath);
    }

    public static IEnumerable<object[]> HelpWithBrokenConfigCases()
    {
        // Every shape of a broken --config (missing, empty, blank, inline-empty, value
        // that looks like an option), each combined with a help flag — both argument
        // orders, long (--help) and short (-h) form. Note: --config -h is deliberately
        // NOT a case — the established convention only rejects "--"-prefixed config
        // values, so a single-dash token is consumed as the path (pre-existing, out of
        // scope for #17; there is no parse error for help to win over).
        yield return new object[] { new[] { "--help", "--config" } };
        yield return new object[] { new[] { "--config", "--help" } };
        yield return new object[] { new[] { "-h", "--config" } };
        yield return new object[] { new[] { "--help", "--config", "" } };
        yield return new object[] { new[] { "--config", "", "--help" } };
        yield return new object[] { new[] { "--help", "--config", "   " } };
        yield return new object[] { new[] { "--help", "--config=" } };
        yield return new object[] { new[] { "--config=", "--help" } };
        yield return new object[] { new[] { "--help", "--config", "--other" } };
    }

    [Theory]
    [MemberData(nameof(HelpWithBrokenConfigCases))]
    public void Parse_HelpWithBrokenConfig_HelpWins(string[] args)
    {
        // Ticket #17: --help has the top documented precedence — it wins over a --config
        // parse error too (before the fix, Parse returned early on the config error and
        // dropped helpRequested). Program.cs shows the usage and exits 0 whenever
        // HelpRequested is set, so the parser must preserve it even when --config fails.
        var result = CliParser.Parse(args);

        Assert.True(result.Success);
        Assert.Null(result.Error);
        Assert.True(result.HelpRequested);
    }

    [Fact]
    public void Parse_BrokenConfigWithoutHelp_StillFails()
    {
        // The flip side of ticket #17: help wins only when a help flag is actually
        // present — a broken --config alone must stay a fatal parse error.
        var result = CliParser.Parse([CliParser.ListSensorsOption, "--config"]);

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Contains("--config", result.Error);
        Assert.True(result.ListSensorsRequested);
    }

    [Fact]
    public void UsageText_MentionsConfigAndEnvironmentVariable()
    {
        Assert.Contains("--config", CliParser.UsageText);
        Assert.Contains("CPT_CONFIG_PATH", CliParser.UsageText);
    }

    [Fact]
    public void Parse_ListSensorsFlag_IsRecognized()
    {
        var result = CliParser.Parse([CliParser.ListSensorsOption]);

        Assert.True(result.Success);
        Assert.True(result.ListSensorsRequested);
        Assert.False(result.HelpRequested);
        Assert.Null(result.ConfigPath);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Parse_ListSensorsWithConfig_BothAreParsed()
    {
        var result = CliParser.Parse([CliParser.ListSensorsOption, "--config", "/x.yaml"]);

        Assert.True(result.Success);
        Assert.True(result.ListSensorsRequested);
        Assert.Equal("/x.yaml", result.ConfigPath);
    }

    [Fact]
    public void Parse_ListSensorsWithHelp_BothFlagsAreParsedIndependently()
    {
        // The parser reports both flags; which one takes precedence (--help wins) is a
        // Program.cs decision and not covered by these parser tests.
        var result = CliParser.Parse(["--help", CliParser.ListSensorsOption]);

        Assert.True(result.Success);
        Assert.True(result.HelpRequested);
        Assert.True(result.ListSensorsRequested);
    }

    [Theory]
    [InlineData("--list")]
    [InlineData("--list-sensors=true")]
    public void Parse_NearMissOfListSensors_WarnsButDoesNotEnable(string unknown)
    {
        var result = CliParser.Parse([unknown]);

        Assert.True(result.Success);
        Assert.False(result.ListSensorsRequested);
        Assert.Contains(result.Warnings, warning => warning.Contains(unknown));
    }

    [Fact]
    public void UsageText_MentionsListSensors()
    {
        Assert.Contains("--list-sensors", CliParser.UsageText);
    }

    [Fact]
    public void Parse_DiagnoseFlag_IsRecognized()
    {
        var result = CliParser.Parse([CliParser.DiagnoseOption]);

        Assert.True(result.Success);
        Assert.True(result.DiagnoseRequested);
        Assert.False(result.HelpRequested);
        Assert.False(result.ListSensorsRequested);
        Assert.Null(result.ConfigPath);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Parse_DiagnoseWithConfig_BothAreParsed()
    {
        var result = CliParser.Parse([CliParser.DiagnoseOption, "--config", "/x.yaml"]);

        Assert.True(result.Success);
        Assert.True(result.DiagnoseRequested);
        Assert.Equal("/x.yaml", result.ConfigPath);
    }

    [Fact]
    public void Parse_DiagnoseWithHelp_BothFlagsAreParsedIndependently()
    {
        // The parser reports both flags; which one takes precedence (--help wins) is a
        // Program.cs decision and not covered by these parser tests.
        var result = CliParser.Parse(["--help", CliParser.DiagnoseOption]);

        Assert.True(result.Success);
        Assert.True(result.HelpRequested);
        Assert.True(result.DiagnoseRequested);
    }

    [Theory]
    [InlineData("--diagnos")]
    [InlineData("--diagnose=true")]
    public void Parse_NearMissOfDiagnose_WarnsButDoesNotEnable(string unknown)
    {
        var result = CliParser.Parse([unknown]);

        Assert.True(result.Success);
        Assert.False(result.DiagnoseRequested);
        Assert.Contains(result.Warnings, warning => warning.Contains(unknown));
    }

    [Fact]
    public void UsageText_MentionsDiagnoseWithExitCodeAndPrecedence()
    {
        Assert.Contains("--diagnose", CliParser.UsageText);
        Assert.Contains("Exit code", CliParser.UsageText);
        // Ticket #98: the precedence chain now starts at --version.
        Assert.Contains("--help wins over --version", CliParser.UsageText);
    }

    [Fact]
    public void Parse_VersionFlag_IsRecognized()
    {
        var result = CliParser.Parse([CliParser.VersionOption]);

        Assert.True(result.Success);
        Assert.True(result.VersionRequested);
        Assert.False(result.HelpRequested);
        Assert.False(result.DiagnoseRequested);
        Assert.False(result.ListSensorsRequested);
        Assert.Null(result.ConfigPath);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Parse_VersionWithConfig_BothAreParsed()
    {
        var result = CliParser.Parse([CliParser.VersionOption, "--config", "/x.yaml"]);

        Assert.True(result.Success);
        Assert.True(result.VersionRequested);
        Assert.Equal("/x.yaml", result.ConfigPath);
    }

    [Fact]
    public void Parse_VersionWithHelp_BothFlagsAreParsedIndependently()
    {
        // The parser reports both flags; which one takes precedence (--help wins) is a
        // Program.cs decision and not covered by these parser tests.
        var result = CliParser.Parse(["--help", CliParser.VersionOption]);

        Assert.True(result.Success);
        Assert.True(result.HelpRequested);
        Assert.True(result.VersionRequested);
    }

    public static IEnumerable<object[]> VersionWithBrokenConfigCases()
    {
        // Ticket #98: --version is checked right after --help — it wins over a broken
        // --config too (the #17 help discipline, applied to the cheapest one-shot), in
        // both argument orders.
        yield return new object[] { new[] { "--version", "--config" } };
        yield return new object[] { new[] { "--config", "--version" } };
        yield return new object[] { new[] { "--version", "--config", "" } };
        yield return new object[] { new[] { "--config", "", "--version" } };
        yield return new object[] { new[] { "--version", "--config", "--other" } };
    }

    [Theory]
    [MemberData(nameof(VersionWithBrokenConfigCases))]
    public void Parse_VersionWithBrokenConfig_VersionWins(string[] args)
    {
        var result = CliParser.Parse(args);

        Assert.True(result.Success);
        Assert.Null(result.Error);
        Assert.True(result.VersionRequested);
    }

    [Fact]
    public void Parse_BrokenConfigWithoutVersion_StillFails()
    {
        // The flip side of ticket #98: --version wins only when the flag is actually
        // present — a broken --config next to --diagnose stays a fatal parse error.
        var result = CliParser.Parse([CliParser.DiagnoseOption, "--config"]);

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        Assert.Contains("--config", result.Error);
        Assert.False(result.VersionRequested);
    }

    [Theory]
    [InlineData("-v")]
    [InlineData("--vers")]
    [InlineData("--version=true")]
    public void Parse_NearMissOfVersion_WarnsButDoesNotEnable(string unknown)
    {
        // Ticket #98: minimal surface — NO -v alias, no inline-value form; near-misses
        // stay unrecognized options (warned, ignored).
        var result = CliParser.Parse([unknown]);

        Assert.True(result.Success);
        Assert.False(result.VersionRequested);
        Assert.Contains(result.Warnings, warning => warning.Contains(unknown));
    }

    [Fact]
    public void UsageText_MentionsVersion()
    {
        Assert.Contains("--version", CliParser.UsageText);
        Assert.Contains("Exit code: 0", CliParser.UsageText);
    }
}
