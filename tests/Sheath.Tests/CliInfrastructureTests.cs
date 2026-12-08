using Sheath.Cli;

namespace Sheath.Tests
{
    public class CliInfrastructureTests
    {
        [Fact]
        public void CliOutput_RoutesStreamsCorrectly()
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var output = new CliOutput(stdout, stderr);

            output.WriteSuccess("success");
            output.WriteWarning("warn");
            output.WriteError("error", "reason");
            output.WriteInfo("info");

            var outText = stdout.ToString();
            var errText = stderr.ToString();

            Assert.Contains("OK: success", outText);
            Assert.DoesNotContain("WARN", outText);
            Assert.DoesNotContain("ERROR", outText);
            Assert.DoesNotContain("\u001b[", outText);

            Assert.Contains("WARN: warn", errText);
            Assert.Contains("ERROR: error (reason)", errText);
            Assert.DoesNotContain("OK", errText);
            Assert.DoesNotContain("\u001b[", errText);

            Assert.False(output.IsInteractive);
        }

        [Fact]
        public void CliOutput_EscapesMarkupBracketsSafely()
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var output = new CliOutput(stdout, stderr);

            output.WriteSuccess("listening on [::1]:8080");
            output.WriteError("bad [tag] value");

            Assert.Contains("[::1]:8080", stdout.ToString());
            Assert.Contains("[tag]", stderr.ToString());
        }

        [Fact]
        public void BuildRootCommand_ParsesEmptyArgsWithoutErrors()
        {
            var parseResult = Program.BuildRootCommand().Parse([]);

            Assert.Empty(parseResult.Errors);
        }
    }
}
