using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 10A Correction A behavioral tests against the real production ordering:
/// ProfileManager.Changed -> AppServices.OnProfilesChanged (ProfileContextApplier applies
/// the effective context, bumping ProfileVersion only on an effective change) ->
/// AppServices.ProfilesChanged -> the coordinator decision MainWindow performs
/// (<see cref="HomeLoadCoordinator{TNavigation,TResult}.InvalidateForProfileChangeIfContextChanged"/>).
/// Completion of every notification is awaited deterministically through a
/// TaskCompletionSource gate on the event itself; no sleeps.
/// MainWindow itself is not instantiated (there is no MainWindow test fixture: its
/// constructor requires the full WPF shell), so the decision under test is the exact
/// production coordinator method MainWindow calls, driven by the exact production
/// AppServices capture delegate and event ordering.
/// </summary>
public sealed class ProfileChangeInvalidationTests
{
    private sealed class GatedLoad
    {
        private readonly object _gate = new();
        private readonly List<TaskCompletionSource<string>> _calls = [];

        public int CallCount
        {
            get { lock (_gate) { return _calls.Count; } }
        }

        public async Task<string> Invoke(CancellationToken ct, int generation)
        {
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _calls.Add(tcs);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        public void Complete(int index, string value)
        {
            TaskCompletionSource<string> tcs;
            lock (_gate)
            {
                tcs = _calls[index];
            }

            tcs.TrySetResult(value);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public TempMobileDatabase Temp { get; }
        public AppServices Services { get; }
        public GatedLoad Load { get; } = new();
        public List<string> Applied { get; } = [];
        public List<Exception> Errors { get; } = [];
        public HomeLoadCoordinator<string, string> Coordinator { get; }

        private Fixture(TempMobileDatabase temp, AppServices services)
        {
            Temp = temp;
            Services = services;
            Coordinator = new HomeLoadCoordinator<string, string>(
                services.CaptureProfileContext,
                Load.Invoke,
                new HomeLoadCallbacks<string, string>(
                    OnSuccess: (result, _) =>
                    {
                        lock (Applied)
                        {
                            Applied.Add(result);
                        }
                    },
                    OnError: ex =>
                    {
                        lock (Errors)
                        {
                            Errors.Add(ex);
                        }
                    }));
        }

        public static async Task<Fixture> CreateAsync()
        {
            var temp = await TempMobileDatabase.CreateAsync();
            var services = await AppServices.CreateAsync(temp.Path, TestContext.Current.CancellationToken);
            return new Fixture(temp, services);
        }

        public PendingHomeNavigationRequest<string> Pending(string navigation) =>
            new(Services.CaptureProfileContext(), navigation);

        /// <summary>
        /// Subscribes like MainWindow does: every ProfilesChanged raises the coordinator
        /// decision. Returns a task completing when a notification whose captured context
        /// satisfies <paramref name="predicate"/> has been applied and observed.
        /// </summary>
        public (Task Settled, Func<bool> Decision) ObserveNotifications(
            Func<ProfileContext, bool>? predicate = null)
        {
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var decisions = new List<bool>();
            EventHandler handler = null!;
            handler = (_, _) =>
            {
                var changed = Coordinator.InvalidateForProfileChangeIfContextChanged();
                lock (decisions)
                {
                    decisions.Add(changed);
                }

                if (predicate is null || predicate(Services.CaptureProfileContext()))
                {
                    // One-shot: later steps subscribe their own observer, and a stale
                    // observer must not consume a later notification's decision first.
                    Services.ProfilesChanged -= handler;
                    settled.TrySetResult();
                }
            };

            Services.ProfilesChanged += handler;
            return (settled.Task, () =>
            {
                lock (decisions)
                {
                    return decisions.Count > 0 && decisions[^1];
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            Temp.Dispose();
        }
    }

    private static async Task<Profile> ActiveProfileAsync(Fixture fx) =>
        await fx.Services.Profiles.CurrentAsync(TestContext.Current.CancellationToken)
        ?? throw new InvalidOperationException("Seeded default profile missing.");

    [Fact]
    public async Task RenameActiveProfile_PreservesLoadPendingAndGeneration()
    {
        await using var fx = await Fixture.CreateAsync();
        var active = await ActiveProfileAsync(fx);
        var generation = fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var task = fx.Coordinator.CurrentTask!;
        var (settled, lastDecision) = fx.ObserveNotifications();

        await fx.Services.Profiles.UpdateAsync(
            active.Id, "Renamed", active.IsKids, null, changePin: false, TestContext.Current.CancellationToken);
        await settled;

        Assert.False(lastDecision());
        Assert.Equal(generation, fx.Coordinator.CurrentGeneration);
        Assert.Equal("nav-a", fx.Coordinator.PendingNavigation?.Navigation);
        Assert.Equal(fx.Services.CaptureProfileContext(), fx.Coordinator.CurrentContext);

        fx.Load.Complete(0, "content-a");
        await task;
        Assert.Equal(["content-a"], fx.Applied);
        Assert.Empty(fx.Errors);
    }

    [Fact]
    public async Task CreateNonActiveProfile_PreservesLoadAndPending()
    {
        await using var fx = await Fixture.CreateAsync();
        var generation = fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var task = fx.Coordinator.CurrentTask!;
        var (settled, lastDecision) = fx.ObserveNotifications();

        await fx.Services.Profiles.CreateAsync("Second", isKids: false, null, TestContext.Current.CancellationToken);
        await settled;

        Assert.False(lastDecision());
        Assert.Equal(generation, fx.Coordinator.CurrentGeneration);
        Assert.Equal("nav-a", fx.Coordinator.PendingNavigation?.Navigation);

        fx.Load.Complete(0, "content-a");
        await task;
        Assert.Equal(["content-a"], fx.Applied);
    }

    [Fact]
    public async Task UpdateNonActiveProfile_PreservesLoadAndPending()
    {
        await using var fx = await Fixture.CreateAsync();
        var activeId = (await ActiveProfileAsync(fx)).Id;
        var (settledBeforeLoad, _) = fx.ObserveNotifications();
        var second = await fx.Services.Profiles.CreateAsync(
            "Second", isKids: false, null, TestContext.Current.CancellationToken);
        await fx.Services.Profiles.SwitchAsync(second.Id, null, TestContext.Current.CancellationToken);
        await settledBeforeLoad;
        var (settledBack, _) = fx.ObserveNotifications(ctx => ctx.ProfileId == activeId);
        await fx.Services.Profiles.SwitchAsync(activeId, null, TestContext.Current.CancellationToken);
        await settledBack;

        var generation = fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var task = fx.Coordinator.CurrentTask!;
        var contextBefore = fx.Services.CaptureProfileContext();
        var (settled, lastDecision) = fx.ObserveNotifications();

        await fx.Services.Profiles.UpdateAsync(
            second.Id, "Second Renamed", isKids: true, null, changePin: false, TestContext.Current.CancellationToken);
        await settled;

        Assert.False(lastDecision());
        Assert.Equal(contextBefore, fx.Services.CaptureProfileContext());
        Assert.Equal(generation, fx.Coordinator.CurrentGeneration);
        Assert.Equal("nav-a", fx.Coordinator.PendingNavigation?.Navigation);

        fx.Load.Complete(0, "content-a");
        await task;
        Assert.Equal(["content-a"], fx.Applied);
    }

    [Fact]
    public async Task DeleteNonActiveProfile_PreservesLoadAndPending()
    {
        await using var fx = await Fixture.CreateAsync();
        var (settledCreate, _) = fx.ObserveNotifications();
        var second = await fx.Services.Profiles.CreateAsync(
            "Second", isKids: false, null, TestContext.Current.CancellationToken);
        await settledCreate;

        var generation = fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var task = fx.Coordinator.CurrentTask!;
        var (settled, lastDecision) = fx.ObserveNotifications();

        await fx.Services.Profiles.DeleteAsync(second.Id, TestContext.Current.CancellationToken);
        await settled;

        Assert.False(lastDecision());
        Assert.Equal(generation, fx.Coordinator.CurrentGeneration);
        Assert.Equal("nav-a", fx.Coordinator.PendingNavigation?.Navigation);

        fx.Load.Complete(0, "content-a");
        await task;
        Assert.Equal(["content-a"], fx.Applied);
    }

    [Fact]
    public async Task EffectiveProfileSwitch_InvalidatesLoadAndPending()
    {
        await using var fx = await Fixture.CreateAsync();
        var active = await ActiveProfileAsync(fx);
        var (settledCreate, _) = fx.ObserveNotifications();
        var second = await fx.Services.Profiles.CreateAsync(
            "Second", isKids: false, null, TestContext.Current.CancellationToken);
        await settledCreate;

        fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var staleTask = fx.Coordinator.CurrentTask!;
        var (settled, lastDecision) = fx.ObserveNotifications(
            ctx => ctx.ProfileId == second.Id);

        await fx.Services.Profiles.SwitchAsync(second.Id, null, TestContext.Current.CancellationToken);
        await settled;

        Assert.True(lastDecision());
        Assert.Null(fx.Coordinator.PendingNavigation);
        Assert.NotEqual(active.Id, fx.Services.CaptureProfileContext().ProfileId);

        fx.Coordinator.BeginLoad();
        var freshTask = fx.Coordinator.CurrentTask!;
        fx.Load.Complete(0, "content-a");
        fx.Load.Complete(1, "content-b");
        await staleTask;
        await freshTask;

        Assert.Equal(["content-b"], fx.Applied);
        Assert.Empty(fx.Errors);
    }

    [Fact]
    public async Task KidsOnlyChangeOfActiveProfile_InvalidatesLoad()
    {
        await using var fx = await Fixture.CreateAsync();
        var active = await ActiveProfileAsync(fx);

        fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var staleTask = fx.Coordinator.CurrentTask!;
        var (settled, lastDecision) = fx.ObserveNotifications(ctx => ctx.KidsOnly);

        await fx.Services.Profiles.UpdateAsync(
            active.Id, active.Name, isKids: true, null, changePin: false, TestContext.Current.CancellationToken);
        await settled;

        Assert.True(lastDecision());
        Assert.Null(fx.Coordinator.PendingNavigation);
        Assert.True(fx.Services.CaptureProfileContext().KidsOnly);

        fx.Load.Complete(0, "content-a");
        await staleTask;
        Assert.Empty(fx.Applied);
    }

    [Fact]
    public async Task RoundTripABackToA_InvalidatesPreviousGenerations()
    {
        await using var fx = await Fixture.CreateAsync();
        var active = await ActiveProfileAsync(fx);
        var (settledCreate, _) = fx.ObserveNotifications();
        var second = await fx.Services.Profiles.CreateAsync(
            "Second", isKids: false, null, TestContext.Current.CancellationToken);
        await settledCreate;

        fx.Coordinator.BeginLoad();
        var firstTask = fx.Coordinator.CurrentTask!;

        var (settledB, decisionB) = fx.ObserveNotifications(ctx => ctx.ProfileId == second.Id);
        await fx.Services.Profiles.SwitchAsync(second.Id, null, TestContext.Current.CancellationToken);
        await settledB;
        Assert.True(decisionB());

        fx.Coordinator.BeginLoad();
        var secondTask = fx.Coordinator.CurrentTask!;

        var (settledA, decisionA) = fx.ObserveNotifications(ctx => ctx.ProfileId == active.Id);
        await fx.Services.Profiles.SwitchAsync(active.Id, null, TestContext.Current.CancellationToken);
        await settledA;
        Assert.True(decisionA());

        fx.Coordinator.BeginLoad();
        var thirdTask = fx.Coordinator.CurrentTask!;

        fx.Load.Complete(0, "content-a1");
        fx.Load.Complete(1, "content-b");
        fx.Load.Complete(2, "content-a2");
        await firstTask;
        await secondTask;
        await thirdTask;

        Assert.Equal(["content-a2"], fx.Applied);
        Assert.Equal(active.Id, fx.Services.CaptureProfileContext().ProfileId);
    }

    [Fact]
    public async Task OverlappingSwitches_SettleOnLatestContextAndInvalidateStaleLoad()
    {
        await using var fx = await Fixture.CreateAsync();
        var active = await ActiveProfileAsync(fx);
        var (settledCreate, _) = fx.ObserveNotifications();
        var second = await fx.Services.Profiles.CreateAsync(
            "Second", isKids: false, null, TestContext.Current.CancellationToken);
        await settledCreate;

        var initialContext = fx.Services.CaptureProfileContext();
        fx.Coordinator.BeginLoad(fx.Pending("nav-a"));
        var staleTask = fx.Coordinator.CurrentTask!;

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler handler = (_, _) =>
        {
            fx.Coordinator.InvalidateForProfileChangeIfContextChanged();
            var ctx = fx.Services.CaptureProfileContext();
            if (ctx.ProfileId == active.Id && ctx.Version >= initialContext.Version + 2)
            {
                settled.TrySetResult();
            }
        };

        fx.Services.ProfilesChanged += handler;
        try
        {
            // Two rapid effective changes: A -> B -> A. ProfileContextApplier guarantees
            // only the latest begun change applies and raises the final notification;
            // an obsolete context must never be applied over it.
            var toB = fx.Services.Profiles.SwitchAsync(second.Id, null, TestContext.Current.CancellationToken);
            var toA = fx.Services.Profiles.SwitchAsync(active.Id, null, TestContext.Current.CancellationToken);
            await Task.WhenAll(toB, toA);
            await settled.Task;
        }
        finally
        {
            fx.Services.ProfilesChanged -= handler;
        }

        var finalContext = fx.Services.CaptureProfileContext();
        Assert.Equal(active.Id, finalContext.ProfileId);
        Assert.True(finalContext.Version >= initialContext.Version + 2);

        // Settled decision (idempotent): the stale A load is invalidated/discarded.
        fx.Coordinator.InvalidateForProfileChangeIfContextChanged();
        Assert.Null(fx.Coordinator.PendingNavigation);

        fx.Load.Complete(0, "content-stale-a");
        await staleTask;
        Assert.Empty(fx.Applied);
        Assert.Empty(fx.Errors);
    }
}
