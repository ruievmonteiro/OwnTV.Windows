using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Application.Vod;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 11B.6E-B gate tests: disabled mode is a strict no-op (no files, no waiting);
/// enabled mode publishes reach atomically, waits asynchronously for the matching release
/// file (ignoring load-token cancellation), records staleness flags and fails loudly on
/// timeout. Uses per-test temp directories; gate file names are derived from the operation id.
/// </summary>
public sealed class HomeLoadTestGateTests
{
    private static string NewGateDir() =>
        Path.Combine(Path.GetTempPath(), "owntv-gate-tests", Guid.NewGuid().ToString("N"));

    private static List<JsonDocument> ReadEvents(string gateDir)
    {
        var path = Path.Combine(gateDir, "events.jsonl");
        if (!File.Exists(path))
        {
            return [];
        }

        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line))
            .ToList();
    }

    private static async Task WaitForFileAsync(string path, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!File.Exists(path))
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"File never appeared: {path}");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Disabled_RecordStartedAndWait_AreStrictNoOp()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(1, 1, false);
        using var cts = new CancellationTokenSource();

        await HomeLoadTestGate.RecordStartedAsync(gateDirectory: null, 7, ctx, cts.Token);
        await HomeLoadTestGate.WaitBeforeReturnAsync(
            gateDirectory: null, 7, ctx, () => true, cts.Token, TimeSpan.FromSeconds(5));

        Assert.False(Directory.Exists(dir), "Disabled gate must not create any directory/files.");
    }

    [Fact]
    public async Task Enabled_WaitsForRelease_RecordsReachedReleasedReturned()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(1, 3, false);
        using var cts = new CancellationTokenSource();
        var opId = HomeLoadTestGate.BuildOperationId(Environment.ProcessId, 11, ctx);

        await HomeLoadTestGate.RecordStartedAsync(dir, 11, ctx, cts.Token);
        var waitTask = HomeLoadTestGate.WaitBeforeReturnAsync(
            dir, 11, ctx, () => true, cts.Token, TimeSpan.FromSeconds(30));

        await WaitForFileAsync(Path.Combine(dir, HomeLoadTestGate.ReachFileName(opId)));
        Assert.False(waitTask.IsCompleted);
        File.WriteAllText(Path.Combine(dir, HomeLoadTestGate.ReleaseFileName(opId)), "go\n");

        await waitTask;

        var events = ReadEvents(dir);
        Assert.Equal(
            ["started", "reached", "released", "returned"],
            events.Select(e => e.RootElement.GetProperty("event").GetString()));
        var released = events[2].RootElement;
        Assert.Equal(opId, released.GetProperty("operationId").GetString());
        Assert.Equal(11, released.GetProperty("generation").GetInt32());
        Assert.Equal(1, released.GetProperty("profileId").GetInt64());
        Assert.Equal(3, released.GetProperty("profileVersion").GetInt64());
        Assert.True(released.GetProperty("isCurrentAtRelease").GetBoolean());
        Assert.False(released.GetProperty("tokenCancelledAtRelease").GetBoolean());
    }

    [Fact]
    public async Task Enabled_StaleOperation_StaysPendingAfterCancellationAndRecordsFlags()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(1, 1, false);
        using var cts = new CancellationTokenSource();
        var opId = HomeLoadTestGate.BuildOperationId(Environment.ProcessId, 21, ctx);
        var current = true;

        await HomeLoadTestGate.RecordStartedAsync(dir, 21, ctx, cts.Token);
        var waitTask = HomeLoadTestGate.WaitBeforeReturnAsync(
            dir, 21, ctx, () => current, cts.Token, TimeSpan.FromSeconds(30));

        await WaitForFileAsync(Path.Combine(dir, HomeLoadTestGate.ReachFileName(opId)));
        cts.Cancel();
        current = false;
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(waitTask.IsCompleted, "Gate must stay pending despite load-token cancellation.");

        File.WriteAllText(Path.Combine(dir, HomeLoadTestGate.ReleaseFileName(opId)), "go\n");
        await waitTask;

        var released = ReadEvents(dir).Single(e => e.RootElement.GetProperty("event").GetString() == "released").RootElement;
        Assert.True(released.GetProperty("tokenCancelledAtRelease").GetBoolean());
        Assert.False(released.GetProperty("isCurrentAtRelease").GetBoolean());
    }

    [Fact]
    public async Task Enabled_Timeout_RecordsTimeoutAndThrows()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(2, 5, true);
        using var cts = new CancellationTokenSource();

        await HomeLoadTestGate.RecordStartedAsync(dir, 31, ctx, cts.Token);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            HomeLoadTestGate.WaitBeforeReturnAsync(dir, 31, ctx, () => true, cts.Token, TimeSpan.FromMilliseconds(400)));

        var events = ReadEvents(dir);
        Assert.Contains(events, e => e.RootElement.GetProperty("event").GetString() == "timeout");
        Assert.DoesNotContain(events, e => e.RootElement.GetProperty("event").GetString() == "returned");
    }

    [Fact]
    public void BuildOperationId_ContainsPidGenerationProfileAndVersion()
    {
        var opId = HomeLoadTestGate.BuildOperationId(4242, 9, new ProfileContext(2, 17, true));
        Assert.Equal("pid4242-g9-p2-v17", opId);
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData(" 1 ", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    [InlineData("yes", false)]
    public void IsShutdownModeEnabled_OnlyExactOneEnables(string? value, bool expected)
    {
        Assert.Equal(expected, HomeLoadTestGate.IsShutdownModeEnabled(value));
    }

    [Fact]
    public async Task ShutdownMode_CancellationWhilePending_RecordsCancelledReleasedReturnedWithoutReleaseFile()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(1, 3, false);
        using var cts = new CancellationTokenSource();
        var opId = HomeLoadTestGate.BuildOperationId(Environment.ProcessId, 41, ctx);

        await HomeLoadTestGate.RecordStartedAsync(dir, 41, ctx, cts.Token);
        var waitTask = HomeLoadTestGate.WaitBeforeReturnAsync(
            dir, 41, ctx, () => true, cts.Token, TimeSpan.FromSeconds(30), shutdownMode: true);

        await WaitForFileAsync(Path.Combine(dir, HomeLoadTestGate.ReachFileName(opId)));
        Assert.False(waitTask.IsCompleted, "Shutdown-mode wait must stay pending before cancellation.");

        cts.Cancel();
        await waitTask.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // No release file was ever published; cancellation alone released the wait.
        Assert.False(File.Exists(Path.Combine(dir, HomeLoadTestGate.ReleaseFileName(opId))));

        var events = ReadEvents(dir);
        Assert.Equal(
            ["started", "reached", "cancelled", "released", "returned"],
            events.Select(e => e.RootElement.GetProperty("event").GetString()));
        var cancelled = events[2].RootElement;
        Assert.Equal(opId, cancelled.GetProperty("operationId").GetString());
        Assert.True(cancelled.GetProperty("tokenCancelledAtCancellation").GetBoolean());
        Assert.True(cancelled.GetProperty("shutdownMode").GetBoolean());
        var released = events[3].RootElement;
        Assert.True(released.GetProperty("tokenCancelledAtRelease").GetBoolean());
    }

    [Fact]
    public async Task ShutdownMode_CancellationBeforeWait_RecordsCancelledImmediately()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(1, 1, false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await HomeLoadTestGate.RecordStartedAsync(dir, 43, ctx, cts.Token);
        await HomeLoadTestGate.WaitBeforeReturnAsync(
            dir, 43, ctx, () => false, cts.Token, TimeSpan.FromSeconds(30), shutdownMode: true)
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var events = ReadEvents(dir);
        Assert.Equal(
            ["started", "reached", "cancelled", "released", "returned"],
            events.Select(e => e.RootElement.GetProperty("event").GetString()));
        Assert.True(events[1].RootElement.GetProperty("tokenCancelledAtReach").GetBoolean());
    }

    [Fact]
    public async Task ShutdownMode_Timeout_RecordsTimeoutAndThrowsWithoutReturnedOrCancelled()
    {
        var dir = NewGateDir();
        var ctx = new ProfileContext(2, 5, true);
        using var cts = new CancellationTokenSource();

        await HomeLoadTestGate.RecordStartedAsync(dir, 47, ctx, cts.Token);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            HomeLoadTestGate.WaitBeforeReturnAsync(
                dir, 47, ctx, () => true, cts.Token, TimeSpan.FromMilliseconds(400), shutdownMode: true));

        var events = ReadEvents(dir);
        Assert.Contains(events, e => e.RootElement.GetProperty("event").GetString() == "timeout");
        Assert.DoesNotContain(events, e => e.RootElement.GetProperty("event").GetString() == "returned");
        Assert.DoesNotContain(events, e => e.RootElement.GetProperty("event").GetString() == "cancelled");
    }

    [Fact]
    public void ResolveGateDirectory_RelativePath_FailsExplicitly()
    {
        var original = Environment.GetEnvironmentVariable(HomeLoadTestGate.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(HomeLoadTestGate.EnvironmentVariableName, "relative-gate-dir");
            Assert.Throws<InvalidOperationException>(() => HomeLoadTestGate.ResolveGateDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable(HomeLoadTestGate.EnvironmentVariableName, original);
        }
    }
}
