using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 11B.7E gate tests: disabled mode is a strict no-op returning the original
/// repository; enabled mode awaits the real inner SetCurrentAsync first (persistence),
/// records switch-started/persistence-committed/barrier-reached, holds the return until
/// the harness publishes the release file, then records barrier-released. All ordering
/// is forced through the gate files/events and TaskCompletionSource-free polling of
/// observable files with bounded timeouts; no Thread.Sleep, no arbitrary delay as proof.
/// </summary>
public sealed class ProfileSwitchTestGateTests
{
    private static string NewGateDir() =>
        Path.Combine(Path.GetTempPath(), "owntv-profile-switch-gate-tests", Guid.NewGuid().ToString("N"));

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

    private static List<string> EventNames(string gateDir) =>
        ReadEvents(gateDir).Select(e => e.RootElement.GetProperty("event").GetString()!).ToList();

    private static async Task<string> WaitForOperationIdAsync(string gateDir, string eventName, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            foreach (var e in ReadEvents(gateDir))
            {
                if (e.RootElement.GetProperty("event").GetString() == eventName)
                {
                    return e.RootElement.GetProperty("operationId").GetString()!;
                }
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"Event '{eventName}' never appeared in {gateDir}.");
    }

    private static async Task WaitForEventCountAsync(string gateDir, string eventName, int count, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (ReadEvents(gateDir).Count(e => e.RootElement.GetProperty("event").GetString() == eventName) >= count)
            {
                return;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"Event '{eventName}' x{count} never appeared in {gateDir}.");
    }

    private static void Release(string gateDir, string operationId) =>
        File.WriteAllText(Path.Combine(gateDir, ProfileSwitchTestGate.ReleaseFileName(operationId)), "go\n");

    private sealed class FakeProfileRepository : IProfileRepository
    {
        private readonly object _lock = new();
        public List<string> Calls { get; } = [];
        public long LastSetCurrentId { get; private set; }
        public CancellationToken LastSetCurrentToken { get; private set; }
        public int SetCurrentCount { get; private set; }
        public Exception? SetCurrentException { get; set; }

        private void Record(string call)
        {
            lock (_lock) { Calls.Add(call); }
        }

        public Task<Profile?> CurrentAsync(CancellationToken ct)
        {
            Record($"current:{ct.CanBeCanceled}");
            return Task.FromResult<Profile?>(new Profile(1, "Alfa", false, null));
        }

        public Task<Profile> GetAsync(long id, CancellationToken ct)
        {
            Record($"get:{id}");
            return Task.FromResult(new Profile(id, id == 1 ? "Alfa" : "Beta", false, null));
        }

        public Task<IReadOnlyList<Profile>> ListAsync(CancellationToken ct)
        {
            Record("list");
            return Task.FromResult<IReadOnlyList<Profile>>(
                [new Profile(1, "Alfa", false, null), new Profile(2, "Beta", false, null)]);
        }

        public Task<Profile> CreateAsync(string name, bool isKids, string? pinHash, CancellationToken ct)
        {
            Record($"create:{name}:{isKids}:{pinHash}");
            return Task.FromResult(new Profile(3, name, isKids, pinHash));
        }

        public Task UpdateAsync(long id, string name, bool isKids, string? pinHash, CancellationToken ct)
        {
            Record($"update:{id}:{name}:{isKids}:{pinHash}");
            return Task.CompletedTask;
        }

        public Task SetCurrentAsync(long id, CancellationToken ct)
        {
            lock (_lock)
            {
                Calls.Add($"setcurrent:{id}");
                SetCurrentCount++;
                LastSetCurrentId = id;
                LastSetCurrentToken = ct;
            }

            return SetCurrentException is not null
                ? Task.FromException(SetCurrentException)
                : Task.CompletedTask;
        }

        public Task DeleteAsync(long id, CancellationToken ct)
        {
            Record($"delete:{id}");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Disabled_WithoutDirectory_ReturnsOriginalInstance()
    {
        var fake = new FakeProfileRepository();
        Assert.Same(fake, ProfileSwitchTestGate.WrapRepository(fake, gateDirectory: null, point: "post-persist"));
    }

    [Fact]
    public void Disabled_UnsupportedPoint_ReturnsOriginalInstance()
    {
        var fake = new FakeProfileRepository();
        var dir = NewGateDir();
        Assert.Same(fake, ProfileSwitchTestGate.WrapRepository(fake, dir, "handler"));
        Assert.Same(fake, ProfileSwitchTestGate.WrapRepository(fake, dir, "bogus-point"));
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Disabled_CreatesNoFiles_AndPassesThrough()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, gateDirectory: null, point: "post-persist");
        using var cts = new CancellationTokenSource();

        await wrapped.SetCurrentAsync(2, cts.Token);

        Assert.Equal(2, fake.LastSetCurrentId);
        Assert.False(Directory.Exists(dir), "Disabled gate must not create any directory/files.");
    }

    [Fact]
    public async Task Enabled_OtherMethods_PassThroughUnchanged()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var current = await wrapped.CurrentAsync(cts.Token);
        var got = await wrapped.GetAsync(2, cts.Token);
        var list = await wrapped.ListAsync(cts.Token);
        var created = await wrapped.CreateAsync("Gamma", true, "hash", cts.Token);
        await wrapped.UpdateAsync(2, "Beta2", false, "h2", cts.Token);
        await wrapped.DeleteAsync(2, cts.Token);

        Assert.Equal(1, current?.Id);
        Assert.Equal("Beta", got.Name);
        Assert.Equal(2, list.Count);
        Assert.Equal(("Gamma", true, "hash"), (created.Name, created.IsKids, created.PinHash));
        Assert.Contains("update:2:Beta2:False:h2", fake.Calls);
        Assert.Contains("delete:2", fake.Calls);
        Assert.False(Directory.Exists(dir), "Pass-through methods must not create gate evidence.");
    }

    [Fact]
    public async Task Enabled_PersistenceCompletesBeforeBarrier_AndHoldsUntilRelease()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromSeconds(30));
        using var cts = new CancellationTokenSource();

        var pending = wrapped.SetCurrentAsync(2, cts.Token);
        var operationId = await WaitForOperationIdAsync(dir, "barrier-reached");

        // Inner persistence already ran (exactly once, original id/token) before the barrier.
        Assert.Equal(1, fake.SetCurrentCount);
        Assert.Equal(2, fake.LastSetCurrentId);
        Assert.Equal(cts.Token, fake.LastSetCurrentToken);
        Assert.False(pending.IsCompleted, "SetCurrentAsync must stay pending at the post-commit barrier.");

        var namesNow = EventNames(dir);
        Assert.Equal(["switch-started", "persistence-committed", "barrier-reached"], namesNow);
        Assert.True(File.Exists(Path.Combine(dir, ProfileSwitchTestGate.ReachFileName(operationId))));

        Release(dir, operationId);
        await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(
            ["switch-started", "persistence-committed", "barrier-reached", "barrier-released"],
            EventNames(dir));
        var committed = ReadEvents(dir)[1].RootElement;
        Assert.Equal(operationId, committed.GetProperty("operationId").GetString());
        Assert.Equal(2, committed.GetProperty("targetProfileId").GetInt64());
        Assert.Equal("post-persist-pre-changed", committed.GetProperty("phase").GetString());
        Assert.True(committed.GetProperty("committed").GetBoolean());
    }

    [Fact]
    public async Task Enabled_InnerFailure_PropagatesWithoutPersistenceCommitted()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository { SetCurrentException = new InvalidOperationException("inner boom") };
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromSeconds(30));

        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapped.SetCurrentAsync(2, CancellationToken.None));

        Assert.Equal(["switch-started"], EventNames(dir));
    }

    [Fact]
    public async Task Enabled_Timeout_RecordsTimeout_WithoutFabricatedCompletion()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromMilliseconds(400));

        await Assert.ThrowsAsync<TimeoutException>(() => wrapped.SetCurrentAsync(2, CancellationToken.None));

        var names = EventNames(dir);
        Assert.Equal(["switch-started", "persistence-committed", "barrier-reached", "timeout"], names);
        Assert.DoesNotContain("barrier-released", names);
    }

    [Fact]
    public async Task Enabled_DistinctOperations_HaveDistinctOperationIds()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromSeconds(30));

        for (var i = 0; i < 2; i++)
        {
            var pending = wrapped.SetCurrentAsync(2, CancellationToken.None);
            var operationId = await WaitForOperationIdAsync(dir, "barrier-reached");
            // Release the newest operation each round.
            var reached = ReadEvents(dir)
                .Where(e => e.RootElement.GetProperty("event").GetString() == "barrier-reached")
                .Select(e => e.RootElement.GetProperty("operationId").GetString()!)
                .Distinct()
                .ToList();
            Release(dir, reached[^1]);
            await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            _ = operationId;
        }

        var ids = ReadEvents(dir)
            .Where(e => e.RootElement.GetProperty("event").GetString() == "persistence-committed")
            .Select(e => e.RootElement.GetProperty("operationId").GetString()!)
            .ToList();
        Assert.Equal(2, ids.Count);
        Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Enabled_ConcurrentOperations_EventsRemainValidAndCorrelated()
    {
        var dir = NewGateDir();
        var fake = new FakeProfileRepository();
        var wrapped = ProfileSwitchTestGate.WrapRepository(fake, dir, "post-persist", TimeSpan.FromSeconds(30));

        var pending = Enumerable.Range(0, 8)
            .Select(_ => wrapped.SetCurrentAsync(2, CancellationToken.None))
            .ToArray();

        await WaitForEventCountAsync(dir, "barrier-reached", 8);

        var opIds = ReadEvents(dir)
            .Where(e => e.RootElement.GetProperty("event").GetString() == "barrier-reached")
            .Select(e => e.RootElement.GetProperty("operationId").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(8, opIds.Count);
        foreach (var opId in opIds)
        {
            Release(dir, opId);
        }

        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

        // Every JSONL line parses (ReadEvents throws on malformed lines) and each
        // operation produced exactly one committed + one released event.
        var events = ReadEvents(dir);
        Assert.Equal(8 * 4, events.Count);
        foreach (var opId in opIds)
        {
            var mine = events.Where(e => e.RootElement.GetProperty("operationId").GetString() == opId).ToList();
            Assert.Equal(
                ["switch-started", "persistence-committed", "barrier-reached", "barrier-released"],
                mine.Select(e => e.RootElement.GetProperty("event").GetString()));
        }
    }

    [Fact]
    public void InvalidConfiguration_RelativeDirectory_FailsExplicitly()
    {
        var fake = new FakeProfileRepository();
        Assert.Throws<InvalidOperationException>(() =>
            ProfileSwitchTestGate.WrapRepository(fake, "relative-gate-dir", "post-persist"));
    }

    [Fact]
    public void ResolveGateDirectory_RelativePath_FailsExplicitly()
    {
        var original = Environment.GetEnvironmentVariable(ProfileSwitchTestGate.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(ProfileSwitchTestGate.EnvironmentVariableName, "relative-gate-dir");
            Assert.Throws<InvalidOperationException>(() => ProfileSwitchTestGate.ResolveGateDirectory());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ProfileSwitchTestGate.EnvironmentVariableName, original);
        }
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("post-persist", true)]
    [InlineData(" post-persist ", true)]
    [InlineData("handler", false)]
    [InlineData("bogus", false)]
    public void IsSupportedPoint_OnlyPostPersist(string? value, bool expected) =>
        Assert.Equal(expected, ProfileSwitchTestGate.IsSupportedPoint(value));

    [Fact]
    public void BuildOperationId_ContainsPidSequenceAndTarget()
    {
        Assert.Equal("pid4242-switch7-p2", ProfileSwitchTestGate.BuildOperationId(4242, 7, 2));
    }
}
