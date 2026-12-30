using System.Xml;
using System.Xml.Linq;

namespace Cpt.Tests.Packaging;

/// <summary>
/// Repo-artifact drift guard for the macOS LaunchDaemon template (ticket #113) — the
/// plist analogue of the config-surface guards (<c>ConfigExampleCoverageTests</c>): the
/// packaging artifact must keep the keys the service documentation promises, or the
/// documented install/verify flow silently stops matching the template. Pure XML parsing
/// of the repo file — no launchd, no privileges, no platform dependency (runs on every
/// CI OS). Deterministic; the values pinned here are the ones
/// <c>docs/service-installation.md</c> (and the plist's own header comment) document:
/// <list type="bullet">
/// <item><description><b>Label</b> — the service id every <c>launchctl print/bootout/
/// disable</c> command in the docs addresses.</description></item>
/// <item><description><b>ProgramArguments</b> — the suffix-less stable binary name the
/// docs' install step places (the Linux unit's ExecStart convention).</description></item>
/// <item><description><b>RunAtLoad / KeepAlive / ThrottleInterval</b> — the documented
/// restart posture: start at bootstrap and every boot, restart on a FAILED exit only
/// (the Restart=on-failure analogue), throttled retries (launchd has no StartLimitBurst
/// equivalent — the docs say so).</description></item>
/// <item><description><b>CPT_CONFIG_PATH</b> — the pinned machine-wide config path (a
/// root daemon's $HOME is /var/root; the docs pin this exact location for the first-run
/// flow).</description></item>
/// </list>
/// </summary>
public class LaunchDaemonPlistTests
{
    private const string ExpectedLabel = "com.github.fassnacht.computer-power-tracker";
    private const string ExpectedBinaryPath = "/usr/local/bin/computer-power-tracker";
    private const string ExpectedConfigPath = "/Library/Application Support/computer-power-tracker/config.yaml";
    private const int ExpectedThrottleInterval = 30;

    [Fact]
    public void Plist_ParsesAsXml_WithPlistRootAndDictChild()
    {
        var document = LoadPlistDocument();

        Assert.Equal("plist", document.Root!.Name.LocalName);
        Assert.Equal("1.0", document.Root.Attribute("version")?.Value);
        var dict = Assert.Single(document.Root.Elements());
        Assert.Equal("dict", dict.Name.LocalName); // the top-level keys/values live here
    }

    [Fact]
    public void Label_IsTheDocumentedServiceId()
    {
        // Every launchctl print/bootout/disable command in docs/service-installation.md
        // addresses this id (system/<label>) — drift breaks the documented commands.
        var entries = LoadTopLevelEntries();

        Assert.Equal(ExpectedLabel, StringValue(entries, "Label"));
    }

    [Fact]
    public void ProgramArguments_RunTheStableSuffixlessBinary()
    {
        // The docs' install step places the release binary (computer-power-tracker-osx-arm64)
        // at this suffix-less path — the Linux unit's ExecStart convention (#13).
        var entries = LoadTopLevelEntries();
        var arguments = Assert.IsType<XElement>(entries["ProgramArguments"]);
        Assert.Equal("array", arguments.Name.LocalName);

        var program = Assert.Single(arguments.Elements());
        Assert.Equal("string", program.Name.LocalName);
        Assert.Equal(ExpectedBinaryPath, program.Value);
    }

    [Fact]
    public void RunAtLoad_IsTrue_StartingAtBootstrapAndAtEveryBoot()
    {
        var entries = LoadTopLevelEntries();

        Assert.Equal("true", Assert.IsType<XElement>(entries["RunAtLoad"]).Name.LocalName);
    }

    [Fact]
    public void KeepAlive_RestartsFailedExitsOnly_WithThrottledRetries()
    {
        var entries = LoadTopLevelEntries();

        // The documented posture: Restart=on-failure analogue — NOT a bare <true/>
        // (which would also restart the graceful exit-0 shutdown).
        var keepAlive = Assert.IsType<XElement>(entries["KeepAlive"]);
        Assert.Equal("dict", keepAlive.Name.LocalName);
        Assert.Equal("false", Assert.IsType<XElement>(DictEntry(keepAlive, "SuccessfulExit")).Name.LocalName);

        // Throttled retries (launchd has no StartLimitBurst equivalent — the docs state
        // the difference explicitly; the value is part of that promise).
        var throttle = Assert.IsType<XElement>(entries["ThrottleInterval"]);
        Assert.Equal("integer", throttle.Name.LocalName);
        Assert.Equal(ExpectedThrottleInterval.ToString(), throttle.Value);
    }

    [Fact]
    public void EnvironmentVariables_PinTheConfigPath()
    {
        // A root daemon's $HOME is /var/root — the default config path would surprise.
        // The docs' first-run flow (--config at this exact path) depends on the pin.
        var entries = LoadTopLevelEntries();
        var environment = Assert.IsType<XElement>(entries["EnvironmentVariables"]);
        Assert.Equal("dict", environment.Name.LocalName);

        var configPath = Assert.IsType<XElement>(DictEntry(environment, "CPT_CONFIG_PATH"));
        Assert.Equal("string", configPath.Name.LocalName);
        Assert.Equal(ExpectedConfigPath, configPath.Value);
    }

    // ---- Locating + parsing the repo artifact (the ConfigExampleCoverageTests pattern) ----

    private static string FindPlistPath()
    {
        // The test binary lives deep under the repo root (tests/Cpt.Tests/bin/<config>/<tfm>/):
        // walk up to the solution file that marks the root (worktree-safe — a worktree
        // carries the same layout).
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ComputerPowerTracker.slnx")))
            {
                return Path.Combine(directory.FullName, "packaging", "launchd", "computer-power-tracker.plist");
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("ComputerPowerTracker.slnx not found above the test binary — repo root not located.");
    }

    private static XDocument LoadPlistDocument()
    {
        var path = FindPlistPath();
        Assert.True(File.Exists(path), $"packaging/launchd/computer-power-tracker.plist not found at '{path}'.");

        // The plist's DOCTYPE references Apple's external DTD — ignore it (no network
        // fetch; the DTD is irrelevant to the key/value structure under test).
        using var stream = File.OpenRead(path);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        return XDocument.Load(reader);
    }

    /// <summary>The top-level &lt;dict&gt; entries as key → value-node pairs (launchd plists
    /// alternate &lt;key&gt; and value elements; an odd tail would be malformed XML for
    /// launchd — the pair loop simply skips it, and the per-key tests fail loudly).</summary>
    private static Dictionary<string, XNode?> LoadTopLevelEntries()
    {
        var document = LoadPlistDocument();
        var dict = Assert.Single(document.Root!.Elements());

        var entries = new Dictionary<string, XNode?>(StringComparer.Ordinal);
        var children = dict.Elements().ToList();
        for (var index = 0; index + 1 < children.Count; index += 2)
        {
            Assert.Equal("key", children[index].Name.LocalName);
            entries[children[index].Value] = children[index + 1];
        }

        return entries;
    }

    /// <summary>One entry inside a nested &lt;dict&gt; element — the same key/value pair
    /// walk as <see cref="LoadTopLevelEntries"/>, one level down.</summary>
    private static XNode DictEntry(XElement dict, string key)
    {
        var children = dict.Elements().ToList();
        for (var index = 0; index + 1 < children.Count; index += 2)
        {
            if (children[index].Name.LocalName == "key" && children[index].Value == key)
            {
                return children[index + 1];
            }
        }

        throw new InvalidOperationException($"The nested dict element has no '{key}' key.");
    }

    private static string? StringValue(Dictionary<string, XNode?> entries, string key)
    {
        Assert.True(entries.ContainsKey(key), $"The plist has no '{key}' key.");
        var value = Assert.IsType<XElement>(entries[key]);
        Assert.Equal("string", value.Name.LocalName);
        return value.Value;
    }
}
