using System.Windows;
using System.Windows.Controls;

namespace OwnTV.Desktop.App.Theming;

/// <summary>
/// Normalized Stage metrics for the adaptive interface (Phase 3, Step 3B.2).
/// Project visual-normalization rule: 1 Android dp = 0.6 WPF DIP. This is a
/// project rule, not a physical identity between dp and DIP, and it applies only
/// to adaptive Stage components - legacy UI metrics stay unchanged.
/// Values are declared in Android dp (the design tokens in OwnTV_Mobile:
/// StageTokens/StageChrome/StageRows/StageMedia/HomeScreen) and exposed as DIP
/// through <see cref="Dp"/> so there is exactly one conversion site.
/// Typography is deliberately excluded: Android sp and WPF font sizes need
/// separate treatment and are never scaled by this factor.
/// </summary>
public static class StageMetrics
{
    /// <summary>The dp-to-DIP normalization factor for adaptive Stage metrics.</summary>
    public const double DpToDipFactor = 0.6;

    /// <summary>Converts an Android design size in dp to its normalized WPF DIP value.</summary>
    public static double Dp(double dp) => dp * DpToDipFactor;

    // ---- Navigation rail (Android StageRail) ----
    public const double RailWidthDp = 58;
    public const double RailRoomDp = 84;
    public const double RailCompactRoomDp = 70;
    public const double RailStartPaddingDp = 12;
    public const double RailGlassRadiusDp = 29;
    public const double RailItemSizeDp = 40;
    public const double RailItemRadiusDp = 14;
    public const double RailIconDp = 19;
    public const double RailItemGapDp = 3;
    public const double RailVerticalPaddingDp = 10;
    public const double BrandMarkDp = 30;
    public const double BrandMarkRadiusDp = 15;
    public const double AvatarDp = 32;
    public const double AvatarRadiusDp = 16;

    public static double RailWidthDip => Dp(RailWidthDp);
    public static double RailRoomDip => Dp(RailRoomDp);
    public static double RailCompactRoomDip => Dp(RailCompactRoomDp);
    /// <summary>Rail column width as a GridLength: Android 84 dp = 50.4 DIP.</summary>
    public static readonly GridLength RailRoomGridLength = new(Dp(RailRoomDp));
    public static double RailStartPaddingDip => Dp(RailStartPaddingDp);
    /// <summary>Rail start (left) padding as a Thickness: left = 12 dp, top/bottom = 12 DIP.</summary>
    public static readonly Thickness RailStartPaddingThickness =
        new(Dp(RailStartPaddingDp), 12, 0, 12);
    public static double RailGlassRadiusDip => Dp(RailGlassRadiusDp);
    /// <summary>Rail glass pill corner radius as CornerRadius.</summary>
    public static readonly CornerRadius RailGlassRadius = new(Dp(RailGlassRadiusDp));
    public static double RailItemSizeDip => Dp(RailItemSizeDp);
    public static double RailItemRadiusDip => Dp(RailItemRadiusDp);
    /// <summary>Rail item corner radius as CornerRadius.</summary>
    public static readonly CornerRadius RailItemRadius = new(Dp(RailItemRadiusDp));
    public static double RailIconDip => Dp(RailIconDp);
    public static double RailItemGapDip => Dp(RailItemGapDp);
    public static double RailVerticalPaddingDip => Dp(RailVerticalPaddingDp);
    public static double BrandMarkDip => Dp(BrandMarkDp);
    public static double BrandMarkRadiusDip => Dp(BrandMarkRadiusDp);
    public static double AvatarDip => Dp(AvatarDp);
    public static double AvatarRadiusDip => Dp(AvatarRadiusDp);
    /// <summary>BrandMark corner radius as CornerRadius.</summary>
    public static readonly CornerRadius BrandMarkRadius = new(Dp(BrandMarkRadiusDp));
    /// <summary>Avatar corner radius as CornerRadius.</summary>
    public static readonly CornerRadius AvatarRadius = new(Dp(AvatarRadiusDp));

    // ---- Home hero/backdrop (Android HomeScreen/HomeBackdrop/TrendingHero) ----
    public const double HeroBackdropHeightDp = 470;
    public const double HeroPosterArtHeightDp = 300;
    public const double HeroTopOffsetDp = 262;
    public const double PostersTopOffsetDp = 170;
    public const double HeroSidePaddingDp = 18;
    public const double HeroContentGapDp = 10;

    public static double HeroBackdropHeightDip => Dp(HeroBackdropHeightDp);
    public static double HeroPosterArtHeightDip => Dp(HeroPosterArtHeightDp);
    public static double HeroTopOffsetDip => Dp(HeroTopOffsetDp);
    public static double PostersTopOffsetDip => Dp(PostersTopOffsetDp);
    public static double HeroSidePaddingDip => Dp(HeroSidePaddingDp);
    public static double HeroContentGapDip => Dp(HeroContentGapDp);

    // ---- Home rows and cards (Android HomeScreen/StageRows/StageMedia) ----
    public const double StillWidthDp = 190;
    public const double PosterWidthDp = 104;
    public const double CardGapDp = 10;
    public const double RowContentPaddingHDp = 18;
    public const double RowSpacingDp = 22;
    public const double RowHeadingBottomPaddingDp = 10;
    public const double OnNowCardWidthDp = 206;
    public const double ChannelCardWidthDp = 96;

    public static double StillWidthDip => Dp(StillWidthDp);
    public static double PosterWidthDip => Dp(PosterWidthDp);
    public static double CardGapDip => Dp(CardGapDp);
    public static double RowContentPaddingHDip => Dp(RowContentPaddingHDp);
    public static double RowSpacingDip => Dp(RowSpacingDp);
    public static double RowHeadingBottomPaddingDip => Dp(RowHeadingBottomPaddingDp);
    public static double OnNowCardWidthDip => Dp(OnNowCardWidthDp);
    public static double ChannelCardWidthDip => Dp(ChannelCardWidthDp);

    // ---- Corner radii (Android StageRadii.Poster/Still/Row/Button) ----
    public const double PosterRadiusDp = 12;
    public const double StillRadiusDp = 12;
    public const double RowRadiusDp = 16;
    public const double ButtonRadiusDp = 16;

    public static double PosterRadiusDip => Dp(PosterRadiusDp);
    public static double StillRadiusDip => Dp(StillRadiusDp);
    public static double RowRadiusDip => Dp(RowRadiusDp);
    public static double ButtonRadiusDip => Dp(ButtonRadiusDp);

    // ---- Settings rows, group cards and controls (Android StageRows/StageControls/SettingsScreen) ----
    // Typography (sp) is not scaled here; only dp sizes convert by the 0.6 rule above.
    public const double SettingRowMinHeightDp = 60;
    public const double SettingRowPaddingHDp = 12;
    public const double SettingRowTextPaddingVDp = 8;
    public const double SettingIconPlateDp = 34;
    public const double SettingIconPlateRadiusDp = 11;
    public const double SettingIconGlyphDp = 17;
    public const double SettingRowGapDp = 12;
    public const double SectionHeadSideDp = 12;
    public const double SectionHeadTopDp = 16;
    public const double SectionHeadBottomDp = 4;
    public const double SectionHeadGapDp = 6;
    public const double RowValueChevronDp = 14;
    public const double RowValueGapDp = 4;
    public const double GroupCardRadiusDp = 18;
    public const double GroupCardMinHeightDp = 92;
    public const double GroupCardPaddingHDp = 12;
    public const double GroupCardPaddingTopDp = 12;
    public const double GroupCardPaddingBottomDp = 10;
    public const double SwitchTrackWDp = 40;
    public const double SwitchTrackHDp = 24;
    public const double SwitchKnobDp = 18;
    public const double SwitchKnobInsetDp = 3;
    public const double SwitchTrackRadiusDp = 12;
    public const double StepKeyDp = 28;
    public const double StepperGapDp = 4;
    public const double StepKeyRadiusDp = 9;
    public const double StepValueMinWidthDp = 44;
    public const double SegmentedTrackRadiusDp = 12;
    public const double SegmentedChipRadiusDp = 9;
    public const double SegmentedChipHeightDp = 28;
    public const double SegmentedPaddingDp = 3;
    public const double SegmentedGapDp = 2;
    public const double SearchRadiusDp = 14;

    // ---- Live channel rows (Android LiveChannelRow .chrow) ----
    public const double LiveRowHeightDp = 66;
    public const double LiveNumberMinWidthDp = 28;
    public const double LiveLogoTileWDp = 52;
    public const double LiveLogoTileHDp = 38;
    public const double LiveLogoRadiusDp = 9;
    public const double LiveTagRadiusDp = 5;
    public const double LiveCatchupGlyphDp = 14;
    public const double LiveRowGapDp = 11;
    public const double LiveTrailingGapDp = 5;

    // ---- Movies/Series library grid (Android LibraryScreen + StagePoster) ----
    public const double VodPosterHeightDp = 156;
    public const double VodListRowHeightDp = 92;
    public const double VodListPosterWDp = 52;
    public const double VodListPosterHDp = 78;
    public const double VodEpisodeRowHeightDp = 98;
    public const double VodEpisodeStillWDp = 120;
    public const double VodEpisodeStillHDp = 68;

    public static double SettingRowMinHeightDip => Dp(SettingRowMinHeightDp);
    public static double SettingIconPlateDip => Dp(SettingIconPlateDp);
    public static double SettingIconGlyphDip => Dp(SettingIconGlyphDp);
    public static double RowValueChevronDip => Dp(RowValueChevronDp);
    public static double GroupCardMinHeightDip => Dp(GroupCardMinHeightDp);
    public static double SwitchTrackWDip => Dp(SwitchTrackWDp);
    public static double SwitchTrackHDip => Dp(SwitchTrackHDp);
    public static double SwitchKnobDip => Dp(SwitchKnobDp);
    public static double SwitchKnobInsetDip => Dp(SwitchKnobInsetDp);
    public static double StepKeyDip => Dp(StepKeyDp);
    public static double StepValueMinWidthDip => Dp(StepValueMinWidthDp);
    public static double SegmentedChipHeightDip => Dp(SegmentedChipHeightDp);
    /// <summary>Setting row padding: 12 dp sides, 8 dp top/bottom (StageRow content padding).</summary>
    public static readonly Thickness SettingRowPaddingThickness =
        new(Dp(SettingRowPaddingHDp), Dp(SettingRowTextPaddingVDp), Dp(SettingRowPaddingHDp), Dp(SettingRowTextPaddingVDp));
    /// <summary>Section head margin: 12 dp sides, 16 dp top, 4 dp bottom (StageSectionHead).</summary>
    public static readonly Thickness SectionHeadMarginThickness =
        new(Dp(SectionHeadSideDp), Dp(SectionHeadTopDp), Dp(SectionHeadSideDp), Dp(SectionHeadBottomDp));
    /// <summary>Group card padding: 12 dp sides/top, 10 dp bottom (GroupCard).</summary>
    public static readonly Thickness GroupCardPaddingThickness =
        new(Dp(GroupCardPaddingHDp), Dp(GroupCardPaddingTopDp), Dp(GroupCardPaddingHDp), Dp(GroupCardPaddingBottomDp));
    /// <summary>Setting icon plate corner radius (StageRadii.SettingIcon).</summary>
    public static readonly CornerRadius SettingIconPlateRadius = new(Dp(SettingIconPlateRadiusDp));
    /// <summary>Group card corner radius (.gcard).</summary>
    public static readonly CornerRadius GroupCardRadius = new(Dp(GroupCardRadiusDp));
    /// <summary>Switch track corner radius (fully rounded 24 dp track).</summary>
    public static readonly CornerRadius SwitchTrackRadius = new(Dp(SwitchTrackRadiusDp));
    /// <summary>Stepper key corner radius.</summary>
    public static readonly CornerRadius StepKeyRadius = new(Dp(StepKeyRadiusDp));
    /// <summary>Segmented track padding (3 dp uniform).</summary>
    public static readonly Thickness SegmentedTrackPadding =
        new(Dp(SegmentedPaddingDp));
    /// <summary>Segmented container corner radius.</summary>
    public static readonly CornerRadius SegmentedTrackRadius = new(Dp(SegmentedTrackRadiusDp));
    /// <summary>Segmented chip corner radius.</summary>
    public static readonly CornerRadius SegmentedChipRadius = new(Dp(SegmentedChipRadiusDp));
    /// <summary>Settings search field corner radius (StageRadii.Search).</summary>
    public static readonly CornerRadius SearchRadius = new(Dp(SearchRadiusDp));
    public static double LiveRowHeightDip => Dp(LiveRowHeightDp);
    public static double LiveNumberMinWidthDip => Dp(LiveNumberMinWidthDp);
    public static double LiveLogoTileWDip => Dp(LiveLogoTileWDp);
    public static double LiveLogoTileHDip => Dp(LiveLogoTileHDp);
    public static double LiveCatchupGlyphDip => Dp(LiveCatchupGlyphDp);
    /// <summary>Live logo tile corner radius (StageRadii.Plate).</summary>
    public static readonly CornerRadius LiveLogoRadius = new(Dp(LiveLogoRadiusDp));
    /// <summary>Live protocol tag corner radius (StageRadii.Tag).</summary>
    public static readonly CornerRadius LiveTagRadius = new(Dp(LiveTagRadiusDp));
    /// <summary>Poster corner radius (StageRadii.Poster).</summary>
    public static readonly CornerRadius PosterRadius = new(Dp(PosterRadiusDp));
    /// <summary>Stage row corner radius (StageRadii.Row).</summary>
    public static readonly CornerRadius RowRadius = new(Dp(RowRadiusDp));
    public static double VodPosterHeightDip => Dp(VodPosterHeightDp);
    public static double VodListRowHeightDip => Dp(VodListRowHeightDp);
    public static double VodListPosterWDip => Dp(VodListPosterWDp);
    public static double VodListPosterHDip => Dp(VodListPosterHDp);

    /// <summary>
    /// Minimum desktop hit/focus target in DIP. Visual sizes above may be smaller
    /// than this (e.g. a normalized 24 DIP rail glyph); interactive elements must
    /// keep a comfortable clickable and keyboard-focusable area, separately from
    /// their drawn size. Compose widens sub-48dp touch targets automatically;
    /// WPF has no equivalent, so adaptive controls size their hit area explicitly.
    /// </summary>
    public const double MinInteractiveTargetDip = 40;
}
