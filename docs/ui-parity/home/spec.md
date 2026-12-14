# Screen Parity Specification — Home (OwnTV Android Tablet → WPF)

**Screen:** Home  
**Android tablet commit:** `04db02b8ae6b6a73d6d8b787033ea0b17f4d6c9a` (OwnTV_Mobile)  
**Android Compose source files:** `TrendingHero.kt`, `StageRail.kt`, `StageRows.kt`, `StageSectionHead.kt`, `StagePoster.kt`, `StageStill.kt`, `StageRatingChip.kt`, `StageTokens.kt`, `StageControls.kt`, `StageChrome.kt`, `ShellCluster.kt`  
**Android screenshots (reference):**
- `docs/ui-reference/android-tablet/home/home-initial.png` — Home completo (hero, Keep watching, Favorite movies)
- `docs/ui-reference/android-tablet/home/scroll-home-1.png` — Favorite movies, Favorite series, Continue watching movies
- `docs/ui-reference/android-tablet/home/scroll-home-top-clean.png` — Topo do Home (hero + Keep watching)
- `docs/ui-reference/android-tablet/home/home-allversions.png` — Hero com sheet "More details" aberto

**WPF view / capture command:** `AdaptiveShellPreviewWindow` (off-screen render via existing capture mechanism); viewport 1280×800 dp (1920×1080 px @ 150% scale) matching Android tablet landscape.

**Visual requirements:** Derived from verified Android source code and screenshots above. See sections 2–4 below.

**Desktop adaptations:** Listed in section 5 with justification. Technically-founded WPF implementation recommendations from `wpf-parity-spec.md` are preserved in section 4 but marked as *proposals* pending visual verification.

**Interaction states:** Hero auto-advance (10 s), hero swipe (60 px slop), rail selection, card focus/selection, pager dots, hero buttons (Play/Trailer/Versions/More Details/Favorite), section horizontal scroll, watch progress.

**Acceptance checks:** See section 6 (validation criteria).

---

## 1. General Principles

- **Android tablet is the authoritative visual reference.** Preserve cinematic appearance; do not redesign components.
- All values specified in **dp** (design pixels). At 100% UI zoom, 1 dp = 1 design px.
- **Conversion to WPF (DIPs):** 1 dp = 96/160 DIP = **0.6 DIP** (not 0.75). Baseline: Android 160 dpi, WPF 96 dpi. Example: 58 dp rail = 34.8 DIP; 104 dp poster = 62.4 DIP; 470 dp hero height = 282 DIP.
- **Screenshot dimensions (pixels):** Captured at render scale (e.g., 1920×1080 px for 1280×800 dp @ 150%). Distinct from layout DIPs.
- Colour palette: **StagePalette.Dark** (active theme on tablet). User accent (`LocalStageAccent`) from `MaterialTheme.colorScheme.primary`; focus from `LocalFocusHighlight` or primary. In WPF, expose bindable accent property.
- Font family: Plus Jakarta Sans (via `MaterialTheme.typography.bodyMedium.fontFamily`). Default line height: `size × 1.35`, centered alignment, no trim.

---

## 2. Design Tokens (Exact Values from Android Source)

### 2.1 Colours — StagePalette (Dark)
*Source: `StageTokens.kt` lines 65–86*

| Token | ARGB Value | Usage in Home |
|-------|------------|---------------|
| `text` | 0xFFF1F5F3 | Titles, primary text |
| `muted` | 0xFFA7B3AE | Secondary text, meta lines, unselected cards |
| `dim` | 0xFF6D7A75 | Labels, placeholders, disabled text |
| `body` | 0xFFC9D3CF | Synopses, descriptions |
| `item` | 0xFFDBE4E0 | Inactive menu items |
| `tagText` | 0xFFC8D3CE | Chip text |
| `navText` | 0xFFC4CFCA | Inactive nav icons/labels |
| `ink` | 0xFFFFFFFF | Flat surfaces (control backgrounds, cards) |
| `page` | 0xFF05080A | Page background |
| `cardSolid` | 0xFF111A1E | Poster/still background before image loads |
| `glassTint` | RGB(18,26,30) | Glass (on) |
| `glassOff` | 0xFF121A1C | Glass (off) |
| `scrim` | RGB(2,5,6) @ 0.55 | Wash behind sheets |
| `wash` | RGB(5,8,10) | Backdrop fade background |
| `wordmarkOwn` | 0xFFFFF6EE | "own" part of wordmark (cream) |
| `ok` | 0xFF7BE3A4 | Success |
| `warn` | 0xFFFFB86B | Warning |
| `danger` | 0xFFFF8A7A | Error/danger |
| `shadow` | 0x000000 | Shadows (dark theme) |
| `controlFill` | ink @ 0.06 | Control idle background |
| `RatingGold` | 0xFFFFCC4D | ★ rating (hardcoded in `TrendingHero.kt`) |

### 2.2 Radii — StageRadii
*Source: `StageTokens.kt` lines 139–154*

| Token | Value | Usage |
|-------|-------|-------|
| `BottomBar` | 26 dp | Bottom bar (phone) |
| `Sheet` | 28 dp | Modal sheets |
| `Video` | 20 dp | Video |
| `Row` | 16 dp | List rows |
| `Button` | 16 dp | Buttons |
| `Search` | 14 dp | Search fields |
| `MenuItem` | 13 dp | Menu items |
| `Pill` | 13 dp | Top cluster pills |
| `Tool` | 12 dp | Tool buttons |
| `Poster` | 12 dp | Posters (2:3) |
| `Still` | 12 dp | Stills (16:9) |
| `SettingIcon` | 11 dp | Settings icons |
| `Plate` | 9 dp | Plates |
| `Tag` | 5 dp | Chips/tags |

### 2.3 Typography
*Source: `StageTokens.kt` lines 160–174 (`stageText`) + component usage*

| Context | Size | Weight | Letter-Spacing | LineHeight | Colour | Component |
|---------|------|--------|----------------|------------|--------|-----------|
| Hero eyebrow | 12.5 sp | 700 | — | — | accent | `StageEyebrow` |
| Hero title (fallback text) | 40 sp | 800 | -1.2em/40 | 1.05 | text | `TrendingHero` |
| Hero title (logo) | — | — | — | — | — | `StageTitleArt` 260×76 dp |
| Row title (TrendingPosters) | 32 sp | 800 | -1em/32 | 1.1 | text | `TrendingPosters` |
| Section heading ("Keep watching") | 17 sp | 800 | — | — | text | `StageSectionHead` |
| Hero meta ("2026 · … · ★ 7.7") | 13 sp | 600 | — | — | muted | `HeroMeta` |
| Rating | — | — | — | — | `#FFCC4D` | `HeroMeta` |
| Hero synopsis | 13 sp | 500 | — | 1.5 | body | `TrendingHero` |
| Card title | 11.5 sp | 600 (700 selected) | — | — | muted / text | `StagePoster` / `StageStill` |
| Card caption ("54 min left") | 10.5 sp | 600 | — | — | dim | `StagePoster` / `StageStill` |
| Section label (upper case) | 10.5 sp | 800 | +0.12em | — | dim | `StageLabel` |
| Button | 14 sp | 700 | — | — | text / onAccent | `StageButton` |
| Small button | 12.5 sp | 700 | — | — | — | `StageButton` |
| Menu item (sheet) | 14.5 sp | 600 | — | — | item / accent | `StageMenuItem` |
| Sheet title | 18 sp | 800 | — | — | text | `StageSheetHeader` |
| Sheet subtitle | 12 sp | 500 | — | — | muted | `StageSheetHeader` |
| Tag chip | 9.5 sp | 800 | +0.05em | — | tagText | `StageTag` |
| Rating chip on poster | 10.5 sp | 800 | — | 1.0 | White | `StageRatingChip` |
| Bottom bar label (phone) | 10.5 sp | 700 | — | 1.0 | navText / accent | `StageNavBar` |
| Page title | 28 sp | 800 | -0.6em/28 | 1.05 | text | `StagePageHeader` (autoSize 13–28 sp) |
| Hero title in header | 22 sp | 800 | — | 1.2 | text | `HomeHeadingText` |
| Hero eyebrow in header | 12.5 sp | 700 | — | — | accent | `StageEyebrow` |

### 2.4 Component Dimensions
*Source: `StageControls.kt`, `StageMedia.kt`, `StageChrome.kt`, `TrendingHero.kt`*

| Component | Width | Height | Radius | Source |
|-----------|-------|--------|--------|--------|
| Rail (tablet) | 58 dp | — (fills vertical) | 29 dp | `StageRail` |
| Rail item | 40 dp | 40 dp | 14 dp | `StageRail.Item` |
| Rail icon | 19 dp | 19 dp | — | `StageRail.Item` |
| Brand mark on rail | 30 dp | 30 dp | — | `BrandMark` |
| Bottom bar (phone) | — | 64 dp (labels) / 56 dp (icons) | 26 dp | `StageNavBar` |
| Bottom bar item | 64 dp | 52 dp | 18 dp | `StageNavBar` |
| Button (primary/secondary) | — (content) | 44 dp | 16 dp | `StageButton` |
| Small button | — | 34 dp | 12 dp | `StageButton` |
| Button icon | 16 dp | 16 dp | — | `StageButton` |
| Button horizontal padding (text) | 18 dp each side | — | — | `StageButton` |
| Pill | — | 36 dp | 13 dp | `StagePill` |
| Pill icon-only (square) | 36 dp | 36 dp | 13 dp | `StagePill` |
| Pill icon | 15 dp | 15 dp | — | `StagePill` |
| Pill square icon | 17 dp | 17 dp | — | `StagePill` |
| Tool | — | 34 dp | 12 dp | `StageTool` |
| Tool icon | 14 dp | 14 dp | — | `StageTool` |
| Tag chip | — | — | 5 dp | `StageTag` |
| Tag padding | 5 dp horiz / 2 dp vert | — | — | `StageTag` |
| Tag icon | 13 dp | 13 dp | — | `StageTag` |
| Rating chip (poster) | — | 20 dp | 7 dp | `StageRatingChip` |
| Rating chip padding | 6 dp horiz | — | — | `StageRatingChip` |
| Rating star | 10 dp | 10 dp | — | `StageRatingChip` |
| Poster (`.pc`) | 104 dp | 2:3 aspect (≈156 dp) | 12 dp | `StagePoster` / `PosterWidth` |
| Still (`.still`) | — (container width) | 16:9 aspect | 12 dp | `StageStill` |
| Cast photo | 46 dp | 46 dp (circle) | circle | `StageCastRow` |
| Cast photo border | — | 1.5 dp | circle | `StageCastRow` |
| Cast column | 56 dp | — | 12 dp between columns | `StageCastRow` |
| Watch progress (bottom bar) | parent width | 4 dp | — | `WatchProgress` |
| Watch progress background | black @ 0.5 | — | — | `WatchProgress` |
| Selection bar (`.selbar`) | 3 dp | — | 2 dp | `stageSelectedBar` |
| Selection bar inset | 12 dp top/bottom | — | — | `stageSelectedBar` |
| Header padding | 16 dp sides | 12 dp top | — | `StagePageHeader` |
| Page title | autoSize | 1 line | — | `StagePageHeader` (13–28 sp) |
| Hero title in header | — | — | — | `HomeHeadingText` (22 sp) |
| **Hero backdrop** | **full width** | **470 dp** | — | `HomeBackdrop` |
| **Backdrop alignment** | **62% X / 30% Y** (`BiasAlignment(0.24, -0.4)`) | — | — | `HomeBackdrop` |
| **Backdrop mask** | **0→55% black, 55%→0 transparent** | **top 30%** | — | `HomeBackdrop` |
| **Backdrop wash** | **`wash` @ 0.55** | **0→30%** | — | `HomeBackdrop` |
| Hero auto-advance | 10,000 ms | — | — | `INTERVAL_MS` |
| Hero swipe slop | 60 px | — | — | `SWIPE_SLOP_PX` |
| Wordmark | variable | height = width × 182/988 | — | `Wordmark` |

### 2.5 Button States (StageButton)
*Source: `StageControls.kt` lines 89–165*

| State | Fill | Text/Icon Colour | Shadow |
|-------|------|------------------|--------|
| Idle (secondary) | `ink` @ 0.08 | `text` | none |
| Pressed (secondary) | `accent` | `onAccent` | none |
| Primary (idle) | `accent` | `onAccent` | glow `accent` @ 0.4, 24 dp blur, 8 dp dy (dark) |
| Primary (pressed) | `accent` | `onAccent` | glow |
| Danger | `danger` | `danger` | none |
| Plain | Transparent | `text` | none |
| Disabled | all @ alpha 0.45 | — | — |

### 2.6 Selection & Focus States

| Element | Selected / Active | Focus / Pressed |
|---------|-------------------|-----------------|
| Rail item | bg `accent` @ 0.14, icon in `accent` | — |
| Bottom bar current item | bg `accent` @ 0.14, icon `accent`, dot `accent` 5 dp below with 8 dp glow | — |
| Selected poster | outer ring `accent` @ 0.3 (3 dp) + focus ring `accent.focus` (2 dp), shadow `accent` @ 0.3 (34 dp blur, 14 dy), title `text`, weight 700 | — |
| Selected row (`.selbar`) | bar `accent` 3 dp left, 12 dp inset top/bottom, glow `accent` 8 dp | — |
| Focused row (`.fx`) | sweep `accent` (0.3 → 0.12), inner ring 1.5 dp `accent.focus`, glow `accent` @ 0.22 (24 dp blur) | — |
| Selected segmented | white bg with shadow (dark) or `ink` @ 0.14 (light), radius 9 dp, text `text` | — |
| Switch on | bg `accent`, white animated knob (19 dp vs 3 dp off) | — |

### 2.7 Gradients, Image & Crop

| Item | Specification |
|------|---------------|
| Hero backdrop | `ContentScale.Crop` (WPF: `Stretch=UniformToFill`), alignment `BiasAlignment(0.24, -0.4)` (62%/30%) |
| Backdrop mask (dark) | Vertical gradient: 0→black, 0.55→black, 1→transparent |
| Backdrop wash | Vertical gradient: 0→`wash` @ 0.55, 0.3→`wash` @ 0 |
| Poster / Still | `ContentScale.Crop`, background `cardSolid` before image loads |
| Hero title (logo) | `ContentScale.Fit`, alignment start-center |
| Page background (dark) | Vertical gradient: 0→0xFF0B1216, 0.55→0xFF06090B, 1→0xFF070A10 |
| Page glows | 3 squashed radial ellipses: accent (top-left), amber, blue |
| Glass (chrome) | blur 22 dp, saturate 150%, tint `glassTint` @ 0.55+0.45×opacity, white highlight 1 dp top, border `ink` 1 dp, shadow 0 16 40 @ 0.45 |
| Watched episode filter | saturate 0.55 × brightness 0.72 |
| Rating chip | bg RGB(8,12,14) @ 0.92, radius 7 dp, star `RatingGold`, white text |

---

## 3. Home Component Hierarchy (Specification for WPF)

```
Window (2560×1600 px physical / 1280×800 dp logical)
├── AdaptiveShell (frame)
│   ├── Navigation Rail (left, fixed on tablet)
│   │   ├── App Mark (BrandMark, 30 dp)
│   │   ├── Search
│   │   ├── Home (selected)
│   │   ├── Live TV
│   │   ├── Sports
│   │   ├── TV Guide
│   │   ├── Movies
│   │   ├── Series
│   │   ├── Downloads
│   │   ├── More
│   │   └── Profile Avatar (bottom, 32 dp)
│   │   Style: floating glass column, 58 dp wide, radius 29 dp,
│   │           12 dp from left edge, vertically centered,
│   │           items 40×40 dp radius 14 dp, spaced 3 dp
│   │
│   ├── Content Area (LazyColumn / ScrollViewer, fills remainder)
│   │   ├── Hero (full width, over backdrop)
│   │   │   ├── Backdrop (drawn by shell behind header)
│   │   │   │   └── AsyncImage, Crop, alignment 62%/30%, height 470 dp
│   │   │   │       + mask gradient 55%→0 top 30%
│   │   │   │       + wash `wash` @ 0.55
│   │   │   │   ├── Eyebrow (StageEyebrow): trend icon + "#N in Trending · Movies", 12.5/700, accent
│   │   │   │   ├── Title: TMDB logo (StageTitleArt, 260×76 dp, Fit) OR text 40/800 lineHeight 1.05
│   │   │   │   ├── Meta: "2026 · Genres · duration · ★ 7.7" (13/600 muted, rating in RatingGold)
│   │   │   │   ├── Synopsis: up to 3 lines (13/500 body, lineHeight 1.5)
│   │   │   │   ├── Buttons (row): Play (PRIMARY teal), Trailer (shortens if no fit), Versions N (always), More Details (Info), Favorite (heart)
│   │   │   │   │     → Wrap logic: measure text; Trailer shortens; ⓘ and ♥ always fit
│   │   │   │   ├── Pager dots: 12 dp inactive, 22 dp active in accent, radius 2 dp, spaced 5 dp
│   │   │   │   └── Auto-advance 10 s, paused on touch / menu open
│   │   │   └── Horizontal swipe (slop 60 px) changes title
│   │   │
│   │   ├── Keep watching (StageSectionHead "Keep watching 4")
│   │   │   └── Horizontal row of StageStill (16:9, radius 12 dp)
│   │   │       ├── 16:9 image + WatchProgress (4 dp, black @ 0.5 + accent)
│   │   │       ├── Title (11.5/600 muted)
│   │   │       └── Caption ("54 min left" / "Last watched X ago")
│   │   │
│   │   ├── Favorite movies (StageSectionHead "Favorite movies 1")
│   │   │   └── Horizontal row of StagePoster (2:3, 104 dp wide, radius 12 dp)
│   │   │       ├── 2:3 image + rating chip (top-left) + mark/watched (top-right)
│   │   │       └── Title (11.5/600 muted)
│   │   │
│   │   ├── Favorite series (StageSectionHead "Favorite series 1")
│   │   │   └── Horizontal row of StagePoster (2:3, 104 dp)
│   │   │       └── "Oxen (2023)" + chip ★ 7.0
│   │   │
│   │   └── Continue watching movies (StageSectionHead "Continue watching movies 1")
│   │       └── Horizontal row of StageStill (16:9)
│   │           └── "Wicker [PT]" + progress
│   │
│   └── Top Bar / Header
│       ├── Playlist pill ("Wicker [PT]", play icon)
│       ├── Cast ("Disconnected")
│       ├── Notifications
│       └── More ("R")
│       Style: StagePageHeader + ShellCluster; padding 16 dp sides, 12 dp top
│
└── Overlay (when open)
    └── MobileBottomSheet (radius 28 dp, glass)
        ├── StageSheetHeader (title 18/800, subtitle 12/500, leader image 34×50 or 44×32)
        ├── StageGroupLabel (WATCH / LIBRARY / DETAILS)
        ├── StageMenuItem (46 dp, icon 18 dp, label 14.5/600)
        └── Info content (poster 70×105 dp, title 19/800, meta, tags, synopsis, cast, "why")
```

**Fixed dimensions:** radii (StageRadii), font sizes (sp), internal component padding, button/pill/tool heights, poster (2:3) and still (16:9) ratios, poster width 104 dp, backdrop height 470 dp, rail/bottom bar dimensions.

**Adaptive dimensions:** content area width (fills window), hero button wrap (measures text), page title autoSize (13–28 sp), LazyRow/LazyColumn (scrollable), card widths (fixed for posters, 16:9 with container width for stills), pager dots centered.

**Responsive behaviour:** Hero measures text width to decide if Trailer shortens or disappears; Versions count never disappears; ⓘ and ♥ always fit. Rail is fixed on tablet (no phone compact mode). Bottom bar is phone-specific; tablet uses vertical rail.

---

## 4. WPF Layout Recommendations (Proposals — Pending Visual Verification)

*Technically-founded recommendations from `wpf-parity-spec.md`. Marked as proposals; not yet visually verified.*

| Android Element | Recommended WPF Control | Notes |
|-----------------|-------------------------|-------|
| Vertical rail | `DockPanel` left + `ItemsControl` with vertical `StackPanel` | Fixed width 58 dp (≈34.8 DIP); items 40×40 dp; radius 29 dp container; glass via `BlurEffect` + `OpacityMask` |
| Hero backdrop | `Image` with `Stretch=UniformToFill` + `Rectangle` with vertical `OpacityMask` gradient | Height 470 dp (≈282 DIP); alignment 62%/30% via `Clip` or `RenderTransform` |
| Hero content | `StackPanel` over backdrop | Padding 18 dp sides; buttons in `WrapPanel` or `DockPanel` with text measurement |
| Keep watching / Favorite rows | `ScrollViewer` horizontal + `ItemsControl` with horizontal `StackPanel` | Cards 104 dp (posters) or 16:9 (stills); radius 12 dp; `DropShadowEffect` |
| Watch progress | `Rectangle` inside `Border` 4 dp | Background black @ 0.5, fill accent proportional |
| Pager dots | `ItemsControl` with `Ellipse` 12 dp / 22 dp active | Spacing 5 dp; active in accent |
| Hero buttons | `Button` with custom `ControlTemplate` | Primary: accent bg, white text, glow; secondary: ink @ 0.08, text `text` |
| Rating chip | `Border` 20 dp height, radius 7 dp | Background RGB(8,12,14) @ 0.92; star + white text |
| Glass panel | `Border` with `BlurEffect` + `OpacityMask` | Tint `glassTint` @ 0.55; highlight 1 dp; border 1 dp; shadow 0 16 40 |
| Bottom bar (phone) | `DockPanel` bottom + `ItemsControl` | 64 dp height, radius 26 dp, items 64×52 dp radius 18 dp |

**Visual effects to port:**
- `stageShadow`: `DropShadowEffect` with `BlurRadius`, `ShadowDepth`, `Direction=270°` (positive dy = down), `Color`.
- `stageFx` (focus): horizontal gradient accent (0.3 → 0.12) + inner ring + `DropShadowEffect` accent @ 0.22.
- `stageSelectedBar`: `Rectangle` 3 dp accent left with `DropShadowEffect` accent 8 dp.
- Glass: `BlurEffect(Radius=22)` + `OpacityMask` + `Border` with `Background=tint` + `BorderBrush=rim` + `DropShadowEffect`.

---

## 5. Desktop-Specific Adaptations

| Item | Android (tablet) | WPF (desktop) Recommended |
|------|------------------|---------------------------|
| Navigation | Fixed vertical rail left | Keep vertical rail (natural on desktop); no bottom bar |
| Hero | Full width over backdrop | Keep full width; backdrop drawn by shell behind header |
| Hero buttons | Row with wrap; Trailer shortens | `WrapPanel` or text measurement; Trailer shortens/disappears |
| Cards | Horizontal scrollable rows | `ScrollViewer` horizontal; posters 104 dp fixed, stills 16:9 |
| Backdrop | 470 dp height, crop 62%/30% | Keep height and crop; shell draws behind header |
| Fonts | sp (12–40 sp) | Convert sp to WPF px (1 sp ≈ 0.75 px at 96 DPI); respect system DPI |
| Hero auto-advance | 10 s, paused on touch | Keep; pause when mouse over hero |
| Glass | BlurEffect + tint | Available in WPF via `BlurEffect`; consider perf on integrated GPUs |
| Rail compact mode | Does not exist (fixed on tablet) | Acceptable adaptation: icon-only below 1100 DIP (desktop resizable) |
| Lateral detail panel (`LowerDetailPanel`) | Does not exist | Desktop has spare width; no Android equivalent but no conflict |
| Hero side panel (`HeroSidePanel`) | Does not exist | Same rationale as above |
| Search in header | Does not exist on Android Home | Desktop pattern; does not harm hero/content parity |

---

## 6. Validation Criteria

| Criterion | Expected Value | How to Validate |
|-----------|----------------|-----------------|
| Dark palette | `text`=0xFFF1F5F3, `muted`=0xFFA7B3AE, `ink`=#FFFFFFFF, `cardSolid`=0xFF111A1E | Compare rendered colours vs. spec |
| Radii | Poster/still 12 dp, button 16 dp, pill 13 dp, sheet 28 dp | Measure rounded corners in screenshots |
| Hero typography | Title 40 sp / 800, meta 13 sp / 600, synopsis 13 sp / 500 lineHeight 1.5 | Compare text sizes vs. Android |
| Poster | 2:3 aspect, 104 dp width, radius 12 dp | Verify card proportions and width |
| Still | 16:9 aspect, radius 12 dp, watch progress 4 dp | Verify proportions and progress bar |
| Rail | 58 dp width, 40 dp items, radius 29 dp | Measure rail width and spacing |
| Backdrop | 470 dp height, alignment 62%/30% | Verify height and background image crop |
| Hero auto-advance | 10 s between titles | Time automatic transition |
| Auto-hide HUD (player) | 3 s no interaction | Time controls disappearance |
| Primary button | Accent bg, onAccent text, glow | Verify bg colour and glow presence |
| Rating | Gold `#FFCC4D` | Verify rating chip colour |
| Bottom bar (phone) | 64 dp / 56 dp, radius 26 dp | Not applicable to tablet (uses rail) |

---

## 7. Remaining Uncertainties

- **Tail below "Continue watching movies":** confirmed empty after 3 scrolls no change, but LazyColumn may load more items dynamically beyond visible area.
- **Player sheets** (VOLUME, BRIGHTNESS, SUBTITLES, AUDIO, ASPECT, QUALITY, SPEED, INFO, CHANNELS, CATCHUP, SLEEP_TIMER): not opened this session; UI behaviour not inspected.
- **Mini player / Picture-in-Picture:** not tested.
- **Cast:** was "Disconnected"; not tested.
- **Live TV / catchup / timeshift:** not tested (Wicker is VOD).
- **Official Windows commit SHA:** not confirmed that `04db02b...` is the reference commit for Windows.
- **BiasAlignment(0.24, -0.4) vs centered crop:** Android uses 62%/30% bias; WPF currently uses centered. Determine if this creates meaningful visual difference (V-01 PASS confirmed no meaningful difference for current assets).

---

*This specification derives from `docs/ui-reference/android-tablet/home/wpf-parity-spec.md` and `windows-comparison.md`. Proposals in section 4 are technically-founded but not yet visually verified. Do not treat proposals as requirements until validated by multimodal review.*