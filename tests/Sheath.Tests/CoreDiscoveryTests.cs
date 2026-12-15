using System.Security.Cryptography;
using System.Text;
using Sheath.Core;

namespace Sheath.Tests;

public sealed class CoreDiscoveryTests : IDisposable
{
    private static readonly string[] Expected114Tags =
    [
        "with_gvisor",
        "with_quic",
        "with_dhcp",
        "with_wireguard",
        "with_utls",
        "with_acme",
        "with_clash_api",
        "with_tailscale",
        "with_ccm",
        "with_ocm",
        "with_cloudflared",
        "with_naive_outbound",
        "with_usbip",
        "with_openvpn",
        "with_openconnect",
        "badlinkname",
        "tfogo_checklinkname0",
        "with_purego",
    ];

    private static readonly string[] Expected115Alpha18Tags = Expected114Tags[1..];

    private readonly string _tempRoot;

    public CoreDiscoveryTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public static TheoryData<string, int, int, int, string?, string, string[]> RealVersionFixtureCases =>
        new()
        {
            { "sing-box-1.14.0-beta.17-version.txt", 1, 14, 0, "beta.17", "1.14.0-beta.17", Expected114Tags },
            { "sing-box-1.14.0-rc.5-version.txt", 1, 14, 0, "rc.5", "1.14.0-rc.5", Expected114Tags },
            { "sing-box-1.14.9-version.txt", 1, 14, 9, null, "1.14.9", Expected114Tags },
            { "sing-box-1.15.0-alpha.18-version.txt", 1, 15, 0, "alpha.18", "1.15.0-alpha.18", Expected115Alpha18Tags },
        };

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, true);
    }

    [Theory]
    [MemberData(nameof(RealVersionFixtureCases))]
    public void ParseVersionOutput_RealSingBoxOutputs_ExtractsVersionAndAllTags(
        string fixtureFileName,
        int expectedMajor,
        int expectedMinor,
        int expectedPatch,
        string? expectedPreRelease,
        string expectedRaw,
        string[] expectedTags
    )
    {
        string output = ReadFixture(fixtureFileName);

        var (version, tags) = CoreInspector.ParseVersionOutput(output);

        Assert.True(version.IsSupported);
        Assert.Equal(expectedMajor, version.Major);
        Assert.Equal(expectedMinor, version.Minor);
        Assert.Equal(expectedPatch, version.Patch);
        Assert.Equal(expectedPreRelease, version.PreRelease);
        Assert.Equal(expectedRaw, version.Raw);
        Assert.Equal(expectedTags, tags);
    }

    [Theory]
    [InlineData("sing-box version 1.14.1-rc.2\nTags: with_clash_api\n", true, "1.14.1-rc.2", 1)]
    [InlineData("sing-box version 1.13.9\nTags:\n", false, "1.13.9", 0)]
    public void ParseVersionOutput_ParseVersionAndTags(
        string output,
        bool expectedSupported,
        string expectedRaw,
        int expectedTagCount
    )
    {
        var (version, tags) = CoreInspector.ParseVersionOutput(output);

        Assert.Equal(expectedSupported, version.IsSupported);
        Assert.Equal(expectedRaw, version.Raw);
        Assert.Equal(expectedTagCount, tags.Count);
    }

    [Fact]
    public void ParseVersionOutput_InvalidText_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() =>
            CoreInspector.ParseVersionOutput("unexpected output")
        );
    }

    [Fact]
    public async Task InspectAsync_ComputesSha256AndMetadata()
    {
        string fakeBinary = Path.Combine(_tempRoot, SheathPaths.CoreExecutableName);
        byte[] content = "fake-sing-box-binary"u8.ToArray();
        await File.WriteAllBytesAsync(
            fakeBinary,
            content,
            TestContext.Current.CancellationToken
        );

        var runner = new FakeProcessRunner(
            new ProcessResult(
                0,
                ReadFixture("sing-box-1.14.9-version.txt"),
                string.Empty
            )
        );

        var inspector = new CoreInspector(runner);
        CoreMetadata metadata = await inspector.InspectAsync(
            fakeBinary,
            TestContext.Current.CancellationToken
        );

        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(content));
        Assert.Equal(fakeBinary, metadata.BinaryPath);
        Assert.Equal(1, metadata.Version.Major);
        Assert.Equal(14, metadata.Version.Minor);
        Assert.Equal(9, metadata.Version.Patch);
        Assert.Null(metadata.Version.PreRelease);
        Assert.Equal("1.14.9", metadata.Version.Raw);
        Assert.True(metadata.Version.IsSupported);
        Assert.Equal(Expected114Tags, metadata.Tags);
        Assert.Equal(expectedSha, metadata.Sha256);
    }

    [Fact]
    public void Locate_FollowsManagedThenPathThenDefaultPrecedence()
    {
        string dataRoot = Path.Combine(_tempRoot, "data");
        string pathDir = Path.Combine(_tempRoot, "path-bin");
        string defaultDir = Path.Combine(_tempRoot, "default-bin");
        Directory.CreateDirectory(pathDir);
        Directory.CreateDirectory(defaultDir);

        var paths = new SheathPaths(
            dataRoot: dataRoot,
            configRoot: Path.Combine(_tempRoot, "config")
        );
        string pathBin = CreateRunnableDummy(
            Path.Combine(pathDir, SheathPaths.CoreExecutableName)
        );
        string defaultBin = CreateRunnableDummy(
            Path.Combine(defaultDir, SheathPaths.CoreExecutableName)
        );

        // 1. 仅存在 default
        var locatorNoPath = new CoreLocator(
            paths,
            pathOverride: string.Empty,
            defaultCandidatesOverride: [defaultBin]
        );
        LocatedCore? fromDefault = locatorNoPath.Locate();
        Assert.NotNull(fromDefault);
        Assert.Equal(CoreSource.SystemDefault, fromDefault.Source);
        Assert.Equal(defaultBin, fromDefault.BinaryPath);

        // 2. PATH 优先于 default
        var locatorWithPath = new CoreLocator(
            paths,
            pathOverride: $"\"{pathDir}\"",
            defaultCandidatesOverride: [defaultBin]
        );
        LocatedCore? fromPath = locatorWithPath.Locate();
        Assert.NotNull(fromPath);
        Assert.Equal(CoreSource.Path, fromPath.Source);
        Assert.Equal(pathBin, fromPath.BinaryPath);

        // 3. 托管当前版本优先于 PATH
        string managedBin = CreateRunnableDummy(
            paths.GetCoreVersionBinaryPath("1.14.0")
        );
        LocatedCore? noCurrentFallsBackToPath = locatorWithPath.Locate();
        Assert.NotNull(noCurrentFallsBackToPath);
        Assert.Equal(CoreSource.Path, noCurrentFallsBackToPath.Source);

        LocatedCore? fromManaged = locatorWithPath.Locate("1.14.0");
        Assert.NotNull(fromManaged);
        Assert.Equal(CoreSource.Managed, fromManaged.Source);
        Assert.Equal(managedBin, fromManaged.BinaryPath);

        // 4. preferSystemCore=true 与 LocateExternal() 旁路托管目录
        LocatedCore? preferSystem = locatorWithPath.Locate(
            "1.14.0",
            preferSystemCore: true
        );
        Assert.NotNull(preferSystem);
        Assert.Equal(CoreSource.Path, preferSystem.Source);
        Assert.Equal(pathBin, preferSystem.BinaryPath);

        LocatedCore? externalOnly = locatorWithPath.LocateExternal();
        Assert.NotNull(externalOnly);
        Assert.Equal(CoreSource.Path, externalOnly.Source);
        Assert.Equal(pathBin, externalOnly.BinaryPath);
    }

    private static string ReadFixture(string fileName) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName));

    private static string CreateRunnableDummy(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "dummy", Encoding.UTF8);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            );
        }

        return filePath;
    }
}