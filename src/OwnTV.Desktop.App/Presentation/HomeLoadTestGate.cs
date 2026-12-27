using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using OwnTV.Application.Vod;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Step 11B.6E-B opt-in test gate for deterministic PROFILE-05 validation on the real
/// MainWindow. Strictly disabled unless <see cref="EnvironmentVariableName"/> is set to a
/// valid absolute directory in the app process (the harness sets it only on the profile-05
/// child process). When disabled every entry point is a no-op: no file I/O, no waiting, no
/// behavior change. The gate never alters coordinator acceptance, navigation, schema or
/// profile-switching behavior; it only holds the return of one Home load until the harness
/// publishes the matching release file, recording generation/context staleness evidence.
/// </summary>
internal static class HomeLoadTestGate
{
    internal const string EnvironmentVariableName = "OWNTV_HOME_LOAD_GATE_DIR";

    /// <summary>
    /// Step 11B.7C opt-in shutdown mode. Active only when this variable is exactly "1"
    /// AND the normal gate directory is configured. In shutdown mode the gate wait is
    /// released by observing cancellation of the load token (recorded from a
    /// CancellationToken.Register callback, independent of any Dispatcher continuation)
    /// instead of ignoring cancellation as PROFILE-05 mode does.
    /// </summary>
    internal const string ShutdownEnvironmentVariableName = "OWNTV_HOME_LOAD_GATE_SHUTDOWN";

    /// <summary>Per-operation bound; expiry records <c>timeout</c> and throws (fail loud).</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(90);

    private static readonly ConcurrentDictionary<string, byte> ActiveOperations = new(StringComparer.Ordinal);
    private static readonly object EventsLock = new();

    /// <summary>
    /// Resolves the gate directory from the environment. Absent/empty = disabled (null).
    /// Present but not a fully-qualified absolute path = explicit configuration error.
    /// </summary>
    internal static string? ResolveGateDirectory()
    {
        var value = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(value))
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariableName} must be a fully-qualified absolute directory path, got '{value}'.");
        }

        return Path.GetFullPath(value);
    }

    internal static bool ResolveShutdownMode() =>
        IsShutdownModeEnabled(Environment.GetEnvironmentVariable(ShutdownEnvironmentVariableName));

    internal static bool IsShutdownModeEnabled(string? value) =>
        string.Equals(value?.Trim(), "1", StringComparison.Ordinal);

    internal static string BuildOperationId(int processId, int generation, ProfileContext context) =>
        $"pid{processId}-g{generation}-p{context.ProfileId}-v{context.Version}";

    internal static string ReachFileName(string operationId) => $"reach-{operationId}.json";

    internal static string ReleaseFileName(string operationId) => $"release-{operationId}.go";

    internal static Task RecordStartedAsync(int generation, ProfileContext context, CancellationToken ct) =>
        RecordStartedAsync(ResolveGateDirectory(), generation, context, ct);

    internal static Task RecordStartedAsync(string? gateDirectory, int generation, ProfileContext context, CancellationToken ct)
    {
        if (gateDirectory is null)
        {
            return Task.CompletedTask;
        }

        var operationId = BuildOperationId(Environment.ProcessId, generation, context);
        ClaimOperation(operationId);
        try
        {
            AppendEvent(gateDirectory, Event("started", operationId, generation, context));
        }
        catch
        {
            ActiveOperations.TryRemove(operationId, out _);
            throw;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Records <c>reached</c> (atomic reach file + event), asynchronously waits for the
    /// matching release file — ignoring <paramref name="ct"/> cancellation by design so a
    /// stale load stays pending until released — then records <c>released</c> and
    /// <c>returned</c> immediately before the caller returns its result. On timeout it
    /// records <c>timeout</c> and throws <see cref="TimeoutException"/>.
    /// </summary>
    internal static Task WaitBeforeReturnAsync(
        int generation, ProfileContext context, Func<bool> isCurrent, CancellationToken ct) =>
        WaitBeforeReturnAsync(
            ResolveGateDirectory(), generation, context, isCurrent, ct, DefaultTimeout, ResolveShutdownMode());

    internal static async Task WaitBeforeReturnAsync(
        string? gateDirectory, int generation, ProfileContext context, Func<bool> isCurrent,
        CancellationToken ct, TimeSpan timeout, bool shutdownMode = false)
    {
        if (gateDirectory is null)
        {
            return; // Disabled: strict no-op.
        }

        ArgumentNullException.ThrowIfNull(isCurrent);
        var operationId = BuildOperationId(Environment.ProcessId, generation, context);
        try
        {
            var isCurrentAtReach = isCurrent();
            PublishReach(gateDirectory, operationId);
            AppendEvent(gateDirectory, Event("reached", operationId, generation, context, new Dictionary<string, object?>
            {
                ["isCurrentAtReach"] = isCurrentAtReach,
                ["tokenCancelledAtReach"] = ct.IsCancellationRequested,
            }));

            var releasePath = Path.Combine(gateDirectory, ReleaseFileName(operationId));
            if (shutdownMode)
            {
                await WaitForReleaseOrCancellationAsync(
                    gateDirectory, operationId, generation, context, isCurrent, ct, timeout, releasePath)
                    .ConfigureAwait(true);
            }
            else
            {
                var deadline = DateTime.UtcNow + timeout;
                while (!File.Exists(releasePath))
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        AppendEvent(gateDirectory, Event("timeout", operationId, generation, context, new Dictionary<string, object?>
                        {
                            ["detail"] = $"gate release not published within {timeout.TotalSeconds:F0}s",
                            ["tokenCancelledAtTimeout"] = ct.IsCancellationRequested,
                            ["isCurrentAtTimeout"] = isCurrent(),
                        }));
                        throw new TimeoutException(
                            $"HomeLoadTestGate timed out after {timeout.TotalSeconds:F0}s waiting for '{releasePath}'.");
                    }

                    await Task.Delay(25, CancellationToken.None).ConfigureAwait(true);
                }
            }

            AppendEvent(gateDirectory, Event("released", operationId, generation, context, new Dictionary<string, object?>
            {
                ["isCurrentAtRelease"] = isCurrent(),
                ["tokenCancelledAtRelease"] = ct.IsCancellationRequested,
            }));
            AppendEvent(gateDirectory, Event("returned", operationId, generation, context, new Dictionary<string, object?>
            {
                ["isCurrentAtRelease"] = isCurrent(),
                ["tokenCancelledAtRelease"] = ct.IsCancellationRequested,
            }));
        }
        finally
        {
            ActiveOperations.TryRemove(operationId, out _);
        }
    }

    /// <summary>
    /// Shutdown-mode wait (Step 11B.7C): polls the release file like PROFILE-05 mode, but
    /// also completes deterministically when cancellation of <paramref name="ct"/> is
    /// observed. Observation happens in a <see cref="CancellationToken.Register"/> callback
    /// on whatever thread calls Cancel() (during shutdown that is the UI thread inside
    /// OnClosed, before any Dispatcher continuation could run), never on a Dispatcher
    /// continuation. The callback only appends the <c>cancelled</c> event (bounded, single
    /// small file append under the events lock) and signals a TCS; every instrumentation
    /// failure is contained so it can never throw into the shutdown path. If the token is
    /// already cancelled when registration begins, Register invokes the callback
    /// synchronously, which the initial IsCancellationRequested check also covers. The wait
    /// loop itself continues with ConfigureAwait(false) so noticing the cancellation does
    /// not depend on the Dispatcher still pumping. <c>released</c>/<c>returned</c> are
    /// recorded by the caller only when this wait actually finishes here; process exit
    /// alone never fabricates them.
    /// </summary>
    private static async Task WaitForReleaseOrCancellationAsync(
        string gateDirectory, string operationId, int generation, ProfileContext context,
        Func<bool> isCurrent, CancellationToken ct, TimeSpan timeout, string releasePath)
    {
        var cancelledSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationRecorded = 0;
        using var registration = ct.Register(() =>
        {
            try
            {
                if (Interlocked.Exchange(ref cancellationRecorded, 1) == 0)
                {
                    bool? currentAtCancellation = null;
                    try
                    {
                        currentAtCancellation = isCurrent();
                    }
                    catch
                    {
                        // Best-effort evidence only; never let instrumentation throw.
                    }

                    AppendEvent(gateDirectory, Event("cancelled", operationId, generation, context, new Dictionary<string, object?>
                    {
                        ["tokenCancelledAtCancellation"] = true,
                        ["isCurrentAtCancellation"] = currentAtCancellation,
                        ["shutdownMode"] = true,
                    }));
                }
            }
            catch
            {
                // Instrumentation must never introduce failures during shutdown.
            }

            cancelledSignal.TrySetResult();
        });

        var deadline = DateTime.UtcNow + timeout;
        while (!File.Exists(releasePath) && !cancelledSignal.Task.IsCompleted)
        {
            if (DateTime.UtcNow >= deadline)
            {
                AppendEvent(gateDirectory, Event("timeout", operationId, generation, context, new Dictionary<string, object?>
                {
                    ["detail"] = $"gate release not published within {timeout.TotalSeconds:F0}s",
                    ["tokenCancelledAtTimeout"] = ct.IsCancellationRequested,
                    ["isCurrentAtTimeout"] = isCurrent(),
                    ["shutdownMode"] = true,
                }));
                throw new TimeoutException(
                    $"HomeLoadTestGate timed out after {timeout.TotalSeconds:F0}s waiting for '{releasePath}'.");
            }

            await Task.WhenAny(cancelledSignal.Task, Task.Delay(25, CancellationToken.None)).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Records <c>cleanup-completed</c> for the fire-and-forget home-load cleanup when, and
    /// only when, shutdown mode is enabled. Never throws. No-op otherwise.
    /// </summary>
    internal static void RecordCleanupCompleted(TaskStatus? loadTaskStatus)
    {
        try
        {
            var gateDirectory = ResolveGateDirectory();
            if (gateDirectory is null || !ResolveShutdownMode())
            {
                return;
            }

            AppendEvent(gateDirectory, new Dictionary<string, object?>
            {
                ["event"] = "cleanup-completed",
                ["pid"] = Environment.ProcessId,
                ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
                ["taskStatus"] = loadTaskStatus?.ToString() ?? "no-task",
                ["shutdownMode"] = true,
            });
        }
        catch
        {
            // Instrumentation must never introduce failures during shutdown.
        }
    }

    /// <summary>Releases a started operation whose load faulted before reaching the gate.</summary>
    internal static void AbandonOperation(int generation, ProfileContext context) =>
        ActiveOperations.TryRemove(BuildOperationId(Environment.ProcessId, generation, context), out _);

    private static void ClaimOperation(string operationId)
    {
        if (!ActiveOperations.TryAdd(operationId, 0))
        {
            throw new InvalidOperationException($"Duplicate Home load test-gate operation '{operationId}'.");
        }
    }

    private static void PublishReach(string gateDirectory, string operationId)
    {
        Directory.CreateDirectory(gateDirectory);
        var reachPath = Path.Combine(gateDirectory, ReachFileName(operationId));
        var tmpPath = reachPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["operationId"] = operationId,
            ["pid"] = Environment.ProcessId,
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
        });
        File.WriteAllText(tmpPath, payload + "\n", Encoding.UTF8);
        try
        {
            File.Move(tmpPath, reachPath);
        }
        catch (IOException) when (File.Exists(reachPath))
        {
            throw new InvalidOperationException($"Duplicate gate reach publication for '{operationId}'.");
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                File.Delete(tmpPath);
            }
        }
    }

    private static Dictionary<string, object?> Event(
        string eventName, string operationId, int generation, ProfileContext context,
        Dictionary<string, object?>? extra = null)
    {
        var evt = new Dictionary<string, object?>
        {
            ["event"] = eventName,
            ["operationId"] = operationId,
            ["pid"] = Environment.ProcessId,
            ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["generation"] = generation,
            ["profileId"] = context.ProfileId,
            ["profileVersion"] = context.Version,
            ["kidsOnly"] = context.KidsOnly,
        };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                evt[pair.Key] = pair.Value;
            }
        }

        return evt;
    }

    private static void AppendEvent(string gateDirectory, Dictionary<string, object?> evt)
    {
        Directory.CreateDirectory(gateDirectory);
        var line = JsonSerializer.Serialize(evt);
        lock (EventsLock)
        {
            File.AppendAllText(Path.Combine(gateDirectory, "events.jsonl"), line + "\n", Encoding.UTF8);
        }
    }
}
