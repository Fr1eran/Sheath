using System.Text;
using Sheath.Core;
using Sheath.Platform.Windows;

namespace Sheath.Tests;

public sealed class WindowsLogReaderTests : IDisposable
{
    private readonly string _tempDir;

    public WindowsLogReaderTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "sheath-win-log-tests-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TryReadTailTextAsync_MissingOrEmptyFile_ReturnsNull(bool createEmptyFile)
    {
        string logPath = Path.Combine(_tempDir, createEmptyFile ? "sing-box.log" : Path.Combine("state", "sing-box.log"));
        if (createEmptyFile)
        {
            await File.WriteAllTextAsync(logPath, string.Empty, TestContext.Current.CancellationToken);
        }

        string? tail = await WindowsLogReader.TryReadTailTextAsync(
            logPath,
            lines: 10,
            TestContext.Current.CancellationToken
        );

        Assert.Null(tail);
    }

    [Theory]
    [InlineData("line1\r\nline2\r\nline3\r\nline4\r\nline5\r\n", 2, false, "line4\r\nline5")]
    [InlineData("alpha\nbeta\ngamma", 2, false, "beta\ngamma")]
    [InlineData("first\nsecond\n", 50, true, "first\nsecond")]
    public async Task TryReadTailTextAsync_ReturnsExpectedTailLines(
        string content,
        int lines,
        bool emitBom,
        string expected
    )
    {
        string logPath = Path.Combine(_tempDir, $"sing-box-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(
            logPath,
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom),
            TestContext.Current.CancellationToken
        );

        string? tail = await WindowsLogReader.TryReadTailTextAsync(
            logPath,
            lines: lines,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(expected, tail);
    }

    [Fact]
    public async Task TryReadTailTextAsync_LargeFile_ReadsAcrossScanChunks()
    {
        string logPath = Path.Combine(_tempDir, "sing-box.log");
        StringBuilder sb = new();
        for (int i = 1; i <= 500; i++)
        {
            sb.Append($"log-entry-{i:D4}-").Append('x', 40).Append('\n');
        }

        await File.WriteAllTextAsync(logPath, sb.ToString(), TestContext.Current.CancellationToken);

        string? tail = await WindowsLogReader.TryReadTailTextAsync(
            logPath,
            lines: 3,
            TestContext.Current.CancellationToken
        );

        Assert.NotNull(tail);
        string[] tailLines = tail.Split('\n');
        Assert.Equal(3, tailLines.Length);
        Assert.StartsWith("log-entry-0498-", tailLines[0]);
        Assert.StartsWith("log-entry-0499-", tailLines[1]);
        Assert.StartsWith("log-entry-0500-", tailLines[2]);
    }

    [Fact]
    public async Task TryReadTailTextAsync_WorksWhileWriterHoldsFileOpenWithSharedAccess()
    {
        string logPath = Path.Combine(_tempDir, "sing-box.log");
        await using FileStream writer = new(
            logPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete
        );
        byte[] bytes = Encoding.UTF8.GetBytes("one\ntwo\nthree\n");
        await writer.WriteAsync(bytes, TestContext.Current.CancellationToken);
        await writer.FlushAsync(TestContext.Current.CancellationToken);

        string? tail = await WindowsLogReader.TryReadTailTextAsync(
            logPath,
            lines: 2,
            TestContext.Current.CancellationToken
        );

        Assert.Equal("two\nthree", tail);
    }

    [Fact]
    public async Task StreamLogsAsync_NoFollow_MissingFile_ReturnsZeroWithNoOutput()
    {
        string missingPath = Path.Combine(_tempDir, "missing.log");
        using StringWriter output = new();

        int exitCode = await WindowsLogReader.StreamLogsAsync(
            missingPath,
            follow: false,
            lines: 20,
            output,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public async Task StreamLogsAsync_NoFollow_WritesLastNLinesAndReturnsZero()
    {
        string logPath = Path.Combine(_tempDir, "sing-box.log");
        await File.WriteAllTextAsync(
            logPath,
            "l1\nl2\nl3\nl4\n",
            TestContext.Current.CancellationToken
        );
        using StringWriter output = new();

        int exitCode = await WindowsLogReader.StreamLogsAsync(
            logPath,
            follow: false,
            lines: 2,
            output,
            TestContext.Current.CancellationToken
        );

        Assert.Equal(0, exitCode);
        Assert.Equal("l3\nl4\n", output.ToString());
    }

    [Fact]
    public async Task StreamLogsAsync_Follow_StreamsLiveAppendsAndExitsCleanlyOnCancel()
    {
        string logPath = Path.Combine(_tempDir, "sing-box.log");
        await File.WriteAllTextAsync(
            logPath,
            "initial-1\ninitial-2\ninitial-3\n",
            TestContext.Current.CancellationToken
        );

        using SynchronizedStringWriter output = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        Task<int> streamTask = WindowsLogReader.StreamLogsAsync(
            logPath,
            follow: true,
            lines: 1,
            output,
            pollInterval: TimeSpan.FromMilliseconds(20),
            ct: cts.Token
        );

        await WaitForOutputAsync(output, text => text.Contains("initial-3\n", StringComparison.Ordinal));
        Assert.DoesNotContain("initial-2", output.Snapshot());

        await using (
            FileStream appender = new(
                logPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete
            )
        )
        {
            byte[] append1 = Encoding.UTF8.GetBytes("appended-4\n");
            await appender.WriteAsync(append1, TestContext.Current.CancellationToken);
            await appender.FlushAsync(TestContext.Current.CancellationToken);

            await WaitForOutputAsync(output, text => text.Contains("appended-4\n", StringComparison.Ordinal));

            byte[] append2 = Encoding.UTF8.GetBytes("appended-5\n");
            await appender.WriteAsync(append2, TestContext.Current.CancellationToken);
            await appender.FlushAsync(TestContext.Current.CancellationToken);
        }

        await WaitForOutputAsync(output, text => text.Contains("appended-5\n", StringComparison.Ordinal));

        await cts.CancelAsync();
        int exitCode = await streamTask;

        Assert.Equal(0, exitCode);
        Assert.Equal("initial-3\nappended-4\nappended-5\n", output.Snapshot());
    }

    [Fact]
    public async Task StreamLogsAsync_Follow_DetectsMoveRotationAndStreamsNewFile()
    {
        string logPath = Path.Combine(_tempDir, "sing-box.log");
        string backupPath = Path.Combine(_tempDir, "sing-box.log.1");
        await File.WriteAllTextAsync(
            logPath,
            "before-rotation-line-1\nbefore-rotation-line-2\n",
            TestContext.Current.CancellationToken
        );

        using SynchronizedStringWriter output = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        Task<int> streamTask = WindowsLogReader.StreamLogsAsync(
            logPath,
            follow: true,
            lines: 10,
            output,
            pollInterval: TimeSpan.FromMilliseconds(20),
            ct: cts.Token
        );

        await WaitForOutputAsync(
            output,
            text => text.Contains("before-rotation-line-2\n", StringComparison.Ordinal)
        );

        // Simulate LogRotator.rotateLocked: move sing-box.log -> sing-box.log.1 and create a new sing-box.log.
        File.Move(logPath, backupPath, overwrite: true);
        await File.WriteAllTextAsync(
            logPath,
            "after-rotation-1\n",
            TestContext.Current.CancellationToken
        );

        await WaitForOutputAsync(
            output,
            text => text.Contains("after-rotation-1\n", StringComparison.Ordinal)
        );

        // Second rotation where the new file is LARGER than the previous file (tests identity/size mismatch detection).
        File.Move(logPath, backupPath, overwrite: true);
        await File.WriteAllTextAsync(
            logPath,
            "after-second-rotation-with-longer-payload-than-previous-file\n",
            TestContext.Current.CancellationToken
        );

        await WaitForOutputAsync(
            output,
            text => text.Contains("after-second-rotation-with-longer-payload-than-previous-file\n", StringComparison.Ordinal)
        );

        await cts.CancelAsync();
        int exitCode = await streamTask;

        Assert.Equal(0, exitCode);
        string captured = output.Snapshot();
        Assert.Contains("before-rotation-line-1\n", captured);
        Assert.Contains("before-rotation-line-2\n", captured);
        Assert.Contains("after-rotation-1\n", captured);
        Assert.Contains("after-second-rotation-with-longer-payload-than-previous-file\n", captured);
    }

    [Fact]
    public async Task StreamLogsAsync_Follow_WaitsForMissingFileToAppear()
    {
        string logPath = Path.Combine(_tempDir, "delayed.log");
        using SynchronizedStringWriter output = new();
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );

        Task<int> streamTask = WindowsLogReader.StreamLogsAsync(
            logPath,
            follow: true,
            lines: 10,
            output,
            pollInterval: TimeSpan.FromMilliseconds(20),
            ct: cts.Token
        );

        await Task.Delay(50, TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(
            logPath,
            "hello-after-create\n",
            TestContext.Current.CancellationToken
        );

        await WaitForOutputAsync(
            output,
            text => text.Contains("hello-after-create\n", StringComparison.Ordinal)
        );

        await cts.CancelAsync();
        int exitCode = await streamTask;

        Assert.Equal(0, exitCode);
        Assert.Equal("hello-after-create\n", output.Snapshot());
    }

    private static async Task WaitForOutputAsync(
        SynchronizedStringWriter writer,
        Func<string, bool> predicate
    )
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate(writer.Snapshot()))
            {
                return;
            }

            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        Assert.Fail($"Timed out waiting for expected output. Current output:\n{writer.Snapshot()}");
    }

    private sealed class SynchronizedStringWriter : TextWriter
    {
        private readonly Lock _gate = new();
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_gate)
            {
                _buffer.Append(value);
            }
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_gate)
            {
                _buffer.Append(buffer, index, count);
            }
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            lock (_gate)
            {
                _buffer.Append(buffer);
            }
        }

        public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _buffer.Append(buffer.Span);
            }

            return Task.CompletedTask;
        }

        public string Snapshot()
        {
            lock (_gate)
            {
                return _buffer.ToString();
            }
        }
    }
}
