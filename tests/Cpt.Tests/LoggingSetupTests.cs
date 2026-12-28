using Cpt.Core.Configuration;
using Cpt.Host;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Cpt.Tests;

/// <summary>
/// Serilog wiring from <c>logging.level</c> (ticket #14): the config level name maps to the
/// matching <see cref="LogEventLevel"/> and the configured minimum level actually filters
/// events (verified with an in-memory sink — no console involved).
/// </summary>
public class LoggingSetupTests
{
    [Theory]
    [InlineData("verbose", LogEventLevel.Verbose)]
    [InlineData("debug", LogEventLevel.Debug)]
    [InlineData("information", LogEventLevel.Information)]
    [InlineData("warning", LogEventLevel.Warning)]
    [InlineData("error", LogEventLevel.Error)]
    [InlineData("fatal", LogEventLevel.Fatal)]
    [InlineData("WARNING", LogEventLevel.Warning)] // config validation is case-insensitive
    [InlineData(" Information ", LogEventLevel.Information)]
    public void ParseLevel_MapsKnownLevelNames(string level, LogEventLevel expected)
    {
        Assert.Equal(expected, LoggingSetup.ParseLevel(level));
    }

    [Theory]
    [InlineData("trace")] // a real Serilog level, but not in the config whitelist
    [InlineData("log")]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseLevel_UnknownLevel_Throws(string level)
    {
        Assert.Throws<ArgumentException>(() => LoggingSetup.ParseLevel(level));
    }

    [Fact]
    public void ParseLevel_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => LoggingSetup.ParseLevel(null!));
    }

    [Fact]
    public void Configure_MinimumLevelWarning_FiltersLowerLevels()
    {
        var sink = new CapturingSink();
        var logger = LoggingSetup
            .Configure(new LoggingOptions { Level = "warning" })
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Verbose("v");
        logger.Debug("d");
        logger.Information("i");
        logger.Warning("w");
        logger.Error("e");
        logger.Fatal("f");

        Assert.Equal(["w", "e", "f"], sink.Messages);
    }

    [Fact]
    public void Configure_MinimumLevelDebug_KeepsDebugAndAbove()
    {
        var sink = new CapturingSink();
        var logger = LoggingSetup
            .Configure(new LoggingOptions { Level = "debug" })
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Verbose("v");
        logger.Debug("d");
        logger.Information("i");

        Assert.Equal(["d", "i"], sink.Messages);
    }

    [Fact]
    public void Configure_DefaultLevel_Information_FiltersDebug()
    {
        // Default LoggingOptions.Level is "information": the worker's per-sensor Debug
        // detail must not reach stdout unless the config asks for it.
        var sink = new CapturingSink();
        var logger = LoggingSetup.Configure(new LoggingOptions()).WriteTo.Sink(sink).CreateLogger();

        logger.Debug("d");
        logger.Information("i");

        Assert.Equal(["i"], sink.Messages);
    }

    [Fact]
    public void CreateLogger_NullOptions_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => LoggingSetup.CreateLogger(null!));
        Assert.Throws<ArgumentNullException>(() => LoggingSetup.Configure(null!));
    }

    /// <summary>In-memory sink capturing rendered messages, in emission order.</summary>
    private sealed class CapturingSink : ILogEventSink
    {
        public List<string> Messages { get; } = [];

        public void Emit(LogEvent logEvent) => Messages.Add(logEvent.RenderMessage());
    }
}
