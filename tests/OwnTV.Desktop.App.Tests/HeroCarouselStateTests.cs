using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Tests for the pure Trending Hero carousel state, mirroring Android TrendingHero.kt:
/// INTERVAL_MS = 10_000, SWIPE_SLOP_PX = 60 physical px at density 2.0 (320dpi tablet)
/// = 30dp (= 30 DIP in the preview), a LaunchedEffect(activeIndex, touching, paused,
/// items.size) auto-advance guard, and a horizontal drag that accumulates its total
/// delta and applies exactly one step on release only when strictly beyond the slop.
/// </summary>
public sealed class HeroCarouselStateTests
{
    [Fact]
    public void InitialState_IndexIsZero_AndConstantsMatchTrendingHero()
    {
        var state = new HeroCarouselState(3);

        Assert.Equal(0, state.Index);
        Assert.Equal(3, state.Count);
        Assert.Equal(10_000, HeroCarouselState.IntervalMilliseconds);
        Assert.Equal(30, HeroCarouselState.SwipeSlopDip);
    }

    [Fact]
    public void Advance_WrapsAround()
    {
        var state = new HeroCarouselState(3);

        Assert.Equal(1, state.Advance());
        Assert.Equal(2, state.Advance());
        Assert.Equal(0, state.Advance());
    }

    [Fact]
    public void Step_FromZeroByMinusOne_WrapsToLast()
    {
        var state = new HeroCarouselState(3);

        Assert.Equal(2, state.Step(-1));
    }

    [Fact]
    public void SetIndex_NormalizesModulo()
    {
        var state = new HeroCarouselState(3);

        Assert.Equal(1, state.SetIndex(4));
        Assert.Equal(2, state.SetIndex(-1));
    }

    [Fact]
    public void CanAutoAdvance_TrueWhenIdleWithAtLeastTwoItems()
    {
        var state = new HeroCarouselState(3);

        Assert.True(state.CanAutoAdvance);
    }

    [Fact]
    public void CanAutoAdvance_FalseWhileTouching()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();

        Assert.False(state.CanAutoAdvance);
    }

    [Fact]
    public void CanAutoAdvance_FalseWhilePaused()
    {
        var state = new HeroCarouselState(3);

        state.IsPaused = true;

        Assert.False(state.CanAutoAdvance);
    }

    [Fact]
    public void CanAutoAdvance_FalseWithSingleItem()
    {
        var state = new HeroCarouselState(1);

        Assert.False(state.CanAutoAdvance);
    }

    [Fact]
    public void DragAccumulatedBeyondSlop_AdvancesExactlyOneStepOnEnd()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(-20);
        state.AddDragDelta(-20);

        // Accumulated -40 DIP is strictly beyond the 30 DIP slop: exactly one step,
        // regardless of magnitude (TrendingHero applies one step on drag end only).
        Assert.True(state.EndTouch());
        Assert.Equal(1, state.Index);
    }

    [Fact]
    public void DragRightBeyondSlop_StepsBackExactlyOne()
    {
        var state = new HeroCarouselState(3);
        state.SetIndex(1);

        state.BeginTouch();
        state.AddDragDelta(100);

        Assert.True(state.EndTouch());
        Assert.Equal(0, state.Index);
    }

    [Theory]
    [InlineData(-30)]
    [InlineData(30)]
    public void DragExactlyAtSlop_DoesNotStep_StrictlyGreaterRule(double deltaDip)
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(deltaDip);

        Assert.False(state.EndTouch());
        Assert.Equal(0, state.Index);
    }

    [Fact]
    public void SmallDrag_DoesNotStep()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(-10);

        Assert.False(state.EndTouch());
        Assert.Equal(0, state.Index);
    }

    [Fact]
    public void EndTouch_ClearsTouchingAndAccumulatedDrag_SecondEndTouchDoesNotStep()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(-40);
        Assert.True(state.EndTouch());

        Assert.False(state.IsTouching);
        Assert.Equal(0, state.DraggedDip);

        // A second EndTouch without a new BeginTouch must not step again.
        Assert.False(state.EndTouch());
        Assert.Equal(1, state.Index);
    }

    [Fact]
    public void DragEndingOutsideHero_EndTouchWithoutMouseUp_AdvancesAndClearsTouching()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        Assert.False(state.CanAutoAdvance);
        state.AddDragDelta(-45);

        // MouseLeave path: the touch ends outside the hero, so no MouseUp over the
        // grid ever arrives — EndTouch alone must step and clear the touching state.
        Assert.True(state.EndTouch());
        Assert.Equal(1, state.Index);
        Assert.False(state.IsTouching);
        Assert.Equal(0, state.DraggedDip);
        Assert.True(state.CanAutoAdvance);
    }

    [Fact]
    public void LostMouseCaptureDuringDrag_EndTouchAppliesStepAndResumesAutoAdvance()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(-15);
        state.AddDragDelta(-20);

        // LostMouseCapture path: capture loss ends the touch exactly like MouseLeave.
        Assert.True(state.EndTouch());
        Assert.Equal(1, state.Index);
        Assert.False(state.IsTouching);
        Assert.True(state.CanAutoAdvance);
    }

    [Fact]
    public void DragEndingOutsideHeroRightward_StepsBackAndClearsTouching()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(45);

        Assert.True(state.EndTouch());
        Assert.Equal(2, state.Index);
        Assert.False(state.IsTouching);
        Assert.True(state.CanAutoAdvance);
    }

    [Fact]
    public void EndTouchWithoutActiveTouch_NoStepAndAutoAdvanceUnaffected()
    {
        var state = new HeroCarouselState(3);

        // Leave/capture-loss cleanup when no touch is active must not step or
        // leave the timer blocked.
        Assert.False(state.EndTouch());
        Assert.Equal(0, state.Index);
        Assert.False(state.IsTouching);
        Assert.True(state.CanAutoAdvance);
    }

    [Fact]
    public void ClickWithoutDrag_NoStepAndTimerResumes()
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        Assert.False(state.CanAutoAdvance);

        Assert.False(state.EndTouch());
        Assert.Equal(0, state.Index);
        Assert.False(state.IsTouching);
        Assert.True(state.CanAutoAdvance);
    }

    [Theory]
    [InlineData(-31, 1)]
    [InlineData(31, 2)]
    public void DragJustBeyondSlop_StepsExactlyOnce(double deltaDip, int expectedIndex)
    {
        var state = new HeroCarouselState(3);

        state.BeginTouch();
        state.AddDragDelta(deltaDip);

        Assert.True(state.EndTouch());
        Assert.Equal(expectedIndex, state.Index);
        Assert.False(state.IsTouching);
    }

    [Fact]
    public void EndTouchWhilePaused_StepsButAutoAdvanceStaysOff()
    {
        var state = new HeroCarouselState(3);
        state.IsPaused = true;

        state.BeginTouch();
        state.AddDragDelta(-40);

        // The step is applied even while paused, but the timer must not resume.
        Assert.True(state.EndTouch());
        Assert.Equal(1, state.Index);
        Assert.False(state.IsTouching);
        Assert.False(state.CanAutoAdvance);
    }
}
