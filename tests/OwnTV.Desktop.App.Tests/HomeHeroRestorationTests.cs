using System.Windows;
using System.Windows.Controls;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 5: deterministic Hero carousel restoration. HomeView.RestoreNavigationState is the
/// single owner of the index: captured HeroVodKey (matched against ItemKey.Value) wins,
/// then the captured numeric index clamped, then zero.
/// </summary>
public sealed class HomeHeroRestorationTests
{
    private static void RunSta(Action action) => RunSta(() => { action(); return true; });

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try
                {
                    var dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
                    if (dispatcher is not null && !dispatcher.HasShutdownFinished)
                    {
                        dispatcher.InvokeShutdown();
                    }
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result!;
    }

    private static HomeHeroItem Hero(string nativeId, string title = "Title") =>
        new("E", title + " " + nativeId, "M", "S", null, null, null, null,
            false, false, VodKind.Movie, 0, new VodKey(1, nativeId));

    private static HomeNavigationState State(int capturedIndex, string? heroVodKey) =>
        new(0, 0, 0, 0, 0, 0, capturedIndex, null, false, heroVodKey);

    private static HomeView CreateView(IReadOnlyList<HomeHeroItem> heroes)
    {
        var view = new HomeView { ShowMockChrome = false };
        view.Heroes = heroes;
        var host = new Border { Width = 1280, Height = 800, Child = view };
        host.Measure(new Size(1280, 800));
        host.Arrange(new Rect(0, 0, 1280, 800));
        host.UpdateLayout();
        return view;
    }

    [Fact]
    public void CaptureNavigationState_RecordsActiveHeroKeyAndIndex() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var view = CreateView([a, b, Hero("c")]);
        view.ActiveHeroIndex = 1;

        var captured = view.CaptureNavigationState();

        Assert.Equal(b.ItemKey.Value, captured.HeroVodKey);
        Assert.Equal(1, captured.ActiveHeroIndex);
    });

    [Fact]
    public void CapturedHeroKey_ReorderedCollection_RestoresByKeyNotPosition() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);
        view.ActiveHeroIndex = 2; // c active at capture time

        var captured = view.CaptureNavigationState();
        Assert.Equal(c.ItemKey.Value, captured.HeroVodKey);

        // Reload with c moved to index 1; OnHeroesChanged resets the index to 0 first.
        view.Heroes = [b, c, a];
        view.RestoreNavigationState(captured);

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal(c.ItemKey, view.ActiveHero?.ItemKey);
        Assert.Equal(1, view.HeroIndex);
    });

    [Fact]
    public void HeroMovedToDifferentIndex_RestoresCurrentIndexOfKey() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);

        view.RestoreNavigationState(State(0, c.ItemKey.Value));

        Assert.Equal(2, view.ActiveHeroIndex);
        Assert.Equal(c.ItemKey, view.ActiveHero?.ItemKey);
    });

    [Fact]
    public void HeroKeyRemainsPresent_SamePosition_RestoresThatIndex() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var view = CreateView([a, b, Hero("c")]);

        view.RestoreNavigationState(State(1, b.ItemKey.Value));

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal("b", view.ActiveHero?.ItemKey.NativeId);
    });

    [Fact]
    public void HeroRemoved_CapturedIndexStillValid_UsesNumericFallback() => RunSta(() =>
    {
        var view = CreateView([Hero("a"), Hero("b"), Hero("c")]);

        view.RestoreNavigationState(State(1, "1:removed"));

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal("b", view.ActiveHero?.ItemKey.NativeId);
    });

    [Fact]
    public void HeroRemoved_CapturedIndexOutOfBounds_ClampsToLast() => RunSta(() =>
    {
        var view = CreateView([Hero("a"), Hero("b")]);

        view.RestoreNavigationState(State(9, "1:removed"));

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal("b", view.ActiveHero?.ItemKey.NativeId);
    });

    [Fact]
    public void EmptyCollection_RestoresZeroSafely() => RunSta(() =>
    {
        var view = CreateView([]);

        view.RestoreNavigationState(State(3, "1:anything"));

        Assert.Equal(0, view.ActiveHeroIndex);
        Assert.Null(view.ActiveHero);
    });

    [Fact]
    public void NullHeroKey_UsesNumericFallback() => RunSta(() =>
    {
        var view = CreateView([Hero("a"), Hero("b"), Hero("c")]);

        view.RestoreNavigationState(State(2, null));

        Assert.Equal(2, view.ActiveHeroIndex);
        Assert.Equal("c", view.ActiveHero?.ItemKey.NativeId);
    });

    [Fact]
    public void EmptyHeroKey_UsesNumericFallback() => RunSta(() =>
    {
        var view = CreateView([Hero("a"), Hero("b"), Hero("c")]);

        view.RestoreNavigationState(State(2, ""));

        Assert.Equal(2, view.ActiveHeroIndex);
    });

    [Fact]
    public void NegativeCapturedIndexWithoutKey_FallsBackToZero() => RunSta(() =>
    {
        var view = CreateView([Hero("a"), Hero("b")]);

        view.RestoreNavigationState(State(-1, null));

        Assert.Equal(0, view.ActiveHeroIndex);
    });

    [Fact]
    public void DuplicateHeroKeys_FirstOccurrenceWins() => RunSta(() =>
    {
        var first = Hero("dup", "First");
        var second = Hero("dup", "Second");
        var view = CreateView([Hero("a"), first, Hero("c"), second]);

        view.RestoreNavigationState(State(3, first.ItemKey.Value));

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal("First dup", view.ActiveHero?.Title);
    });

    [Fact]
    public void DirectRestore_IsSoleOwner_NumericIndexDoesNotOverwriteKeyIndex() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);

        // Competing assignment as the old host did (index 0), then a single restore:
        // the key-resolved index (b at 2 in the new order [a,c,b]) must be final.
        view.Heroes = [a, c, b];
        view.ActiveHeroIndex = 0;
        view.RestoreNavigationState(State(0, b.ItemKey.Value));

        Assert.Equal(2, view.ActiveHeroIndex);
        Assert.Equal(b.ItemKey, view.ActiveHero?.ItemKey);
    });

    [Fact]
    public void CoordinatorProfileChange_PreventsStaleHeroRestoration() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);

        var current = new ProfileContext(1, 0, false);
        var loadTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var coordinator = new HomeLoadCoordinator<HomeNavigationState, string>(
            () => current,
            (ct, generation) => loadTcs.Task,
            new HomeLoadCallbacks<HomeNavigationState, string>(
                OnSuccess: (result, pending) =>
                {
                    if (pending is not null)
                    {
                        view.RestoreNavigationState(pending.Navigation);
                    }
                }));

        coordinator.BeginLoad(new PendingHomeNavigationRequest<HomeNavigationState>(
            current, State(0, c.ItemKey.Value)));
        var task = coordinator.CurrentTask!;

        current = new ProfileContext(2, 1, false); // profile changed
        coordinator.InvalidateForProfileChange();
        loadTcs.SetResult("stale-home");
        task.GetAwaiter().GetResult();

        Assert.Equal(0, view.ActiveHeroIndex);
        Assert.Equal(a.ItemKey, view.ActiveHero?.ItemKey);
        Assert.Null(coordinator.PendingNavigation);
    });

    [Fact]
    public void CoordinatorNewerGeneration_PreventsStaleHeroRestoration() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);
        var current = new ProfileContext(1, 0, false);

        var loads = new List<TaskCompletionSource<string>>();
        var coordinator = new HomeLoadCoordinator<HomeNavigationState, string>(
            () => current,
            (ct, generation) =>
            {
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                loads.Add(tcs);
                return tcs.Task;
            },
            new HomeLoadCallbacks<HomeNavigationState, string>(
                OnSuccess: (result, pending) =>
                {
                    if (pending is not null)
                    {
                        view.RestoreNavigationState(pending.Navigation);
                    }
                }));

        coordinator.BeginLoad(new PendingHomeNavigationRequest<HomeNavigationState>(
            current, State(0, c.ItemKey.Value)));
        var first = coordinator.CurrentTask!;
        coordinator.BeginLoad(); // newer load without pending
        var second = coordinator.CurrentTask!;

        loads[1].SetResult("newer-home");
        second.GetAwaiter().GetResult();
        loads[0].SetResult("stale-home");
        first.GetAwaiter().GetResult();

        // Neither load restored c: the newer one had no pending, the older is stale.
        Assert.Equal(0, view.ActiveHeroIndex);
        Assert.Equal(a.ItemKey, view.ActiveHero?.ItemKey);
    });

    [Fact]
    public void ExistingHeroRendering_RemainsCorrectAfterRestore() => RunSta(() =>
    {
        var a = Hero("a");
        var b = Hero("b");
        var c = Hero("c");
        var view = CreateView([a, b, c]);

        view.RestoreNavigationState(State(0, b.ItemKey.Value));

        Assert.Equal(1, view.ActiveHeroIndex);
        Assert.Equal(1, view.HeroIndex);
        Assert.Equal(b, view.ActiveHero);
        Assert.Equal(1, view.Carousel.Index);
    });
}
