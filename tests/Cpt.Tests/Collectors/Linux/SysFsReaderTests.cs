using Cpt.Collectors.Linux;

namespace Cpt.Tests.Collectors.Linux;

/// <summary>
/// Direct unit tests for <see cref="SysFsReader"/> (review m6 — the collectors' only filesystem
/// seam): the default root, raw content delivery, the defensive null/false contract for
/// missing/unreadable paths, ordinal-sorted listings, '/' separator translation and argument
/// guards. Fixture trees go through <see cref="SysFsFixture"/>; the one test using a
/// ':'-in-name path (RAPL domain layout) is marked <see cref="ColonNameFactAttribute"/> —
/// Windows cannot host such names (see that attribute for the verified failure mode).
/// </summary>
public class SysFsReaderTests
{
    [Fact]
    public void Constructor_NullOrWhitespace_RootDefaultsToSys()
    {
        Assert.Equal(SysFsReader.DefaultRoot, new SysFsReader().Root);
        Assert.Equal(SysFsReader.DefaultRoot, new SysFsReader(null).Root);
        Assert.Equal(SysFsReader.DefaultRoot, new SysFsReader("   ").Root);
    }

    [ColonNameFact]
    public void ReadFileText_ExistingFile_ReturnsRawContent_Untrimmed()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/powercap/intel-rapl:0/energy_uj", "  42 \n"); // raw: callers trim
        Assert.Equal("  42 \n", fixture.Reader.ReadFileText("class/powercap/intel-rapl:0/energy_uj"));
    }

    [Fact]
    public void ReadFileText_MissingFile_ReturnsNull_NeverThrows()
    {
        using var fixture = new SysFsFixture();
        Assert.Null(fixture.Reader.ReadFileText("class/hwmon/hwmon9/name"));
        Assert.Null(fixture.Reader.ReadFileText("no/such/directory/at/all"));
    }

    [Fact]
    public void ReadFileText_EmptyOrNullPath_Throws()
    {
        using var fixture = new SysFsFixture();
        Assert.Throws<ArgumentException>(() => fixture.Reader.ReadFileText(""));
        Assert.Throws<ArgumentNullException>(() => fixture.Reader.ReadFileText(null!));
    }

    [Fact]
    public void ListDirectory_MissingDirectory_ReturnsNull_ExistingEmptyDirectory_ReturnsEmpty()
    {
        using var fixture = new SysFsFixture();
        Assert.Null(fixture.Reader.ListDirectory("class/hwmon")); // missing → null

        Directory.CreateDirectory(Path.Combine(fixture.RootPath, "class", "hwmon", "empty"));
        Assert.Empty(fixture.Reader.ListDirectory("class/hwmon/empty")!); // existing but empty → empty list
    }

    [Fact]
    public void ListDirectory_ReturnsEntryNames_OrdinalSorted()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/HWMON0/name", "x");
        fixture.WriteFile("class/hwmon/hwmon10/name", "x");
        fixture.WriteFile("class/hwmon/hwmon2/name", "x");

        // Ordinal (not natural) order: uppercase before lowercase, "10" before "2".
        Assert.Equal(["HWMON0", "hwmon10", "hwmon2"], fixture.Reader.ListDirectory("class/hwmon")!);
    }

    [Fact]
    public void FileExists_DistinguishesPresentMissingAndDirectories()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");

        Assert.True(fixture.Reader.FileExists("class/hwmon/hwmon0/name"));
        Assert.False(fixture.Reader.FileExists("class/hwmon/hwmon0/temp1_input")); // sibling missing
        Assert.False(fixture.Reader.FileExists("class/hwmon/hwmon0")); // a directory is not a file
        Assert.False(fixture.Reader.FileExists("no/such/file"));
    }

    [Fact]
    public void RelativePaths_SeparatorTranslation_AcceptsSlashesAndPlatformSeparator()
    {
        using var fixture = new SysFsFixture();
        fixture.WriteFile("class/hwmon/hwmon0/name", "coretemp");

        // '/' works everywhere (translated by the reader)…
        Assert.Equal("coretemp", fixture.Reader.ReadFileText("class/hwmon/hwmon0/name"));

        // …and the platform separator works too (no-op translation on its own platform).
        var platformPath = string.Join(Path.DirectorySeparatorChar.ToString(), ["class", "hwmon", "hwmon0", "name"]);
        Assert.Equal("coretemp", fixture.Reader.ReadFileText(platformPath));
    }
}
