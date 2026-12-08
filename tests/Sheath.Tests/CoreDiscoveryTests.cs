using System.Security.Cryptography;
using System.Text;
using Sheath.Core;

namespace Sheath.Tests
{
    public sealed class CoreDiscoveryTests : IDisposable
    {
        private readonly string _tempRoot;

        public CoreDiscoveryTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), $"sheath-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, true);
        }

        [Theory]
        [InlineData(
            "sing-box version 1.14.0\nEnvironment: go1.26.7 linux/amd64\nTags: with_gvisor,with_quic\n",
            true,
            "1.14.0",
            2
        )]
        [InlineData("sing-box version 1.14.1-rc.2\nTags: with_clash_api\n", true, "1.14.1-rc.2", 1)]
        [InlineData("sing-box version 1.13.9\nTags:\n", false, "1.13.9", 0)]
        public void ParseVersionOutput_ParseVersionAndTags(
            string output,
            bool expectedSupported,
            string expectedRaw,
            int expectedTagCount
        )
        {
            (var version, var tags) = CoreInspector.ParseVersionOutput(output);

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
                    "sing-box version 1.14.0\nTags: with_gvisor,with_clash_api\n",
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
            Assert.True(metadata.Version.IsSupported);
            Assert.Equal(["with_gvisor", "with_clash_api"], metadata.Tags);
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

            // 3. 托管目录优先于 PATH
            string managedBin = CreateRunnableDummy(paths.CurrentCoreBinaryPath);
            LocatedCore? fromManaged = locatorWithPath.Locate();
            Assert.NotNull(fromManaged);
            Assert.Equal(CoreSource.Managed, fromManaged.Source);
            Assert.Equal(managedBin, fromManaged.BinaryPath);
        }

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

        private sealed class FakeProcessRunner(ProcessResult result) : IProcessRunner
        {
            public Task<ProcessResult> RunAsync(
                string fileName,
                IReadOnlyList<string> arguments,
                string? workingDirectory = null,
                CancellationToken cancellationToken = default
            ) => Task.FromResult(result);
        }
    }
}
