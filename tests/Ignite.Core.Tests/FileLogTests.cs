using Ignite.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Ignite.Core.Tests;

public sealed class FileLogTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("ignite-log-").FullName;

    private string LogPath => Path.Combine(_directory, "ignite.log");

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void WritesLinesWithLevelAndShortCategory()
    {
        using (var log = new FileLog(LogPath))
        {
            log.CreateLogger("Ignite.Core.Internet.InternetConnector").Log(LogLevel.Information, "Opening a path");
            log.CreateLogger("Program").Log(LogLevel.Warning, new InvalidOperationException("boom"), "Failed");
        }

        var text = File.ReadAllText(LogPath);
        Assert.Contains(" INF InternetConnector: Opening a path", text, StringComparison.Ordinal);
        Assert.Contains(" WRN Program: Failed", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: boom", text, StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsThePreviousRunsLog()
    {
        File.WriteAllText(LogPath, "last run\n");
        using var log = new FileLog(LogPath);
        log.CreateLogger("Program").Log(LogLevel.Information, "this run");

        Assert.Equal("last run\n", File.ReadAllText(FileLog.PreviousPath(LogPath)));
        Assert.Contains("this run", log.ReadTail(1000), StringComparison.Ordinal);
        Assert.DoesNotContain("last run", log.ReadTail(1000), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadTailReturnsTheEnd()
    {
        using var log = new FileLog(LogPath);
        var logger = log.CreateLogger("Program");
        logger.Log(LogLevel.Information, "first");
        logger.Log(LogLevel.Information, "second");

        var tail = log.ReadTail(10);
        Assert.Equal(10, tail.Length);
        Assert.EndsWith("second" + Environment.NewLine, tail, StringComparison.Ordinal);
    }

    [Fact]
    public void SkipsTraceMessages()
    {
        using var log = new FileLog(LogPath);
        log.CreateLogger("Program").Log(LogLevel.Trace, "noise");
        Assert.DoesNotContain("noise", log.ReadTail(1000), StringComparison.Ordinal);
    }

    [Fact]
    public void RunsWithoutAFileWhenTheLogCannotBeOpened()
    {
        // Unix permits renaming an open file, so an exclusive handle cannot prevent rotation.
        Directory.CreateDirectory(LogPath);
        using var log = new FileLog(LogPath);
        log.CreateLogger("Program").Log(LogLevel.Error, "lost");
        Assert.Equal("", log.ReadTail(1000));
    }
}
