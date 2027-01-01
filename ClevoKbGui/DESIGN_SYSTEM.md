# PackagedCocoa Design System

**This document is the single source of truth for every UI value in PackagedCocoa.**
Every number below was captured from a real source — nothing is estimated from memory.
When a future request doesn't specify a value, use the number documented here instead of
inventing one. New pages/controls MUST be built from `Themes/Chips.xaml` (the shared
dictionary) — no per-page style definitions.

**Enforcement (Nov 18):** page chrome is delivered ONLY by `Controls/PageShell`. A page
cannot set its own margin/max-width/spacing; the shell reads them from the scaffold
tokens in Chips.xaml, so content edges are identical on every page by construction.
`Test\Build\Tools\Verify-PageAlignment.ps1` asserts this with UI Automation and must
PASS (both window sizes) before any UI change is called done.

## Sources (provenance codes used below)

| Code | Source |
|---|---|
| **[S1]** | UWPSpy live inspection of Windows 11 Settings (`SystemSettings.exe`, Power & battery page, window client 1054×669 @100%) — element bounds (Rectangle fields) and properties (Detailed attributes) |
| **[S2]** | CommunityToolkit.WinUI.Controls source — `SettingsCard.xaml` / `SettingsExpander.xaml` defaults (the toolkit controls are structural clones of SystemSettings' internal `SettingsExpander`/`EntityItem`, confirmed via UWPSpy tree: `TitleContent` / `SubtitleContent` / `IconContentPresenter` / `ExpanderToggleButton-ChevronButton` all present) |
| **[S3]** | WinUI Gallery → Design → Typography (Windows App SDK 2.5 sample app, live): "Segoe UI Variable; Regular weight for most text, Semibold for titles; minimum 12px Regular, 14px Semibold" |
| **[S4]** | Fluent type ramp (WinUI documented constants) |
| **[S5]** | Settings screenshot pixel-measurement (battery icon, breadcrumb) |
| **[S6]** | Segoe Fluent Icons glyph list (learn.microsoft.com windows/apps/design/style/segoe-ui-symbol-font) |

## 1. Page scaffold (real resources in Chips.xaml — consumed only via PageShell)

| Resource (Chips.xaml key) | Value | Source |
|---|---|---|
| `PageContentMargin` (Thickness) | **24** all sides | Settings measures 26px content left margin [S1]; 24 keeps NavigationView's own content inset consistent. Committed: 24. |
| `PageContentMaxWidth` (Double) | **1080 — ONE value for every page** | Uniform width is what makes left AND right content edges identical across pages (Settings/About formerly used 760 and centred to a different column — the Nov 18 alignment defect). Settings constrains its content column [S1: content 728 wide inside 1054 client]. |
| `SectionSpacing` (Double) | **20** — gap between page sections; also title → first section | PackagedCocoa mockups; larger than card gap by design. |
| `SectionLabelGap` (Double) | **8** — section header → its content | mockup + visual rhythm. |
| `CardGap` (Double) | **4** — card → card | [S1] pixel-measure between Settings stacked cards (NOT 6 — earlier assumption corrected by measurement) |
| `ChipGap` (Double) | **6** — chip/WrapPanel gap | PackagedCocoa mockup rule "6px chip distance" (authoritative over the earlier 4). |
| `SliderMinWidth` (Double) | **220** | consistent slider width across all pages. |

Page structure — the only allowed form:

```xaml
<controls:PageShell Title="…">
    <controls:PageShell.PageContent>
        <StackPanel Spacing="{StaticResource SectionSpacing}">
            <!-- sections; a headed section = StackPanel Spacing=SectionLabelGap
                 with SectionHeaderTextBlockStyle first; cards inside use CardGap -->
        </StackPanel>
    </controls:PageShell.PageContent>
</controls:PageShell>
```

Mechanics (Nov 18, proven against a ScrollContentPresenter re-arrange bug): the shell's
ScrollViewer runs with `HorizontalScrollBarVisibility="Disabled"` and the root
`PageRootPanel` (a StackPanel subclass) decides its own width in `MeasureOverride` —
exactly `min(viewport, PageContentMaxWidth)`, with children re-measured to fill it.
A `Stretch`+`MaxWidth` panel or a code-set `Width` both silently mis-arrange on this
Insider build; the MeasureOverride form is the only verified-stable one. Do not "simplify"
it back.

Page title = `PageTitleTextBlockStyle` inside the shell (the shell resets its bottom
margin; title → content gap is `SectionSpacing`). Paired header+content columns use a
Grid with `RowSpacing={SectionLabelGap}`. The shell's inner StackPanel carries
`AutomationProperties.AutomationId="PageContentRoot"` and publishes its layout-engine
geometry to `%LocalAppData%\ClevoKb\layout-feed.log` — the anchor and data source of
`Test\Build\Tools\Verify-PageAlignment.ps1` (this Insider build's UIA BoundingRectangle
marshaling returns corrupted values for panel elements, so the check asserts on the
layout engine's own numbers while UIA drives navigation and element existence).

Title bar (Nov 18, WinUI-Gallery `WinUIGallery/MainWindow.xaml` pattern): the shell uses
the **`TitleBar` control** (`ExtendsContentIntoTitleBar=true` + `SetTitleBar(titleBar)` +
`PreferredHeightOption=Tall`) with `IsBackButtonVisible="{x:Bind CanGoBack, Mode=OneWay}"`.
`CanGoBack` is the shell's real back state (`_navHistory.Count > 0`, INPC) — NOT
`PageHost.CanGoBack`, which is permanently false because the Frame journal is cleared
per navigation by design. The NavigationView's pane back button is `Collapsed`; the
mouse XButton1 button navigates back (Gallery `RootGrid_PointerPressed` pattern).

Scroll reset: every top-level navigation calls `PageShell.ScrollToTop()`
(`MainWindow.NavigateToPage` → shell). Pages are `NavigationCacheMode=Enabled`, so
without this a revisit restores the stale scroll offset. Verified Nov 18 via the
scroll → navigate away → navigate back → offset==0 check.

## 2. Card recipe (use the toolkit control or the shared style — do not hand-compose)

| Token | Value | Source |
|---|---|---|
| Card padding | **16** all sides | [S2] `SettingsCardPadding = 16,16,16,16` |
| Card MinHeight | **68** | [S2] `SettingsCardMinHeight = 68` |
| Card corner radius | **4** | [S2] `ControlCornerRadius` (= 4) |
| Section card radius | **8** | app card look (`SectionCard` / `MetricCard`) |
| Card background | `LayerFillColorDefaultBrush` over the page | [S2] border table + Settings visual |
| Card border | **1** `CardStrokeColorDefaultBrush` | [S2] `SettingsCardBorderThickness = 1` |
| Card → card gap (vertical) | **4** (`CardGap`) | [S1] |
| Card group (expander) child gap | **0** — children stack with a 1px divider (`0,1,0,0` border) | [S2] `SettingsExpanderItemBorderThickness` |
| Section → section gap | **20** (`SectionSpacing`) | app page rhythm; measured Home/Effects |
| Section label → content gap | **8** (`SectionLabelGap`) | app page rhythm; measured Home |
| Page content padding | **24** (`PageContentMargin`) | app page rhythm |

Settings-style rows ARE `tk:SettingsCard` / `tk:SettingsExpander`. Page-level group
cards (Overview, Profiles, preview frames…) use the shared **`SectionCard`** style —
never re-declare `CornerRadius + Background + Border + Padding` inline.

**Adaptive grids must not use `RowSpacing` for the label gap (Nov 27).**
`Grid.RowSpacing` is paid between a populated row and an *empty* one, so a grid
that collapses a row per breakpoint grows a phantom gap: measured **8px** under
Home `UsageRoot` (row 2 is the collapsed compact overview) and **16px** under
`TilesRoot` (rows 2/3 are the small-mode stack), and **20px** under Effects
`BodyGrid` (row 1 is narrow-only). Those grids now keep `RowSpacing="0"`; the 8px
label gap is an explicit header margin (Home, set per breakpoint in
`ApplyAdaptiveState`), and Effects sets `BodyGrid.RowSpacing = SectionSpacing`
only in the stacked branch (`Page_SizeChanged`). Verified at 1315×800: Home
System Usage card bottom 632 → Profiles glyph 652 (**20px**), compact overview
card bottom 266.5 → System Usage glyph 286 (**19.5px**), small stacked Profiles
card → Keyboard Functions header (**22px** incl. borders = 20). Effects page
bottom now ends at the standard **24px** padding.

The gap contract is: **4px card→card** (including a section card to a
`SettingsExpander`), **8px header→content**, and **20px only before a section
header** (card→next header, title→first section). The 20px is not a card gap.
The 4px is the Settings page reference — WinUI-Gallery
`Pages/SettingsPage.xaml:11` defines `SettingsCardSpacing = 4` and line 41 puts
every card in one `StackPanel Spacing=4`. Card→card gaps that were still 20px
are now 4px: Home tiles card → Fan expander (**5px** incl. border = 4), Effects
preview card → Enable expander (**5px** = 4), VIA tab content → Layout options
card (**4px**), External Lightning expander → Sync card (**5px** = 4), External
Preview Load JSON → preview card (**4px**). External Lightning's `Effects` label
and the External Preview label group use `SectionLabelGap` (8); the Preview
group was hardcoded 12.

## 3. Typography (Segoe UI Variable)

| Role | Style | Size/weight | Source |
|---|---|---|---|
| Page title | `TitleTextBlockStyle` semantics | **28 SemiBold** | [S4] Title ramp; [S1] Settings breadcrumb ≈26px SemiBold |
| Section header (Overview / Profiles / …) | `SectionHeaderTextBlockStyle` | **16 SemiBold** | [S3] gallery sample section headings; between Body and Subtitle — no ramp step exists at 16, this is the app's committed section role |
| Card title / row label | `BodyTextBlockStyle` (or card Header) | **14 Regular** | [S2] `ControlContentThemeFontSize` = 14 |
| Emphasised card title | `BodyStrongTextBlockStyle` | **14 SemiBold** | [S3] "Semibold for titles", 14 min |
| Metric-card title (GPU/CPU/Fan/Memory & Storage) | `SectionHeaderTextBlockStyle` | **16 SemiBold** | mockup Home.png pixel-measured Nov 18: title cap-height 11–12px ≈ 16px font, ink maxLum 255 (white) vs row text ≈170 (gray) — titles share the section-header slot |
| Metric row text (labels AND values) | `BodyTextBlockStyle` + `TextFillColorSecondaryBrush` | **14 Regular, gray** | mockup Home.png: label and value ink measure identical (avg 153.7 vs 156.7, max 172 vs 169) — rows are uniformly gray, only the title pops white |
| Secondary / caption / subtext | `CaptionTextBlockStyle` + `TextFillColorSecondaryBrush` | **12 Regular** | [S2] `SettingsCardDescriptionFontSize = 12` |
| Tray flyout text (app name, tabs, titles, status, labels, chips) | `FlyoutMetrics` (`TrayFlyoutWindow.Lap`/`.Kb`) | **12 Regular** (SemiBold: app name, active tab, section titles) | Action Center 1:1 reference measured live (f5dca25); both pages |
| Hero numeral (battery %) | explicit | **52 SemiBold** | [S5] Settings power page numeral measured ≈46–52px; committed 52 |
| Minimum text size | — | **12px** — nothing smaller, ever | [S3] (keycaps were 11 — corrected Nov 18) |

Weight rule [S3]: Regular for body, SemiBold for titles. Never SemiBold body, never
larger-than-28 titles.

## 4. Expander / reveal (the real control only)

**All expandable groups use `tk:SettingsExpander` (CommunityToolkit) with children in
explicit `<tk:SettingsExpander.Items>`.** Hand-rolled Grid+Border expand/collapse with
Visibility toggles is forbidden — it loses the native animation. All six sections
(Enable backlight, Effect Tune, FlexiCharge, Battery Health, Fan mode, Sync) share this
one control, so all animate identically (0.333 s expand / 0.2+0.167 s collapse).

| Token | Value | Source |
|---|---|---|
| Expand animation | **0.333 s**, KeySpline `(0,0,0,1)` | [S2] SettingsExpanderExpanderStyle |
| Collapse animation | **0.2 s** collapse + 0.167 s slide, KeySpline `(1,1,0,1)` | [S2] |
| Chevron | `AnimatedIcon` (`AnimatedChevronUpDownSmallVisualSource`) **16×16** inside a **32×32** button, margin 0,0,8,0 — built into the control | [S2] |
| Expander header padding | 16,16,4,16 | [S2] `SettingsExpanderHeaderPadding` |
| Child card padding | 58,8,44,8 (clickable rows 58,8,16,8) — the control applies it | [S2] `SettingsExpanderItemPadding` |
| Header icon | 20 max (same as card) | [S2] |

**Never flip `Visibility` on an expander child after the expander has been expanded**
(Nov 18 root cause of the "empty bordered box" under Battery Health): the toolkit
expander computes its content-region geometry at expand time and does not re-measure
when an `ItemsRepeater` item resizes, leaving a stale empty strip. Contextual children
stay laid out and use `IsEnabled` instead (Battery Health placeholder caption replaced
when the report renders; Fan-mode curve card disabled outside Custom mode).

**Right-side header controls go in the native `<tk:SettingsExpander.Content>` slot —
never in a custom `Header` Grid.** (Nov 18, measured.) The toolkit's Header presenter
arranges its child at the child's natural hug width whenever that fits, so a
`Grid [*|Auto]` header hugs its text and any Auto-column controls (segments, toggles,
buttons) land mid-card with dead space to the right — measured: FlexiCharge chips
ended 394px left of the card edge; the backlight toggle landed right after the
header text at x≈570. `HorizontalAlignment="Stretch"` on that Grid does NOT fix it
(presenter hugs the child). The `.Content` slot right-aligns against the chevron by
template (WinUI-Gallery `WinUIGallery/Pages/SettingsPage.xaml` "Sound" expander
pattern), and within-chip text stays centered by the chip templates (measured
leftGap=rightGap). Converted Nov 18: Fan mode, FlexiCharge, Battery Health,
Enable backlight, Effect Tune, Sync (6 sites). **Multi-line-description caveat
(Nov 19):** when the header description wraps, the Content presenter still
mis-places (the Effect Tune reset orphaned below the header) — put such controls
in the first child row instead (the Audio-band card hosts the reset right of its
pill row). A **full-width child row** (e.g. the audio-band pill row) is a
`tk:SettingsCard` with `ContentAlignment="Left"` and no header — `.Items` children
MUST be SettingsCards (the toolkit's ItemsRepeater_ElementPrepared casts them; a
plain Border child throws in measure, verified Nov 19). The Effect colors swatch
card is unified with the Recent colors reference (SectionCard wrapper, 48px
swatches, ChipGap WrapPanel, no caption) and the color picker is
`HorizontalAlignment=Left` — it hug-sizes and centered itself 84px right of the
content edge (measured Nov 19; the mockup has it flush at the content edge).

Known Insider-SDK constraints (documented Nov 17): 2+ *implicit* children crash the
XamlCompiler — always use explicit `.Items`; a `ComboBox` or `Button.Flyout` inside `.Items`
children crashes pass2 — pickers inside expander children must use Slider/NumberBox-class
controls (flagged deviation from dropdown mockup).

## 5. Icons

| Rule | Value |
|---|---|
| Source | **Segoe Fluent Icons via `FontIcon` only** — one FontFamily, no mixed image icons |
| Chip / section icon | **20** ([S2] `SettingsCardHeaderIconMaxSize`), `Foreground=TextFillColorSecondaryBrush`, style `CardIcon` |
| Inline / action icon (reset, add, remove) | **14** ([S2] action-icon class), style `InlineIcon` — never an inline `FontSize="14"` |
| Tray flyout icon glyphs | **16** on both pages for section, tile and footer icons (`FlyoutSectionIcon*`) — Action Center 1:1 reference measured live (f5dca25); slider-row icons (`FlyoutSliderIcon`) stay on the compact pre-f5dca25 sizes: **14.26** px (Laptop) / **14** px (Keyboards) in **21.94** / **22** px rows, brightness glyph **E706** |
| Chevron | 12 (or the control's built-in AnimatedIcon) |
| Glyph palette (approved set) | navigation E80F/E790/E945/E765/E713/E946; state E895 sync, E862 charging, E945 bolt, EB51 heart, E88E plug/USB, E8BE leaf, E708 moon, E7E8 power-off, EC4A speed, E9E9 equalizer, EA8F bell, EA80 lightbulb; actions E777 reset, E710 add, E738 remove, E73E check, E74D filter, E706 brightness (OSD pills / tray OSD item / flyout brightness slider), E72C refresh, E711 stop, E768 boot, E8C5 export, E8B5 import, E8A7 open, E712 more, E7F8 backdrop, E7E7 close-behavior |
| New icons | must come from [S6] list — no ad-hoc codepoints |

## 6. Chips / segmented buttons / tiles

| Token | Value | Rationale |
|---|---|---|
| Selection pill (effect pickers) | CornerRadius 16, Padding 16,7, unchecked = `ControlFillColorSecondaryBrush` | existing `PillToggleStyle` — matches effect-chip look [mockup]; secondary fill keeps pills visible on dark cards (Nov 18) |
| Mode segments (Automatic/Maximum/…, Maximum/Optimal/…) | CornerRadius **4**, Padding 14,6, MinWidth 100, unchecked = `ControlFillColorSecondaryBrush` | `SegmentToggleStyle` — Settings-mode buttons are rectangular radius-4 [S1 visual]; secondary fill Nov 18 |
| Profile / keycap tiles | CornerRadius **8**, Padding 12,12 (keycap tiles 8,12 so the 9-across row fits at 1002), **NO MinWidth**, **`HorizontalAlignment=Stretch`** | ONE merged **`TileToggleStyle`** for BOTH rows (Nov 18 fix: the old per-row MinWidths 112×4 overflowed the narrower Profiles card and clipped its last tile — measured last-tile right edge 659 = card inner edge 660 after the merge; Stretch still required against the phantom-gap defect) |
| Tile content heights | profile icon row FontSize **20** + `Spacing 8`; keycap image **44×44** + `Spacing 8` — both contents ≈ 50px so the two tile rows share tops/bottoms | Nov 18 baseline alignment fix; 44px keycap images since the Nov 18 white keycap PNGs (ink ≈ 43px, Mockup_Size 2) |
| Keycap glyph theme (Jan 1) | white `kb-*.png` masks on dark; unchecked tiles in the light theme load the black `kb-*-light.png` copy (same alpha), checked tiles keep the white PNG on the accent fill | the raster masks are white-on-transparent and vanished on the light `ControlFillColorDefaultBrush` tile; `HomePage.LoadKbIcon` swaps on `ActualTheme` / `Checked` / `Unchecked` |
| Keyboard Functions row (Jan 1) | CC40's nine home functions in CC40's order (Win key lock, Swap Win-Fn, Fn-key Lock, Touch Pad, Camera, Airplane, Caps Lock, Num Lock, Scr Lock); full-width card, **one row of 9** when window ≥ **920** (`KbOneRowMinWidth`), otherwise **5 + 4** (columns 5-8 collapse, tiles 5-8 move to row 1) | CC40 home row 1:1; the nine labels need the full card width, so Profiles is a full-width row above and the KB card a full-width row below |
| Metric tile rows | `UsageMetricRow` (Grid RowSpacing 6, **Margin 0,2,0,10**): row 0 = name left / value right (`UsageRow`), row 1 = `MetricBar` spanning the full tile width; plain rows use `UsageRow` (**Margin 0,2,0,2**) inside a Spacing=0 stack | mockup Home.png rhythm measured Nov 19: barred text-to-text pitch 36 mockup px (→39.5 ours), plain-row pitch 18 (→20) — bar rows carry MORE room than plain rows, which uniform Spacing cannot express (Nov 19: measured 38 vs 39.5, 22 vs 20) |
| Metric tile padding | 16,14 (`MetricCard`), title → rows gap 12 | mockup Home.png (title ink-bottom → row ink-top 16px; card padding ≈16) |
| Metric tile titles | `TileTitleTextBlockStyle` **16 Regular** (NOT SemiBold) | mockup 'GPU' stems measure 1px at cap 11-12px — SemiBold renders ~2.5px stems (Nov 19) |
| Chip row spacing | **6** horizontal + vertical (`ChipGap`, WrapPanels) | PackagedCocoa mockup "6px chip distance" (authoritative; supersedes the earlier 4) |
| Row label → value gap | **12** | usage rows (`UsageRow` ColumnSpacing) |
| Colour chips (swatches) | 44/48 px, CornerRadius 10 | existing, mockup-matched |

## 7. Battery indicator (literal Windows glyphs — Nov 19 rewrite, corrected Nov 19)

The control renders **real Segoe Fluent Icons battery glyph families** (no drawn
replica). The Nov-19 first mapping was WRONG (E85A read as "bolt", E85B as
"plug") and rendered every charging state as a bolt + EMPTY battery. Corrected
against the official Segoe Fluent Icons glyph list
(learn.microsoft.com/windows/apps/design/style/segoe-fluent-icons-font) plus a
rendered proof sheet of every codepoint (Tools/evidence-2026-11-19-batch3/
b3-glyph-sheet2.png):

| State | Family | Codepoints | Evidence |
|---|---|---|---|
| `OnBattery` / `PluggedIn` / `Low` | Battery0..10 | E850..E859 + **E83F** (10) | decile fill steps |
| `Charging` / `FlexiCharge` | BatteryCharging0..10 | E85A..E862 + **EA93** (10) | bolt **+ the same fill steps** |
| `BatterySaver` | BatterySaver0..10 | E863..E86B + **EA95** (10) | saver badge + fill steps |
| `Low` (≤20%) | foreground = `SystemFillColorCriticalBrush` | | red |

The fill level tracks `Percent` in 10% steps in EVERY state (the earlier mapping
had no fill at all for charging — the user-visible defect). `PluggedIn` has no
dedicated plug-battery family in the font; it uses the on-battery fill steps so
the icon still shows the real charge. Precedence:
BatterySaver > FlexiCharge > Low > Charging > PluggedIn > OnBattery.

Size/alignment (measured): FontSize **60** → glyph ink ≈ 50×33 next to the 52px
numeral (ink 38) — ratio 0.87 ≈ Windows Settings' own hero icon ratio (~0.89);
top margin **13** centers the glyph ink on the numeral cap ink (measured offset
0.5px). UWPSpy note: attaching to SystemSettings works (UWPSpy hosts its inspector
INSIDE the target process — the launcher process exiting after "Spy" is its normal
hand-off, and the spy window is owned by SystemSettings, class `UWPSpy`), but the
launcher repeatedly died mid-session and the Ctrl+D hit-target flow was unreliable,
so the mapping was grounded by the official glyph list + rendered sheets instead.

## 8. Control styles + tokens (the dictionary)

All live in **`Themes/Chips.xaml`** (merged in App.xaml). Per-page style definitions are
forbidden. Current shared set:

- **Scaffold tokens:** `PageContentMargin`, `PageContentMaxWidth`, `SectionSpacing`,
  `SectionLabelGap`, `CardGap`, `ChipGap`, `SliderMinWidth`.
- **Styles:** `PageTitleTextBlockStyle`, `SectionHeaderTextBlockStyle`, `SectionCard`,
  `MetricCard`, `UsageRow`, `KeyCap`, `CardIcon` (20px), `InlineIcon` (14px),
  `PillToggleStyle`, `SegmentToggleStyle`, `TileToggleStyle` (merged Nov 18 —
  replaces `ProfileTileStyle`/`KeyCapTileStyle`), `UsageMetricRow`,
  `GhostIconButton`, `ChipButtonStyle`, `MetricBar`, `FlyoutCard`, `FlyoutChipStyle`,
  `FlyoutChipSelectedStyle`, `FlyoutGhostButton` (40x40), `FlyoutSliderStyle`,
  `FlyoutToggleStyle`, `FlyoutTabButtonStyle` / `FlyoutTabButtonCompactStyle`,
  `FlyoutTileStyle`, `FlyoutSegmentStyle`, `TrayMenuPresenterStyle` /
  `TrayMenuItemStyle` / `TraySubItemStyle` / `TrayToggleItemStyle`, plus the
  `Flyout*Icon` / `Flyout*TextStyle` role styles.
- **Flyout brushes** (theme dictionaries in Chips.xaml): `FlyoutOnAccentTextBrush`,
  `FlyoutSliderTrackBrush`, `FlyoutSliderThumbBrush`, `FlyoutFooterTintBrush`
  (#30000000 dark, transparent light), `FlyoutFooterSeparatorBrush` (#40000000
  dark, #1A000000 light).
- **Status brushes:** `StatusSuccessBrush` (#6CCB5F), `StatusWarningBrush` (#E8B430),
  `StatusAttentionBrush` (#E87130) — the only status-dot colors; C# reads them via
  `Application.Current.Resources` (no duplicated FromArgb constants).

Window/root chrome: title bar = `TitleBar` control in the 48px row (back button
bound to the shell's CanGoBack), status strip `Margin 20,7` with top border
`0,1,0,0` CardStroke. Settings page hosts the About/version expander (WinUI-Gallery
SettingsPage pattern); the standalone AboutPage and its nav item were removed Nov 18.

## 9. What this document replaces

Deleted per-page definitions (sweep record): HomePage `MetricCard`/`UsageRow`/`KeyCap`
(→ shared), EffectsPage `ChipButtonStyle` (→ shared), TrayFlyout
`FlyoutCard`/`FlyoutChipStyle`/`FlyoutChipSelectedStyle`/`FlyoutGhostButton` (→ shared),
BatteryPage inline ghost button (→ shared), hand-rolled `ExpanderHeader`/`ExpanderChild`/
`ChipIcon` (→ deleted, real `SettingsExpander`), and every literal Margin/FontSize/
CornerRadius that duplicated these tokens. Nov 18 sweep additionally deleted every
per-page root `ScrollViewer > StackPanel MaxWidth/Spacing/Padding` chrome (→ PageShell),
the per-page hand-composed card Borders (→ `SectionCard`), the per-page inline
`FontSize="14"` action icons (→ `InlineIcon`), and the C# status-color constants
(→ status brushes).

## 10. Documented exemptions (intentional, measured, not drift)

- `Controls/BatteryIndicator.xaml` — §7 replica metrics (they replicate Settings' own
  composition, not the app ramp).
- `Controls/KeyboardPreview.cs` — the key grid is a Viewbox-scaled logical rendering
  (logical key size 1024×264, key text 11 logical px scaled down visually); its
  internals are preview-specific.
- EffectsPage schedule-row compact controls (schedule chip 36×32 radius 8,
  add/reset buttons Padding 8,5) — the schedule row recipe.
- BodyGrid two-column gap 24 and inner panel gap 12 on Effects/External/Home panels —
  panel-internal rhythm, uniform everywhere.
- Tray flyout Action Center scale (sizes from `TrayFlyoutWindow.Lap`/`.Kb`; styles from
  `FlyoutCard`/`FlyoutChipStyle`/`FlyoutGhostButton`/`FlyoutSliderStyle`/`FlyoutToggleStyle`);
  its context menu uses the taskbar-metric `TrayMenu*` styles (Dec 3), not the default
  unstyled MenuFlyout presenter.

## 11. Adaptive layout (Nov 19 — mockups WINUI\MOCKUP\Sizes, widths measured)

Mockup window widths: Size 1 = **1002**, Size 2 = **819**, Size 3 = **624** DIP
(100% scale verified live: physical == UIA DIP). Breakpoints (midpoints):
**wide ≥ 910**, **medium ≥ 720**, **small < 720**. The minimum window width was
lowered 640 → 600 so Size 3 stays reachable.

| Region | Wide | Medium | Small |
|---|---|---|---|
| Shell (MainWindow) | compact icon rail | compact rail | rail gone (`LeftMinimal`); hamburger in the TitleBar (`IsPaneToggleButtonVisible`, `PaneToggleRequested` — WinUI-Gallery `TitleBarWindow.xaml` pattern); back button ALWAYS visible, greyed via `IsBackButtonEnabled` |
| Home overview | big chassis card + side-by-side usage grid | compact thumb row (117×64 crop + hostname/wordmark + badges at content right edge); usage grid full-width 2×2 | same as medium |
| Profiles / KB tiles | two full-width rows: Profiles (4 tiles) then Keyboard Functions (9 tiles in one row at ≥ 920, 5 + 4 below) | same stacked rows; KB wraps 5 + 4 (920 is above the medium ceiling 910) | stacked full-width rows, KB wraps 5 + 4 |
| Fan mode expander | description shown | shown | description dropped; curve card content shrunk (boxes 54px, row spacing 6, canvas 480) |
| Effects body | picker (fixed 460, content-flush) + customization side by side | — | stacked (existing `Page_SizeChanged`, threshold 760 on page width) |

**Framework findings (measured, load-bearing):**
- `AdaptiveTrigger` never fired for content hosted inside PageShell's
  ContentPresenter, and `VisualStateManager.GoToState` cannot see groups attached
  to a UserControl in this projection — page/shell states are applied by direct
  property sets in code (`HomePage.ApplyAdaptiveState`, `MainWindow.ApplyShellAdaptivity`)
  driven by `Window.SizeChanged`, which is the ONE resize source that provably
  fires (`XamlRoot.Changed` does not fire on resize here).
- `TitleBar.IsBackButtonVisible` is a **bool** ("Visible" text crashes at
  startup — WMC0500-style XamlParseException); the greyed state is
  `IsBackButtonEnabled`.
- XAML `Setter.Value` cannot parse `NavigationViewPaneDisplayMode` enum text
  (WMC0055) — pane mode switches live in code.
- `Grid.CornerRadius` clips children (rounded compact thumb); WinUI's `Image`
  has no CornerRadius and `Visual.Clip` rejects geometry clips.
- Toolkit `SettingsCard` wrapped state balloons when its content overflows the
  slot (637px card for 160px of content, header text measuring to infinity) —
  keep card content within the slot at narrow widths.

## 12. Batch 4 changes (Nov 19 evening — title bar, lifecycle, wallpaper, picker)

**TitleBar buttons (App.xaml overrides, measured against live Windows Settings):**
Settings reference (700px collapsed state): back `NavigationViewBackButton`
rel(12,7) 40×36; pane toggle `TogglePaneButton` rel(52,7) 40×36, flush right of
back; interior pixels == title-bar background at rest (no pill). WASDK 1.7
TitleBar (winui3/release/1.7.9 template) ships rest background transparent but
DISABLED background = `ControlFillColorDisabledBrush` (the pill our disabled
back button showed: measured fill RGB 47,40,36 over bg 38,30,26) and a 32px
`TitleBarCompactHeight` root (button 40×28). Overrides in App.xaml: both
button styles rebuilt (Height 36, VerticalAlignment Center, back Margin
4,0,0,0 / pane Margin 0 → x = 8 shipped padding + 4 = 12, pane toggle at
52..92 = Settings-exact), disabled backgrounds transparent (greyed
FOREGROUND still signals disabled), `TitleBarCompactHeight` 40 so the 36px
Height is not measure-clamped. NOTE: `TitleBarLeftPaddingWidth` override had
NO effect on the installed 1.7 build (key differs) — position is set via the
style Margin.

**Hamburger placement = display mode, corrected after user review (Nov 20):**
`NavigationView PaneDisplayMode="Auto"` owns the adaptive switching per the
WinUI guide — the title-bar hamburger appears ONLY while the sidebar is
HIDDEN (resolved `Nav.DisplayMode == Minimal`; note `PaneDisplayMode` keeps
reading "Auto" — the resolved mode is `DisplayMode`). Visible sidebar states
(compact rail / expanded pane) use the pane's OWN internal toggle
(`IsPaneToggleButtonVisible=True`; suppressed in Minimal so the title-bar
hamburger is the single affordance, as in Windows 11 Settings). The pane
AUTO-EXPANDS at >= 1008 DIP and collapses below it
(`ShellExpandedWidth`, WinUI design guidance — Auto alone never enters
LeftOpen; measured at 1426: PaneRoot 196px expanded, 48px rail when manually
collapsed, hidden + title hamburger at 624). `ShellSmallWidth`/manual
PaneDisplayMode code removed.

**Manual pane choice persists across resizes (Nov 27):** a user collapse
(or expand) is remembered in `MainWindow._paneUserOverride` — the
`NavigationView.IsPaneOpenProperty` callback records it (same registration
as WinUI-Gallery `MainWindow.xaml.cs:325`), and `ApplyShellAdaptivity`
applies `override ?? (width >= ShellExpandedWidth)` instead of forcing
`IsPaneOpen=true` on every `SizeChanged`. Programmatic opens are fenced by
`_syncingPaneOpen` so they are not mistaken for user intent. The override is
cleared only when the layout crosses into Minimal (pane hidden), so a later
wide layout auto-expands again. Verified live: Home nav item 188px expanded
↔ 40px collapsed; after collapsing at 1384 and resizing to 1184 the pane
stayed 40px (previously it jumped back to 188); Minimal at 604 then wide at
1384 re-expanded to 188.

**Adaptive initial evaluation**: `Window.SizeChanged` does NOT fire for the
initial size — gui.log showed `width=0 -> small` pre-activation every session.
MainWindow now evaluates once on `((FrameworkElement)Content).Loaded` with
`Bounds.Width`; HomePage falls back to `_shell.Bounds.Width` when ClientWidth
is 0. First log line is now `width=<real> -> wide` before activation.

**Wallpaper** (HomePage): the chassis.png photo laptop mockup STAYS on the
wide OverviewCard (user correction: the flat-frame replacement was for
SMALLER window sizes only); the compact thumb uses the flat Settings-style
drawn frame (3px bezel lid + base strip; screen 95×52). `RenderWallpaper`
builds two `ImageBrush`es decoded near-native (`DecodePixelWidth` 480 for
the wide composited fill / 128 for the thumb) with `AlignmentX/Y = Center` —
TileBrush anchors top-left by default, which was the top-strip crop bug on
the wide card. `LayoutScreenCore` (chassis-rect math) is back for the wide
card only; the compact frame is static geometry.

**Effects picker**: toolkit `DefaultColorPickerStyle` (v8.2.251219) bakes
Width=360, Height=472, Padding=8 → content 344px = the mockup width exactly.
Picker is default-sized, `HorizontalAlignment=Left Margin=-8,0,0,0` (content
flush with pills), BodyGrid columns `*`/`1.81*` (mockup 344:622), ColumnSpacing
10 (mockup gutter ~10-11; SectionSpacing 20 would leave a dead strip).

**Lifecycle**: closing the main window CANCELS close + hides whenever the
tray is ready (measured: a real close exited the process, killing the tray,
while the helper survived). The `CloseBehavior` setting is removed
(StateStore ignores the old keys); helper teardown only happens via explicit
tray Exit / Terminate. Reopen: tray icon → flyout → Open PackagedCocoa.

**Status bar**: the bottom helper-info Border is gone; `UpdateStatusText` now
feeds only the tray tooltip (now the live three-line status — see "Tray hover
tooltip" below). Settings "Helper actions" expander hosts Start/Restart/Stop +
a final Status child showing `Running (pid N)` / `Not running` only.

**Usage grid sizing (Nov 20, corrected after user review — CONSISTENT heights
required, not per-card hug)**: UsageRoot/UsageGrid rows are `Auto`
(content-sized — kills the old `*`-row page stretch that caused the dead
space at card bottoms), and the four MetricCards use default STRETCH so both
cards in a row are EQUAL height (GPU/CPU and Fan/Memory & Storage measured
identical: 197px each at 1426w and at 819w). The OverviewCard stretches to
the same height as the usage column (chassis 236px tuned so its content fits
that height — bottom edges 0px delta, measured 182..581 for every card).
Row labels are NoWrap + CharacterEllipsis ("Installed RAM" — renamed from
"Installed Memory", value "32 GB 3200 MT/s" keeps the RAM size first so
trimming can only eat the speed text).

**Banner debounce**: helper retains its last good snapshot for 10s on failed
`Fan1Info` polls (logs each failure to hardware.log); GUI opens the
`HardwareHintBar` only after 5 consecutive non-wmi ticks with
`App.Log("Hardware banner OPEN…")`, clears immediately on recovery. Home's
live timer uses one named handler (`OnLiveTick`) — the lambda subscription
stacked one handler per navigation because the page is cached.


## 13. Data-driven keyboard previews (Nov 20)

`Controls\KeyboardPreview.cs` renders a `KeyboardLayoutData` — per-key
{x,y,w,h} in **1u PITCH units** (1u = cap + gap, the keyboard convention; the
first cut used cap-width units which made the layout 37% too wide and squeezed
the 4th numpad column off-view), loaded from `Assets\keyboard-builtin.json` /
`keyboard-esse75.json` (measured with `Tools\measure-keyboards.py` against
`WINUI\RESOURCES\Keyboard\Mockup_*.png` — the PNGs are measuring tools, not
render assets). Built-in = 102 keys (incl. the tall `+` and tall numpad
`Enter`), full-size + numpad, HALF-HEIGHT F-row (h0.51 pitch), dual legends
(PrtSc/SysRq, Ins/ScrLk, Pg Up/Pause, Pg Dn/Break, numpad nav subs, shifted
pairs), Win + Copilot keys as **tinted vector geometry**: the SVGs' path data
is parsed (`ParseSvgPath`, M/L/H/V/C/S/Z) into XAML `Path` elements whose Fill
IS the shared label brush — icons follow the glow colour and scale crisply
(SvgImageSource was dropped: it rasterises with the file's fixed white fill and
cannot tint). Essential75 = 82 keys, 75% with full-height F-row, group gaps on
the F-row, encoder knob (`shape:"knob"` → circle). `unit` in the JSON = the
mockup's own px-per-pitch (53.5 built-in / 50 esse75) so legends render
mockup-sized: single 11px, dual 10.5/9, F-row and small caps 8.5-9.5.
Layout swap: `LayoutName="esse75"` in XAML. EffectsPage uses built-in
(parameterless ctor); ExternalPage instantiates esse75 and feeds `SetState`
from the VIA effect animation (replacing the old radial-glow rectangle).

**Gotcha (measured)**: a single-legend TextBlock with `TextTrimming` +
`VerticalAlignment=Center` inside the scaled Viewbox rendered EMPTY, while
dual-legend TextBlocks (no trimming) drew with the same shared brush — the
preview uses bottom-left legends without trimming ("Num Lk" wraps via the
data's `wrap` flag); narrow keys (<1.3u) and half-height rows use font 9.
The old hardcoded 20-column star-grid layout (batch-3 preview) is gone.

## 14. VIA external-keyboard feature page (Nov 20-21 — batch 5)

The External Keyboard page grows from lighting-only to a full VIA client for the
Essential75 (VID 36B0, PID 3058, VIA protocol 0x000C): device card ("Load JSON
File", Refresh/Import/Clear), preview with in-card Layers chips + hex/swatch
footer, and four tabs — Keymap, Layouts, Macros, Lightning — plus the shared
"Layout options" card. PageShell.Title becomes the connected device name.

### Measured device facts (probe, `--via-probe`, via-probe.log)
- Dynamic keymap matrix: **6 rows x 16 cols = 96 positions per layer**, 4 layers.
  The earlier 8x22 assumption overran each layer's read into the next layer's
  data (layer-1 codes appearing as layer-0 tail) — root cause of phantom "GESC"
  keycap labels and wrong click coordinates. `MatrixRows/MatrixCols` are now
  6/16; the probe dumps every row for future boards.
- Firmware rows map 1:1 onto visual rows (row 0 = F-row, row 3 = home row,
  row 4 = shift row); the column order inside a row does NOT follow visual
  order (e.g. RSFT lives at (4,13), arrows at (5,13..15)). Value-matching
  against layer 0 remains the mapping strategy, with an (-1,-1) sentinel for
  unmapped keys so they render their physical legend and report
  "no matrix position" instead of inheriting cell (0,0)'s label.
- Macros: 16 slots, 322-byte buffer, validity convention (write trailing 0xFF,
  finish with 0x00). Macro byte codec verified against the user's real buffer
  `01 02 e3 01 02 e1 73 00` = `{+KC_LGUI}{+KC_LSFT}s`; the Macros editor shows
  the chips `LGUI`/`LSFT`/`s` and "8 / 322 Bytes of Space used".
- Encoder: CW=0x00AA (VOLU), CCW=0x00A9 (VOLD).

### Keycode dataset (`Assets/via-keycodes.json`, 489 entries)
Generated from the-via key-to-byte v12+v13 with correct category ranges:
Basic 164 (0x0004-0x00A4 + modifiers 0x00E0-0x00E7), Media 47 (0x00A5-0x00DF),
Special 36 (MAGIC/0x7Cxx quantum), Macro 21 (synthesized QK_MACRO_0..15 + DYN_*),
Lightning 40 (0x7800-0x7BFF), Custom 179 (MIDI/audio/haptic), Layers 2.
The first cut dumped 408 entries into Basic (a fall-through `return "Basic"`)
which made the picker unusable; the chips lists are now wrapped in explicit
ScrollViewers (an ItemsControl's default template has NO ScrollViewer, so
`MaxHeight` alone hard-clips and ignores every wheel event).

### Dialog plumbing (FileDialogService)
Storage pickers need package identity; the COM IFileDialog routes crash or AV on
this Insider build (26340): the open dialog dies between Show() and return, the
"legacy" IFileSaveDialog coclass AVs in GetOptions. Both flows use classic
comdlg32 GetOpenFileNameW/GetSaveFileNameW on a dedicated STA thread — on the
XAML UI thread they fail instantly with CommDlgExtendedError=87 (verified: the
identical call opens fine from a plain STA process, elevated or not).
Filter strings must be hand-marshalled double-null-terminated buffers
(`StringToHGlobalUni`); a managed `string` field truncates at the first NUL and
`nMaxFile` must be set or the dialog returns 87.

### Layout bundle round-trip
Export serializes keymap (all layers), macros (as VIA expression text — base64
here would be re-encoded as literal characters on import and corrupt the device
buffer — this actually happened and was repaired by re-importing the correct
expression), and lighting. Import writes the keymap through
`WriteKeymapAsync` and the macro buffer with the validity convention.

### Mockup-transcription rework (Nov 21 — VIA KB mockups, second pass)

The first cut of this page invented UI (a fourth tab, pill-shaped keycode
chips, glowing keycaps, a "Save to keyboard" row, debug status lines in the
UI). It was rebuilt 1:1 against the four mockups in WINUI\MOCKUP\VIA KB:

- Preview label sits ABOVE the Load JSON File card; the card carries only
  [refresh icon] [Import] [Clear] (subtle buttons, no accent, no status line —
  connection state lives in the page title and the log).
- The keyboard preview renders FLAT keycaps (dark fill, one centered white
  BASE legend — the JSON's sub when present, e.g. digits/,. /; ' — no glow,
  no per-key animation) with Layers chips + hex/swatch INSIDE the card
  (KeyboardPreview.FlatKeycaps=true; SetState is a no-op in this mode).
- Tabs: Keymap | Macros | Lightning (three text tabs with a 2px accent
  underline — ViaTabStyle). The Layouts tab is GONE; its Save/Load live in
  the Layout options card that every mockup shows.
- Keycode picker: rectangular 4px-radius tiles (KeyCodeTileStyle), stacked
  shifted/base legends ("!" over "1"), and Basic opens Nothing, down-arrow
  (KC_TRNS), Esc before the letters — matching the mockup's first rows.
- Macros: M1-M16 on ONE row, Record/Code as 4px-radius segment buttons, and
  the action row is [save][undo][trash][Start][pencil][clock] right-aligned.
  Macro status text is log-only; the UI keeps the byte meter.
- Lightning: compact backlight expander, Sync as a plain SettingsCard,
  "Effects" label, and the color picker directly on the page (no card, in a
  `Width=Auto` column with `HorizontalAlignment=Left Margin=-8,0,0,0` exactly
  like the Built-in picker, so it is never clipped). Favorite, Recent, and All
  effects are THREE separate `SectionCard`s stacked at `CardGap`; the Recent
  card keeps the collapse chevron and animates the All effects child card
  open/closed INSIDE itself (`AllEffectsClip` clip-rect + a 200 ms Storyboard
  height/opacity, chevron 0/180°). The "Save to keyboard" row is gone (changes
  auto-apply).
- VIA picker applies LIVE: `ColorChanged` reads `args.NewColor` and calls the
  60 ms leading-edge `Throttle` (`_applyThrottle`) instead of the 400 ms trailing
  `QueueApply` debounce, so a drag streams `07 03-04` writes ~60 ms apart (37
  writes across a 1.1 s drag, verified in via.log) and Sync-on mirrors `Color=`
  + `Command=apply` to the built-in board immediately. The brightness and speed
  sliders use the same `_applyThrottle`, so they also stream live while dragged.
  The 400 ms `QueueApply` debounce is retained only for discrete changes
  (effect assign, on/off toggle, import).

Runtime trap found on the way: a ToggleButton wearing a Style whose
TargetType="Button" (GhostIconButton) fails XAML parse with a bare
0x802B000A XamlParseException — no message text, swallowed until the nav
call site logs it. Rule: style TargetType must match the element exactly.

### Third-pass fixes (Nov 21 — user-reported syndromes, whole-app sweep)

- **Built-in page**: the preview adopts the SAME structure as the external page
  (Preview label, flat dark caps with the live effect tint, hex/swatch INSIDE the
  card, text left + swatch right) while keeping its own full-size layout — the
  mockup (Backlight.png) titles the page "Built-in Keyboard Backlight". The color
  picker column is Width=Auto (the old star column clipped the picker at narrow
  widths — the "cutoff"), and the right column orders Effect colors →
  Effect customization → Recent colors → Built-in colors → Schedule per the mockup.
- **Live preview on BOTH pages**: the VIA page's 33 fps per-key effect tint is
  back (removed in the flat-mode pass by mistake); the selected keycap re-applies
  its ACCENT outline (F8B4A0) above the tint every frame.
- **Naming**: the page title AND the sidebar item follow the connected keyboard
  ("Essential75 Keyboard"); the name persists across restarts via
  State.ExternalDeviceName. The alignment gate finds the renamed nav item by
  AutomationId (ExternalNavItem) and accepts both shell titles.
- **Keycode tiles**: uniform 56×56 squares (the mockup: every tile the same size,
  aligned — the hug-sized tiles measured differently per label).
- **Macros**: the Code box is fully editable (the earlier complaint was a focus
  miss, re-verified typing works); Start hides in Code mode; the recorder's
  Marshal.GetFunctionPointerForDelegate on a method group threw
  "must not be a generic type" — a concrete LowLevelProc delegate field now.
- **HID robustness**: the interface occasionally answers the first transaction
  after an idle open with a misaligned report, and long chunked sequences can
  desync mid-stream (probe + via.log evidence). Fixes: connect handshake drain
  (retry until the echoed command id is sane), per-transaction echo validation
  with one retry in RawTransactionAsync, and a macro-read retry. The user's
  macro — erased by a flagged Record-mode write during this desync — was
  restored via a layout-bundle import and verified byte-exact by probe.
- **Geometry**: the esse75 JSON's "/" key carried w=1.29 (overlapping the right
  Shift by 0.27u) — corrected to 0.92.
- **Spacing sweep**: Home's fan-curve NumberBoxes get one fixed width (76px);
  the backlight expander → Sync gap stays at the shared SectionSpacing token.

### Folder cleanup + rename (Nov 21, user request)

The project root `Clevo Control Center\Nasi padang enak` is renamed
**`Clevo Control Center\PackagedCocoa`**. Deleted in the same pass (~755 MB):
`.vs`, the two VS per-project caches (`CppKbDev.*`, `CppKeybo.*`), `x64`
intermediates, `ClevoKbGui\obj`, the stale duplicate output
`ClevoKbGui\bin\Release` (the running output is `bin\x64\Release\...win-x64`),
the stray Build-root `*.obj` files, `_bisect` backups, the empty
`ClevoKbGuiApp` folder, and the Dec-2024 test binaries
(`KBInsydeTest.exe`, `TestKBColour.exe`, `GetProduct.exe`,
`KeyboardEffects.bat`). Kept: every source, the four live binaries
(`KBInsydeColours.exe`, `CppKeyboardColour.exe`, `CppKbDeviceIdComWrapper.dll`,
`InsydeDCHU.dll`), `Tools\` with all evidence folders, and README-ClevoKb.md.
The `ClevoKbHelper` scheduled task was re-registered to the renamed exe path
(Set-ScheduledTask needs elevation - a non-elevated call fails with access
denied even for the task owner). Helper elevation: start it via the task
(RunLevel=HighestAvailable) - a helper spawned by the non-elevated GUI stamps
hardware.ini `Device=none` and the Home banner appears.

### Tray flyout batch (Nov 28, 11-item user request — all verified with screenshots)

Reference measurements: Windows 11 Quick Settings captured live on this machine
(100% DPI, px = dp): bottom bar divider y969 → panel bottom y1013 = **44 px bar
height**, 40x40 icon buttons. PackagedCocoa's footer was 60 px (padding 16,10 +
40 px buttons) — now padding 16,2 = **44 px, measured equal** (divider y975 →
bottom y1019 in the rebuilt flyout). Superseded Dec 31 by the Action Center
footer: **48 px = 1 px top separator + 47 px band**, 40x40 buttons, 16 px glyphs
(see "Tray flyout 1:1 pass 2" below).

1. **Laptop/Keyboard tabs**: SelectorBar + Frame (`IsNavigationStackEnabled="False"`)
   with SlideNavigationTransitionInfo (FromRight/FromLeft by index delta) — the
   same WinUI-Gallery SelectorBarPage pattern as the Essential75 page tabs.
   Keyboard is the default; Laptop shows the "Fan, power and battery modes will
   live here." placeholder. The Keyboard page instance is recreated per
   navigation; `AttachKeyboardTab` re-binds the host's block builders (the
   ExternalPage RegisterTab pattern).
2. **Tray right-click context menu** (rewritten Dec 3 — see "Tray redesign"
   below): a real WinUI `MenuFlyout` anchored to a dedicated 1×1 topmost host
   window (`TrayMenuHost`) placed at the cursor. The earlier acrylic content
   window was removed; a `MenuFlyout` attached directly to the (hidden) main
   window logs "shown" but renders nothing, which is why the host exists.
   Helper actions use a nested `MenuFlyoutSubItem`. Light dismiss = `Closed` →
   hide host. TrayIcon raises LeftClickRequested / RightClickRequested(cursor).
3. **Flyout anchor**: Shell_NotifyIconGetRect (via TrayIcon.TryGetScreenRect)
   captures the tray icon's screen rect ONCE per open; every resize repositions
   from that rect with taskbar-edge detection (bottom/top/left/right). Cursor is
   only the overflow-icon fallback. Verified: refresh shrink/grow animation log
   shows anchor=1020 constant, pixel-measured top/right edges identical before/
   during/after.
4. **Polish**: title FontSize 16→14 (matches device-name rows; both pages are
   now **12 px** per the Dec 31 Action Center sync); the ambient
   "Active" status label removed (status text appears ONLY for Stopped /
   Starting / Restarting / Stopping); device-name row has no card and the
   controls live in ONE card (already the Nov-21 structure — re-verified);
   backlight toggle seeds from PERSISTED state (`ExternalBrightness > 0`) so
   opening never flashes the wrong state; footer 44 px with a
   DividerStrokeColorDefaultBrush top line (superseded Dec 31: **48 px** = 1 px
   `FlyoutFooterSeparatorBrush` + 47 px band, 40x40 buttons, 16 px glyphs);
   content layer (LayerFillColorDefaultBrush) visibly lighter than the acrylic
   base.
5. **Slider icons clickable** (both sliders, both devices): LEFT click = minimum,
   RIGHT click = maximum, applied through the slider's own ValueChanged path.
   Verified live: left-click → state.ini Brightness=0, right-click → 255.
6. **Recent Effects icon** = U+E81C History (was E816).
7. **Tray flyout controls (Settings page)**: 9 independent toggles (sync button +
   brightness/speed/Recent/Favorite per device) persisted in [Tray] state
   section; hidden elements are not rendered (unified synced block shows a
   control when EITHER device keeps it; empty card collapses). Verified live:
   "Built-in: Recent Effects" off → the section disappears from the flyout.
8. **Run at startup**: checkmark renders in the ICON SLOT (E73E glyph as the
   row's first child; unchecked = no glyph, no gap).
9. **Run at startup fixed end-to-end**: the scheduled task now launches
   PackagedCocoa ITSELF with --background (windowed exe — no console window;
   the task previously ran the console helper exe). Background mode starts the
   window hidden (tray only), the helper is ensured running, and the external
   device's lighting is restored at boot (via.log `07` writes at startup
   verified). Single instance via `PackagedCocoa.SingleInstance.Show` event: a
   second launch signals the first (ShowFromTray) and exits 0 — verified live.
10. **Chip two-line cap fixed**: MeasureChip measured at FontSize 12 while
    FlyoutChipStyle renders 13 — the cap admitted more chips per line than the
    WrapPanel could hold, wrapping a third line. Measured equal (13) → exactly
    2 lines (Breathe overflow dropped, never rendered). Since Dec 31 both the
    style and MeasureChip use the page's **12 px** `ChipFont` (Action Center
    scale).
11. **via.log bloat fixed**: ViaHidService now logs WRITE commands and failures
    only (routine 1 Hz reads were silent growth past 186 MB — truncated to 50 KB).

### Experimental — stock OEM software controls (Nov 28, user request)

Settings gained a collapsed-by-default "Experimental — stock OEM software" expander
(warning icon E7BA) exposing Stash / Stop only / Restore / Uninstall for the
machine's factory stack, each behind its own ContentDialog naming every affected
item. Status card shows Running / Stashed (disabled) / Stopped (temporary) /
Uninstalled / Not installed / Mixed, with a Refresh button.

**What the probe found** (live enumeration + stop-tests, evidence
`oem-stoptest-*.txt`): there is NO app named "Aspire Center" — the platform
carries an **Acer Aspire A715-59G identity** (`LaunchFnkey, Manufacturer: ACER,
Model: ASPIREA715-59G` in OutLog) and the stack is: `CLEVOCO.FnhotkeysandOSD`
7.101 MSIX (FnKey.exe daemon + CC40 UI, autostart via the `clevofnkey:` protocol
through LaunchFnkey/AddFn), `AcerIncorporated.UserExperienceImprovementProgramV`
5.0.3030.0 MSIX (telemetry), Control Center Package 6.093 (InstallShield,
`C:\Program Files (x86)\ControlCenter`), Acer Configuration Manager 2.9.25180
(MSI, delivered the Acer DriverStore services). Services: CCDCHUService ("Control
Center Hotkey Service" — MISSED by name-based sweeps; found via
`uninstallDCHUService.bat`'s `sc detele CCDCHUService`), HKClipSvc,
AcerORDService, AcerDeviceEnablingServiceV2 (DriverStore), UEIPSvc (ships
Stopped/Manual). Tasks: UEIPInvitation (Ready), UbtFrameworkService (ships
Disabled).

**Live stop-test result** (user-verified): stopping CCDCHUService keeps ALL Fn
actions working (Fn+backlight/fan/power-mode/F1-F12, the original CCC dGPU
dialog) — **only the on-screen OSD popups disappear**. The other services: no
observable change. PackagedCocoa depends on none of it (its EC path is
InsydeDCHU.dll→AcpiBridge.sys + CLEVO_GET directly, no WMI event watchers).

**Implementation** (`Services/OemCenterService.cs`):
- Status compares against the SHIPPED BASELINE (UEIPSvc Stopped/Manual,
  UbtFrameworkService Disabled are factory state — not "we stopped things").
- Stash writes `oem-stash.json` (per-service original StartMode **and running
  state** — UEIPSvc must return to Stopped, not just Manual; per-task states;
  FnKey-was-running). Restore replays exactly; FnKey relaunches via
  `shell:AppsFolder\CLEVOCO.FnhotkeysandOSD_6h6z29zh29qx0!App` (packaged exes
  cannot be executed outside the package context).
- Uninstall = RemovePackageAsync (both MSIX) + `msiexec /X {GUID} /qn` (Acer
  Configuration Manager) + the vendor's InstallShield `-removeonly` (may show a
  vendor window — stated in the dialog). Stop everything first.
- Elevation: direct when the GUI is elevated; otherwise a one-shot elevated
  `--oem-op <op>` self-launch (pool thread — the OnLaunched sync-context
  deadlock lesson).
- Verified live end-to-end: Running → Stash (all Disabled, FnKey dead, record
  written) → Restore (exact baseline incl. UEIPSvc Stopped/Manual) → Stop only
  (Stopped but still Automatic, no record) → baseline restored. Uninstall
  verified up to its dialog (destructive — not executed).

### Tray redesign (Dec 3) — layout dialog, real tray menu, uninstall CLI

**Tray layout dialog** (`Controls/TrayLayoutDialog.cs`, `Controls/DragReorderPanel.cs`):
page enablement rows ("Show Laptop page" / "Show Keyboards page"), reorderable
page sections under "Laptop sections" / "Keyboard sections" (press-hold pointer
drag + live insert indicator), and 5 FIXED keyboard-control visibility toggles
(Backlight switch, Brightness, Effect speed, Recent effects, Favorite effects)
under "Keyboard control". ScrollViewer `MaxHeight = 560`; reaching the keyboard
rows takes a long wheel scroll (not clipped). Footer = Done + Reset defaults.
Live-verified: dragging kicked `LaptopOrder` from `profile;fanmode;…` to
`fanmode;profile;…` in `state.ini` (visually reordered, Reset restored);
toggling Brightness off wrote `TrayShowBrightness=0` and removed the brightness
slider from the flyout (effect-speed slider remains); Backlight switch off wrote
`TrayShowBacklightSwitch=0` and removed the header echo toggle; Reset restored
all values to 1.

**Real tray right-click menu** (`MainWindow.xaml.cs`, `TrayMenuHost.cs`):
`MenuFlyout` items — Open PackagedCocoa (E8A7), Helper actions submenu (E8B7:
Start E768 / Restart E72C / Terminate E711), Run at startup toggle, Close (E711).
`Opening` syncs the startup checkmark and helper enablement. The 1×1 transparent
topmost host window is shown at the cursor as the XamlRoot anchor and hidden on
`Closed`. Live-verified with the main window BOTH visible and hidden: menu
renders, submenu works, checkmark tracks state, outside-click light-dismisses,
"Open PackagedCocoa" restores the main window and leaves no stray host.

**Adopt-once clobber fix** (`HomePage.xaml.cs`, ~653-670): `_profileAdopted` /
`_fanOffsetAdopted` are now set on the first valid read regardless of divergence.
Previously a late adopt (hardware == state at first read, divergence later) could
revert a user/tray change. Live-verified: Battery now holds `PowerProfile=1`
(and dGPU off) at 1 s and 7 s instead of reverting to 2.

**Uninstall CLI** (`App.xaml.cs`, `OemCenterService.DescribeUninstall`):
`PackagedCocoa.exe --uninstall-ccc` removes the stock CLEVO/Acer stack through
`OemCenterService.RunWithElevation("uninstall")` (direct if elevated, otherwise a
one-shot `--oem-op uninstall` self-launch with `Verb=runas` → one UAC prompt).
`--uninstall-ccc --dry-run` only logs the plan and changes nothing — verified
live (exit 0; logs each package/MSI/InstallShield/stash item; "no changes made").
The destructive apply path is NOT exercised here: UAC is disabled system-wide on
this machine and the operation removes the OEM stack (flagged as untested).

### Splash screen (Dec 31) — icon + ProgressRing, Fluent reveal

WinUI 3 Desktop does not implement the manifest/UWP splash screen (microsoft-ui-xaml#4055;
WinUI Community Call Sept 2024: "Splash screen remains on our radar"); an unpackaged app draws
its own. PackagedCocoa shows a lightweight in-window splash from the first frame and builds the
shell behind it (`MainWindow.RunSplashSequenceAsync` -> `StartReveal`).

| Token (`MainWindow.xaml` / `.xaml.cs`) | Value | Source |
|---|---|---|
| `SplashIcon` | 116x160 DIP, `Assets/splash-icon.png` (512x707, premultiplied-Lanczos from `Icons\App-icon.png`) | UWP extended-splash guidance keeps the splash image centred; 160 DIP is about half the 300 px splash-image height at 1x, matching the OS splash scale |
| `SplashRing` | `ProgressRing` 32x32 DIP, `IsActive=True`, `IsIndeterminate=True` | Progress controls guidance: indeterminate ProgressRing = blocking, unknown-duration load; minimum 20x20, set both W/H |
| Spacing | icon -> ring **28**, ring -> title **16** (4-px grid) | Fluent spacing rhythm |
| Title | `SubtitleTextBlockStyle` (20 SemiBold), theme foreground | WinUI type ramp; theme-aware (dark + light) |
| Backdrop | transparent over the window's Mica/Acrylic backdrop (same surface as the shell) | Mica guidance: material is the base layer behind all content; avoids a flash of a different surface |
| TitleBar | visible above the splash; back button hidden during load, restored at reveal | Title bar guidance: app title + drag region + caption buttons always present |
| `SplashMinVisibleMs` | **1000 ms** from the first visible frame (uncloak) | prevents a one-frame flash when startup is fast |
| Startup flash guard | window cloaked (`DWMWA_CLOAK`) before `Activate()`, uncloaked once the first XAML frame is committed (`CompositionTarget.Rendered` + `Compositor.RequestCommitAsync()`), held until the splash icon has decoded (bounded 500 ms) | WinUI 3 shows an empty black/white client area for ~100 ms before the first frame (scjv/wpf-window-white-flash WinUI 3 measurements; microsoft-ui-xaml#11677); icon `BitmapImage.ImageOpened` preload keeps the first visible frame complete |
| Loading work | `InitializeServices` + Home page build run after the splash frame is presented, in chunks separated by `CompositionTarget.Rendering` ticks; `ProgressRing` animates on the compositor during the UI-thread chunk | Composition animations run at 60 FPS independent of the UI thread (Microsoft Learn); measured live: ring kept sweeping through the 340 ms Home page build |
| `SplashLiveWaitMs` | **1800 ms** cap waiting for Home's first live CPU/GPU samples | covers the real loading work without blocking on a dead GPU worker |
| Splash exit (phase 1) | **300 ms**, opacity 1->0 + scale 1->1.02, KeySpline `0.33,0,0.67,1` (Fluent `curveEasyEase`) | Fluent 2 motion token `curveEasyEase` `cubic-bezier(0.33,0,0.67,1)` and `durationSlow` 300 ms. Runs first and completes before the shell appears, so the two UIs never overlap on screen; the symmetric curve eases out gently instead of cutting off at the end |
| Shell reveal (phase 2) | **600 ms**, opacity 0->1 + TranslateY **24->0** DIP, KeySpline `0.33,0,0.67,1` (Fluent `curveEasyEase`) | Starts only after the splash exit storyboard completes (sequential phases, no cross-overlap). Fluent 2 `curveEasyEase` spreads the fade across the whole 600 ms (measured 1%/3%/10%/22%/36%/50%/64%/78%/90%/97% per 33 ms); the earlier `curveDecelerateMax` hit ~50% opacity in its first frame and read as a cut |
| Ring stop | `SplashRing.IsActive = false` + `SplashHost.Visibility = Collapsed` when the splash exit storyboard completes | ProgressRing guidance: IsActive=false stops/hides the ring |

Theme: the splash uses only theme-aware styles/brushes (no hardcoded colours) and the same
backdrop as the shell, so light and dark both follow the system theme. DPI: all sizes are DIP
(PerMonitorV2 manifest scales them at 175%: 116x160 -> 203x280 px, ring 32 -> 56 px).

### Tray flyout 1:1 pass 2 (Dec 31) — Action Center scale, stock controls, Win+A slide, elastic pill

Second fidelity pass on `TrayFlyoutWindow` against the user's 1:1 mockups and the
60 fps Win+A frame extracts; all numbers live in `TrayFlyoutWindow.Lap` / `.Kb`
(per-page `FlyoutMetrics`, DIP at the mockup's true scale):

| Area | Decision |
|---|---|
| Page sizes | Laptop **395 x 667 DIP** (mockup 790x1334 @2x); Keyboards **395 DIP** wide (the Laptop width — the wider mockup — applied to both tabs so switching tabs never changes the window width), 568 base (+ 67 when the pinned Favorite Effects section is shown, live 635). Bottom-anchored 12 DIP above the taskbar. |
| Type / icons | Action Center scale, synced to the live 1:1 reference in f5dca25: **text 12 px** on both pages (header app name, tabs, section titles, status, labels, chips), **icon glyphs 16 px** (section, tile, footer); slider-row icons reverted Jan 1 to the compact pre-f5dca25 sizes: **14.26 px** (Laptop) / **14 px** (Keyboards), brightness glyph **E706**; chip height 27 (laptop 26.9), card radius 8 (laptop 7.68), card padding 10/10/13 (laptop 9.88/9.88/15.07). |
| Toggles | Stock WinUI 3 `ToggleSwitch` (`FlyoutToggleStyle` BasedOn `DefaultToggleSwitchStyle`, MinWidth 0, right margin -12 to fold the 12 px content column) inside a 40-tall row folded to the mockup row height with negative vertical margins. The old custom toggle template and its `FlyoutToggle*` brushes are gone. |
| Sliders | Single `FlyoutSliderStyle`: 22 DIP ring, 4 DIP track, 10 DIP dot, ring margin -6, hit-test off; Action Center hover/pressed states (measured live Jan 1, 1920x1080 100% dark, matching WinUI `DefaultSliderStyle`): Slider CommonStates Normal / PointerOver / Pressed / Disabled — filled track and dot are accent 100% / `AccentFillColorSecondaryBrush` 90% / `AccentFillColorTertiaryBrush` 80% / disabled accent (instant switch), unfilled track and the 22 px `#454545` ring unchanged; ThumbStates (`FlyoutSliderThumbStates` in TrayFlyoutWindow.xaml.cs) — dot scales 10 px rest → 14 px pointer-over (1.4) → 8.5 px pressed/dragged (0.85), 250 ms spline `0,0,0,1`, 167 ms back to Normal; the dot is a non-hit-testable sibling in the thumb column (the 10 px Thumb box clips its own content and keeps its width for the Slider's track math), the 22 px ring hover area (11 px radius) is computed from the pointer position, and the invisible 10 px `HorizontalThumb` stays the drag target (a press on the track outside the dot keeps the 10 px dot at 80% accent while the thumb jumps to the pointer); value tooltip via the built-in `ThumbToolTip` + `TraySliderValueConverter` (`{0:0}%` / `{0:0.##}x`) instead of an empty tooltip (shows on press and while dragging, as in Action Center). Slider rows keep the compact pre-f5dca25 mockup metrics (reverted Jan 1): **21.94 px** rows (Laptop) / **22 px** rows (Keyboards) (`SliderRowH`, ~34 px row pitch) with **14.26 / 14 px** icon glyphs; brightness and effect-speed are clickable buttons (`ClickableIconRow`, button width = `SliderIconFont`, height = `SliderRowH`, left click = minimum / right click = maximum) — brightness **E706**, effect speed EC4A; the Laptop fan-increment slider's EB9D icon is a bare `FontIcon` in the same row. |
| Footer | **48 px** total = **1 px top separator** (`FlyoutFooterSeparatorBrush`) + **47 px band** (`FlyoutFooterTintBrush`); `FlyoutGhostButton` **40x40** buttons with **16 px** glyphs (E712 more, E72C refresh, E7E8 power), right pad **9.5 px** so the last glyph centre sits **29.5 px** from the panel edge (Action Center gear). |
| Panel surface | Real window-level desktop acrylic (`AlwaysActiveAcrylicBackdrop` = `DesktopAcrylicController`, same material as the tray menus) as the window `SystemBackdrop`; `PanelBorder` paints no fill (only its 1 px `ControlStrokeColorSecondary` ring). The acrylic is the only material that samples/blurs the desktop — the in-app `AcrylicBrush` rendered as a flat tint. The window region (`SetWindowRgn`, rounded rect following the panel's `Visual.Offset.Y`) clips the material to the panel: at rest the window is the panel rect itself (DWM rounded corners + shadow, 12 DIP gap is plain desktop), during the slide the window extends to the taskbar top and the region follows the panel's moving top edge. Footer bar uses `FlyoutFooterTintBrush` (#30000000 dark, transparent light) over the acrylic with the 1 px `FlyoutFooterSeparatorBrush` (#40000000 dark, #1A000000 light) top separator. `DWMWA_BORDER_COLOR = DWMWA_COLOR_NONE` removes the glass-frame hairline. |
| Win+A open/close | Panel starts fully below the clip edge (distance = panel height + 12 DIP gap = 679 px) and slides on `PanelBorder`'s hand-off `Visual.Offset.Y` driven per frame from `CompositionTarget.Rendering`; open 215 ms `cubic-bezier(0.13, 0.76, 0.19, 0.88)`, close 155 ms `cubic-bezier(0.6, 0, 0.9, 0.5)`; the clock starts on the first presented frame; opacity stays 1. Verified live: open rmse 5.8 px, close rmse 6.8 px over 679 px. |
| Tab pill | Single `Border` (`TabPill` container + `PillFill` accent child) in a `Canvas` overlay; NavigationView top-mode incoming-indicator recipe on `PillFill`'s visual (Offset.X from old-new to 0, Scale.X stretch `(0.9,0.1,1,0.2)` 0-200 ms, CenterPoint.X pivot jump at 200 ms, contract `(0.1,0.9,0.2,1)` to 600 ms, reset at 660 ms). The animation runs on the stationary child because the tab-switch size animation re-lays out the header every frame. |
| Tab-switch resize | Per-frame `SetWindowPos` bottom-pinned to the tray anchor: grow 200 ms `(0,0,0,1)`, shrink 150 ms `(1,0,1,1)`, both width and height. |
| First open | `TrayFlyoutWindow.WarmUp()` runs ~700 ms after the shell reveal: renders the active page once in a transparent off-screen window (`Show(false)`) and hides it, so the first tray click skips the fresh window's ~300-400 ms first layout/render pass (measured: first open now starts its slide immediately). |
| Tray click vs deactivation | `TrayIcon` collapses a double-click (swallows the DBLCLK/UP pair) into one toggle; the flyout's low-level mouse hook marks clicks on its own tray icon and the `Deactivated` handler defers to the tray toggle instead of starting a close slide. |
| External backlight | Toggle off remembers the last lit brightness (`_extLastBrightness`); toggle on restores it instead of the 0 read-back. |

### Sync keyboards combined title (Jan 1, f5dca25)

While **Sync keyboards** is on (`State.ExternalSync`) the two boards act as one
keyboard and every keyboard heading switches to **`Built-in & <board>`**:

- **Flyout Keyboards page**: the unified block (built-in + external merged) is
  titled by `CombinedBlockName()` = `Built-in & <ProductName()>`; the separate
  external block is hidden while synced. `ProductName()` is
  `ViaHid.DeviceSummary` up to `" ("`; when blank the title falls back to
  `Built-in & External Keyboard`.
- **Flyout Laptop page**: the built-in keyboard block uses the same
  `Built-in & <board>` title (`IsSynced()` = `State.ExternalSync` + external
  board connected); otherwise `Built-in Keyboard`.
- **Main app nav item + External page title**:
  `MainWindow.ExternalKeyboardTitle` returns `Built-in & <board>` while
  `State.ExternalSync` is on, else `<board>` (device name up to `" ("`,
  trimmed), with `VIA Keyboard` when the name is blank or just `Keyboard`.
  `ApplyExternalNavTitle` renders the nav item as a no-wrap `TextBlock` with
  `CharacterEllipsis` (the expanded pane is 196 px wide) and sets the full
  title as the item's tooltip; `SetExternalNavTitle` also updates the open
  External page's `PageShell.Title`. `RefreshExternalNavTitle()` re-applies
  the title when the Sync switch is toggled in the flyout or on the External
  page; the launch path applies the combined title from persisted state.

### Tray hover tooltip (Jan 1, edd7c3d)

The tray icon's hover tooltip is a live three-line status built by
`MainWindow.BuildTrayTooltip` and pushed through `TrayIcon.SetTooltip`:

| Line | Content |
|---|---|
| 1 | `PackagedCocoa is <helper status>` from `HelperProcess.GetStatus`: `running (PID N)`, `starting...`, `restarting...`, `stopping (PID N)` (or `stopping...` when the PID is unknown), `stopped`. |
| 2 | `<power profile>, <fan mode>, <FlexiCharge mode>` — display names: `Balanced` / `Turbo` / `Battery` / `Quiet` (else `Profile N`), `Automatic` / `Maximum` / `Custom` / `IQST`, `Maximum` / `Recommended` / `Custom`. |
| 3 | `CPU fan <duty%> <temp>°C / GPU fan <duty%> <temp>°C` (e.g. `CPU fan 100% 93°C / GPU fan 100% 68°C`), or `CPU fan — / GPU fan —` when the helper is not running or the telemetry is stale. |

- **Helper status**: `HelperProcess.GetStatus` reports an in-flight action
  (`Starting` / `Restarting` / `Stopping`) until it settles or the 10 s
  `PendingTimeout` expires, else `Running` / `Stopped` from `IsRunning`;
  `StatusChanged` fires when an action starts or settles so transient states
  surface immediately. `Stopping` keeps the PID line while the old process is
  still alive.
- **Mode line**: read from `KbState` (`PowerProfile`, `FanMode`, `ChargeMode`).
- **Fan line**: read from the helper's `hardware.ini` snapshot; duty is
  `round(Fan1Duty * 100 / 255)` %, temperature is `Fan1Temp` / `Fan2Temp` °C.
  Each value is `—` when its reading is missing (`duty < 0`, `temp <= 0`). The
  whole line is the em-dash placeholder unless the helper is `Running` or
  `Stopping` AND the snapshot is fresh (valid, tick > 0, age < 5 s).
- **Refresh + limits**: recomputed on the 2 s status timer and on helper status
  changes. `TrayIcon.SetTooltip` clamps the text to the **127-char** `szTip`
  limit (128-char buffer incl. NUL), skips identical strings so
  `Shell_NotifyIcon(NIM_MODIFY)` only runs when the text changes, and re-adds
  the current tooltip after Explorer's `TaskbarCreated`.
