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
| Home section headers ("Overview" / "System Usage") | `SectionHeaderTextBlockStyle` | **16 SemiBold** | the Jan 2 mockup pass tried a 14 SemiBold `HomeSectionHeaderTextBlockStyle`; the user asked for the pre-redesign typography back, so the shared 16 SemiBold style is used again with header-row margins tuned so cards stay at y157 (see §15 rollback) |
| Card title / row label | `BodyTextBlockStyle` (or card Header) | **14 Regular** | [S2] `ControlContentThemeFontSize` = 14 |
| Emphasised card title | `BodyStrongTextBlockStyle` | **14 SemiBold** | [S3] "Semibold for titles", 14 min |
| Metric-card title (GPU/CPU/Fan/Memory & Storage) | `TileTitleTextBlockStyle` | **16 Regular** | mockup Home.png pixel-measured Nov 18 (cap 11–12px, white vs gray rows); Regular confirmed Jan 2 (SemiBold stems ~2.5px vs mockup 1px) |
| Metric row text (labels AND values) | `HomeMetricTextStyle` (14 Regular, LineHeight 20, `HomeSecondaryTextBrush`) | **14 Regular, gray** | the pre-redesign `BodyTextBlockStyle` metrics restored Jan 2 at the user's request; a 12px/16px mockup experiment shrank the rows and was rolled back. Explicit LineHeight 20 keeps the 174px card height deterministic (barred row pitch 34, plain 22) |
| Home badge titles (NVIDIA RTX 3050 / 12th Intel i5) | explicit | **14 SemiBold** + 12 Regular sub | Jan 2: ink 109px (NVIDIA) / 74px (Intel) exactly matches 14 SemiBold |
| Home Keyboard Functions tile labels | explicit | **12 Regular** | Jan 2: nine labels need the full card width at 12px (see §15) |
| Home Fan mode title / description | explicit | **14 Regular** / **12 Regular secondary** | Jan 2: title ink matches 14px, desc matches 12px |
| Home Fan segment / profile / increment labels | explicit | **14 Regular** | Jan 2: segment ink 14px in 32px-high pills; the Increment Level value (`FanOffsetLabel`) is back to 14px (old look 14, first mockup pass 12) |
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

**Home Fan mode exception (Jan 2, see §15):** the Home Fan mode group is now the
native WinUI `Expander` styled by `HomeExpanderStyle` / `HomeExpanderHeaderStyle`
(not `tk:SettingsExpander`) so the 1:1 mockup header (67px, icon + title/desc +
right-aligned segment group) and the flat 2px divider / 51px increment row render
without toolkit padding. Every other expander keeps `tk:SettingsExpander`.
Two load-bearing findings from that template: the `VisualStateManager` group must
sit on the template ROOT `Grid` (on a child it never drives the chevron), and
controls inside the `Expander.Header` must mark `PointerPressed` handled
(`FanSegments_PointerPressed`) or the header ToggleButton swallows the click and
the expander collapses instead of switching modes.

## 5. Icons

| Rule | Value |
|---|---|
| Source | **Segoe Fluent Icons via `FontIcon`**, plus the user's six Keyboard-Function SVGs as `PathIcon` (Jan 2, Home only — see below). No raster image icons remain in the app UI (`kb-*.png` removed Jan 2) |
| Chip / section icon | **20** ([S2] `SettingsCardHeaderIconMaxSize`), `Foreground=TextFillColorSecondaryBrush`, style `CardIcon` |
| Inline / action icon (reset, add, remove) | **14** ([S2] action-icon class), style `InlineIcon` — never an inline `FontSize="14"` |
| Tray flyout icon glyphs | **16** on both pages for section, tile and footer icons (`FlyoutSectionIcon*`) — Action Center 1:1 reference measured live (f5dca25); slider-row icons (`FlyoutSliderIcon`) stay on the compact pre-f5dca25 sizes: **14.26** px (Laptop) / **14** px (Keyboards) in **21.94** / **22** px rows, brightness glyph **E706** |
| Chevron | 12 (or the control's built-in AnimatedIcon) |
| Keyboard Functions tile icons (Jan 2) | **6 SVG `PathIcon`s** from the user's `Icons\Kb-function\*.svg` (winkey-lock, swap-win-fn, fn-lock, caps-lock, num-lock, scr-lock) + **3 Segoe Fluent glyphs** for the rest: Touchpad **EFA5** (22), Camera **E722** (21.5), Airplane **E709** (21.5). PathIcon `Width/Height` = normalized ink box: winkey-lock 16×16, swap-win-fn 18×18, fn-lock 17×14, caps-lock 24.8×10, num-lock 20.89×11, scr-lock 20.81×11. Geometry is origin-normalized (min-x/min-y subtracted) because `PathIcon` renders raw geometry clipped to its box. Idle = `HomeTileIdleForegroundBrush`, checked = on-accent content (see §15) |
| Home Fan mode / Profile icons | Fan mode `FontIcon` **F42F** at **22.5**; Profiles Balanced **EC49**, Turbo **EC4A**, Battery **EC0A**, Quiet **E708** at **16** (with 14px label, Spacing 10) |
| Glyph palette (approved set) | navigation E80F/E790/E945/E765/E713/E946; state E895 sync, E862 charging, E945 bolt, EB51 heart, E88E plug/USB, E8BE leaf, E708 moon, E7E8 power-off, EC4A speed, E9E9 equalizer, EA8F bell, EA80 lightbulb, EC49 speedometer, EC0A battery saver, EFA5 touchpad, E722 camera, E709 airplane, F42F fan; actions E777 reset, E710 add, E738 remove, E73E check, E74D filter, E706 brightness (OSD pills / tray OSD item / flyout brightness slider), E72C refresh, E711 stop, E768 boot, E8C5 export, E8B5 import, E8A7 open, E712 more, E7F8 backdrop, E7E7 close-behavior |
| New icons | must come from [S6] list (or the user's supplied SVG set) — no ad-hoc codepoints |

## 6. Chips / segmented buttons / tiles

| Token | Value | Rationale |
|---|---|---|
| Selection pill (effect pickers) | CornerRadius 16, Padding 16,7, unchecked = `ControlFillColorSecondaryBrush` | existing `PillToggleStyle` — matches effect-chip look [mockup]; secondary fill keeps pills visible on dark cards (Nov 18) |
| Mode segments (Automatic/Maximum/…, Maximum/Optimal/…) | CornerRadius **4**, Padding 14,6, MinWidth 100, unchecked = `ControlFillColorSecondaryBrush` | `SegmentToggleStyle` — Settings-mode buttons are rectangular radius-4 [S1 visual]; secondary fill Nov 18 |
| Profile / keycap tiles | **Home Profiles (Jan 2):** `HomeSegmentToggleStyle` — CornerRadius **4**, Height **32**, MinWidth 0, Padding 8,0, hairline tile fill (`HomeTileBackgroundBrush`/`HomeTileBorderBrush`), checked = accent fill + on-accent content; 4 equal star columns with 16px icon + 14px label (Spacing 10). Other pages keep `TileToggleStyle` (CornerRadius 8, Padding 12,12) | mockup Jan 2: Profiles is a 64px card with 32px rectangular pills, not rounded tiles (§15). The pre-redesign tiles had 20px icons + 12px labels; the Jan 2 rollback left these at 16/14 because they did not shrink |
| Tile content heights | **Home KB tiles (Jan 2):** `HomeKbTileToggleStyle` — Height **64**, Padding 4,0, CornerRadius 4, icon box 24×24 + `Spacing 3` + 12px NoWrap label, idle content `HomeTileIdleForegroundBrush`, checked on-accent | mockup Jan 2: 92px card (14 padding + 64 tile), icon row 24px, label 12px (§15) |
| Keycap glyph theme (Jan 1) | **Superseded Jan 2:** raster `kb-*.png` masks (and `kb-*-light.png`) were deleted; the six user SVGs render as `PathIcon` geometry and Touchpad/Camera/Airplane as `FontIcon` glyphs — theme-independent vector colour (`HomeTileIdleForegroundBrush` idle / on-accent checked) | see §5 and §15; `HomePage.LoadKbIcon` / `UpdateKbIcons` / `KbTile_StateChanged` removed |
| Keyboard Functions row (Jan 2) | Nine home functions in CC40's order (Win-key lock, Swap Win-Fn, Fn-key Lock, Touchpad, Camera, Airplane, Caps Lock, Num Lock, Scr Lock); **one row of 9 when the card is ≥ 800** (`KbOneRowCardMinWidth`), otherwise **5 + 4** (columns 5-8 collapse, tiles 5-8 move to row 1, RowSpacing 6) | the nine 12px labels need 80px per tile → card inner 768 + 32 padding = 800; the old window-≥920 rule was a proxy for the same fit (§15) |
| Metric tile rows | **Home (Jan 2, rollback):** `HomeUsageMetricRow` (RowSpacing **4**, Margin **0,0,0,6**): row 0 = name/value line (`HomeUsageRow`, ColumnSpacing 12), row 1 = `MetricBar` (4px, 2px track + accent fill, Value 0..100); plain rows use `HomeUsagePlainRow` (BasedOn `HomeUsageRow`, Margin **0,0,0,2**); labels/values = `HomeMetricTextStyle` **14px/20px** `HomeSecondaryTextBrush` | typography restored to the 45f898c look (14px rows) while keeping the 174px card: 16 pad + 22 title + 8 gap + 2×34 barred + 2×22 plain + 16 pad = 174 (§15) |
| Metric tile padding | `HomeMetricCard` Padding **16,16** (BasedOn `HomeCard` Padding 16, radius 4, `LayerFillColorDefaultBrush`, border 0); title → rows gap **8**; UsageGrid 2×2 with ColumnSpacing/RowSpacing **6**, Margin 0,0,0,6 | Jan 2 rollback: padding/gaps compressed from 16,18 / 12 so 14px rows still fit the 174px card (top 157, bottom 330, next row 337) |
| Metric tile titles | `TileTitleTextBlockStyle` **16 Regular** (NOT SemiBold) | mockup 'GPU' stems measure 1px at cap 11-12px — SemiBold renders ~2.5px stems (Nov 19; re-confirmed Jan 2) |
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
- **Home styles (Jan 2, §15):** `HomeCard` (radius 4, `LayerFillColorDefaultBrush`,
  border 0, Padding 16), `HomeMetricCard` (Padding 16,16), `HomeUsageRow` (ColumnSpacing 12),
  `HomeUsagePlainRow` (Margin 0,0,0,2), `HomeUsageMetricRow` (RowSpacing 4, Margin 0,0,0,6),
  `HomeMetricTextStyle` (14/20 `HomeSecondaryTextBrush`), `HomeChartLabelStyle` (12),
  `HomeSegmentToggleStyle`
  (Height 32, radius 4, accent checked), `HomeKbTileToggleStyle` (Height 64, Padding 4,0,
  24×24 icon box + 12px label), `HomeExpanderStyle` (native `Expander` template: VSM on
  the root Grid, header 67px, content clip, CompositeTransform), `HomeExpanderHeaderStyle`
  (flat header + `muxc:AnimatedIcon` ExpandCollapseChevron 16 in 32, margin 0,0,8,0).
- **Home brushes (theme dictionaries, Chips.xaml):** `HomeSecondaryTextBrush`
  (#A9A9A9 / #5C5C5C), `HomeTileIdleForegroundBrush` (#8C8C8C / #616161),
  `HomeTileBackgroundBrush` (#08FFFFFF / #0A000000), `HomeTileBorderBrush`
  (#12FFFFFF / #17000000), `HomeDividerBrush` (#24000000 / #12000000),
  `HomeChartGridBrush` (#14FFFFFF / #12000000), `HomeChartRingBrush` (#FF322E2E / #FFF0F0F0),
  `HomeMetricBarTrackBrush` (#15FFFFFF / #14000000). Accent stays the system accent
  (`AccentFillColorDefaultBrush`) — not hardcoded to the mockup's #ED9681.
- **Controls:** `Controls/MetricBar.xaml` — 4px bar (2px track Border + accent fill
  Border radius 2, `Value` 0..100 DP, fill width = ActualWidth × value/100, collapsed
  at ≤ 0). `Assets/acer-light.png` — dark (#1A1A1A) recolor of `acer.png` for the light
  theme wordmark (white wordmark was invisible on light cards; fixed Jan 2).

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
- Home page (Jan 2, §15) — measured deviations from the 1002×840 mockup that are
  shell- or system-driven, not drift: (a) **page content sits 15px lower** than the
  mockup because the shared `PageShell` renders the 28px title ink at y85 vs the
  mockup's y70 (48px title bar + 24px content padding; PageShell/MainWindow untouched
  — the Home headers pull 3px up with `Margin 0,-3,0,6` and use the 16 SemiBold look
  the user asked to restore, keeping cards at y157); (b) **content is 2px narrower on
  the right** (905 vs 907 mockup)
  from the same shell rail/pane math; (c) **accent colour is the system accent**, not
  the mockup's hardcoded #ED9681; (d) **live data strings** differ from the mockup's
  illustrative ones ("6GB (Laptop)", "i5-12450H - 2.50GHz", "477 GB - Phison
  ESO512GH..." with `CharacterEllipsis` trimming in the badge star columns).
- Home Fan mode expander uses the native `Expander` (`HomeExpanderStyle`) instead of
  `tk:SettingsExpander` — see §4/§15.

## 11. Adaptive layout (Nov 19 — mockups WINUI\MOCKUP\Sizes, widths measured)

Mockup window widths: Size 1 = **1002**, Size 2 = **819**, Size 3 = **624** DIP
(100% scale verified live: physical == UIA DIP). Breakpoints (midpoints):
**wide ≥ 910**, **medium ≥ 720**, **small < 720**. The minimum window width was
lowered 640 → 600 so Size 3 stays reachable.

| Region | Wide | Medium | Small |
|---|---|---|---|
| Shell (MainWindow) | compact icon rail | compact rail | rail gone (`LeftMinimal`); hamburger in the TitleBar (`IsPaneToggleButtonVisible`, `PaneToggleRequested` — WinUI-Gallery `TitleBarWindow.xaml` pattern); back button ALWAYS visible, greyed via `IsBackButtonEnabled` |
| Home overview (Jan 2) | `UsageRoot` 342*/559* split: headers row 0, Overview chassis card (row 1, RowSpan 2, col 0) + UsageGrid 2×2 (row 1, col 1) + Profiles card (row 2, col 1); chassis height = (card width − 56) × 482/624; wordmark `acer` 10px + hostname 14 SemiBold, badge block two star columns (26px logo + 14 SemiBold title / 12 sub) | compact thumb row `OverviewCompactCard` (row 0, span 2; 117×64 thumb + hostname/wordmark + badges), "System Usage" header row 1 span 2, UsageGrid row 2 span 2, Profiles row 3 span 2 | same as medium |
| Profiles / Keyboard Functions (Jan 2) | Profiles = 4 equal star `HomeSegmentToggleStyle` pills in the card right of Overview; Keyboard Functions card 9 tiles one row when card width ≥ **800** (`KbOneRowCardMinWidth`), else 5 + 4 (cols 5-8 collapse, RowSpacing 6) | Profiles full width 4 pills; KB 5 + 4 | same as medium; KB 5 + 4 |
| Fan mode expander (Jan 2) | native `Expander` (header 67: icon 24 + title/desc + 4 segments Padding 28,0; divider 2; increment row 51 with label + 12px value + 166px `FlyoutSliderStyle`; curve card: canvas 176, y labels 0/25/50/75/100%, x labels 40..95°C, five 92px `NumberBox`es in 5 star cells) | segments Padding 14,0 when card < 738; description hidden when card < 630; curve inputs stack (label over full-width NumberBox) when card < 760 | same card-width rules (`ApplyFanLayout`) |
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
- **Adaptive `Grid.SetRow/SetColumn/SetColumnSpan` moves must be restored on the
  way back (Jan 2 defect, fixed).** `ApplyAdaptiveState` moved `UsageHeader` into
  row 1 / column 0 / span 2 for the compact layout but the wide branch only
  restored its Margin, so resizing compact → wide left "System Usage" stacked under
  "Overview" in the left column. The wide branch now sets Row 0 / Column 1 /
  Span 1 explicitly. Regression check: resize 880 → 1018 and confirm the header
  returns to x≈423 (col 1) at the 1002×840 client size.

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

## 15. Home page 1:1 redesign (Jan 2) — SVG KB icons, WinUI fan-curve card

`HomePage.xaml` / `.xaml.cs` rebuilt against the user's 1002×840 mockup. Every number
below was measured from the live render (client 1002×840 @100%, outer 1018×849 cropped
8px left/right + 9px bottom) and compared with the mockup's ink boxes; the comparison
sheet is `renders/CLEV-30/mockup-vs-app.png`. All new styles/brushes live in
`Themes/Chips.xaml` (§8); `Controls/MetricBar.xaml` is new; `Assets/acer-light.png` is new.

### Vertical rhythm (wide, 1002×840 client)

| Band | Measured |
|---|---|
| Page title "Home" | 28 SemiBold ink y85..104, x73..146 (mockup y70..89 — see §10(a)) |
| Section headers "Overview" / "System Usage" | `SectionHeaderTextBlockStyle` 16 SemiBold, Margin **0,-3,0,6** (compact: **0,0,0,5**), ink y135..146 / y136..150 — row height unchanged so cards stay at y157 |
| Cards top | **y157** |
| Overview card | y157..580 (**424h**), x73..413; `HomeCard` Padding **8,16**, spans Grid rows 1–2 |
| Usage cards (GPU/CPU, Fan/Memory & Storage) | y157..330 and y337..510 (**174h**, gap **6**), `HomeMetricCard` Padding **16,16** |
| Profiles card | y517..580 (**64h**), `HomeCard` Padding 16 |
| Keyboard Functions card | y587..678 (**92h**, gap 6), `HomeCard` Padding **16,14**, Margin 0,6,0,0 |
| Fan mode card | y695..814 (**120h** closed: header **67** + 2px divider + increment row **51**), Margin 0,16,0,0 |

`UsageRoot`: Grid `342*/559*`, ColumnSpacing **6**, RowSpacing **0** (rows: headers /
Overview+UsageGrid / Profiles / compact overview). OverviewCard is `Grid.Row=1 RowSpan=2
Col=0`; UsageGrid `Row=1 Col=1` Margin 0,0,0,6; ProfilesCard `Row=2 Col=1`.

### Overview card

| Element | Value |
|---|---|
| Chassis | `ChassisHost` Margin 20,0 inside Padding 8,16; `Height = (OverviewCard.ActualWidth − 56) × 482/624` on `SizeChanged` (image aspect) |
| Wordmark block | StackPanel Spacing **6**, Margin **0,29,0,0**: `AcerLogo` Height **14** (`acer.png` dark / `acer-light.png` light; restored from 10 at the Jan 2 rollback) + `HostNameText` **14 SemiBold** |
| Badges | Grid ColumnSpacing **22**, Margin **0,19,0,0**, two star columns, each Grid `Auto/*`: 26×26 logo + stack (title **14 SemiBold**, sub **12 Regular** `HomeSecondaryTextBrush`, NoWrap + `CharacterEllipsis`) |
| Badge copy (live) | "NVIDIA RTX 3050" / "6GB (Laptop)"; "12th Intel i5" / "i5-12450H - 2.50GHz" (live strings, not the mockup's illustrative "8GB"/"i5-12500H") |

`ApplyThemeAssets` swaps `acer-light.png` when `ActualTheme == Light` (the white
wordmark was invisible on the light card — pre-existing bug fixed).

### System Usage metric cards

Titles `TileTitleTextBlockStyle` **16 Regular** ("GPU", "CPU", "Fan", "Memory & Storage").
Rows `HomeMetricTextStyle` (**14 Regular, LineHeight 20**, `HomeSecondaryTextBrush` — restored to the 45f898c look):

| Card | Barred rows (`HomeUsageMetricRow`: RowSpacing 4, Margin 0,0,0,6 + `MetricBar`) | Plain rows (`HomeUsagePlainRow`: Margin 0,0,0,2) |
|---|---|---|
| GPU | Usage `GpuUsageBar`, Frequency `GpuFreqBar` | Memory Frequency, Junction Temperature |
| CPU | Usage `CpuUsageBar`, Frequency `CpuFreqBar` | Junction Temperature |
| Fan | CPU Fan `Fan1Bar`, GPU Fan `Fan2Bar` | Increment Level, Fan Profile |
| Memory & Storage | Memory `MemoryBar`, Storage `StorageBar` | System Storage, Installed Memory |

`MetricBar` = UserControl Grid Height 4: 2px track Border (`HomeMetricBarTrackBrush`) +
accent fill Border (Height 4, radius 2), `Value` DP 0..100 → `Fill.Width =
ActualWidth × Value/100`, collapsed at ≤ 0. Card height check (rollback numbers):
16 pad + 22 title + 8 gap + 2 barred × (20 + 4 + 4 + 6) + 2 plain × (20 + 2) + 16 pad = 174.

### Profiles card

`HomeCard` Padding 16, 4 equal `*` columns, each a `HomeSegmentToggleStyle` ToggleButton
(Height **32**, MinWidth 0, Padding 8,0, radius 4, hairline `HomeTileBackgroundBrush` /
`HomeTileBorderBrush`, checked = accent fill + on-accent content) with a horizontal
StackPanel Spacing **10**: `FontIcon` **16** + label **14 Regular**. Balanced **EC49**
(Tag `balanced`), Turbo **EC4A** (`turbo`), Battery **EC0A** (`battery`), Quiet **E708**
(`quiet`).

### Keyboard Functions card (SVG PathIcons + Fluent glyphs)

`KbCard` Padding 16,14, Margin 0,6,0,0 → `KbGrid` 9 columns × 2 rows, 9
`HomeKbTileToggleStyle` ToggleButtons (Height **64**, Padding 4,0, radius 4, idle fill
`HomeTileBackgroundBrush`, border `HomeTileBorderBrush`, idle content
`HomeTileIdleForegroundBrush`, checked = accent + on-accent content). Content: StackPanel
Spacing **3** → 24×24 icon box + TextBlock **12 Regular** NoWrap.

| # | Label | Icon | Source | Size |
|---|---|---|---|---|
| 1 | Win-key lock | `PathIcon` (winkey-lock.svg, normalized) | user SVG | 16×16 |
| 2 | Swap Win-Fn | `PathIcon` (swap-win-fn.svg) | user SVG | 18×18 |
| 3 | Fn-key Lock | `PathIcon` (fn-lock.svg) | user SVG | 17×14 |
| 4 | Touchpad | `FontIcon` **EFA5** | Segoe Fluent | 22 |
| 5 | Camera | `FontIcon` **E722** | Segoe Fluent | 21.5 |
| 6 | Airplane | `FontIcon` **E709** | Segoe Fluent | 21.5 |
| 7 | Caps Lock | `PathIcon` (caps-lock.svg) | user SVG | 24.8×10 |
| 8 | Num Lock | `PathIcon` (num-lock.svg) | user SVG | 20.89×11 |
| 9 | Scr Lock | `PathIcon` (scr-lock.svg) | user SVG | 20.81×11 |

- The SVG geometry (from `Icons\Kb-function\*.svg`, read-only) was flattened to path data
  and **origin-normalized** (min-x/min-y subtracted) because `PathIcon` renders raw
  geometry clipped to its Width/Height box. Ink boxes verified in the render: swap 18×18,
  fn 17×14, caps 23×10, num 21×11, scr 19×11, touchpad 21×16, camera 22×21, airplane 22×22.
- The 18 raster `Assets/kb-*.png` files and their csproj Content entries were **deleted**;
  `KbIcons`/`KbIconNames`/`LoadKbIcon`/`UpdateKbIcons`/`KbTile_StateChanged` and the
  theme-swap handler were removed. Vector icons are theme-independent (foreground brush).
- `LayoutKbTiles(cardWidth)` (`KbCard.SizeChanged`): one row of 9 when card width ≥
  **800** (`KbOneRowCardMinWidth`), else 5 + 4 (RowSpacing 6, columns 5–8 collapsed,
  tiles 5–8 moved to row 1). At 1002×840 tiles span x89..961 (90 wide, 6 gap).

### Fan mode expander (native `Expander`, `HomeExpanderStyle`)

`FanExpander` Margin 0,16,0,0, `IsExpanded=True`. Template root Grid carries the VSM
(`ExpandStates`/`ExpandDirectionStates`) and a `CompositeTransform`; content starts
collapsed. Header (`HomeExpanderHeaderStyle`, flat with hover wash, `AnimatedIcon`
ExpandCollapseChevron 16px in a 32px box, Margin 0,0,8,0, `AnimatedChevronUpDownSmallVisualSource`
with `FontIconSource` fallback; VSM setters flip `ExpandCollapseChevron.(muxc:AnimatedIcon.State)`
NormalOn/PointerOverOn/PressedOn/PointerOverOff/PressedOff):

| Header part | Value |
|---|---|
| Row | Grid Height **67**, Padding **16,0,8,0** |
| Icon | 24×24 Grid Margin **3,0,18,0**, `FontIcon` **F42F** FontSize **22.5** |
| Title / desc | "Fan mode" **14 Regular** + `FanDescText` "Switch and modify the fan speed" **12 Regular** `HomeSecondaryTextBrush` |
| Segments | StackPanel Spacing 6, `PointerPressed="FanSegments_PointerPressed"` (sets `e.Handled=true` so the header toggle does not collapse the expander): `FanAuto`/`FanMax`/`FanCustom`/`FanIqst`, `HomeSegmentToggleStyle` Padding **28,0**, Content Automatic/Maximum/Custom/IQST, Tag auto/max/custom/iqst |

Content (StackPanel):
- **Divider** 2px `HomeDividerBrush` (full width).
- **Increment row** Grid Height **51**, Padding **20,0,20,0**: "Increment Level" **14
  Regular**, `FanOffsetLabel` **14 Regular** (`{}{0:0}%` via `TraySliderValueConverter`),
  `FanOffsetSlider` `FlyoutSliderStyle` Width **166** Margin 0,0,6,0, Min 0 Max 100 Step 1,
  `ValueChanged=FanOffsetSlider_ValueChanged`.
- **`CurveDivider`** (2px, Collapsed) and **`CurveSection`** (Collapsed; visible only when
  `State.FanMode == "custom"` in `EchoState`), Margin **20,12,20,20**, Padding **16**,
  radius 4, `HomeTileBackgroundBrush` + 1px `HomeTileBorderBrush`:
  - "Custom curve" **14 Regular** (was SemiBold in the first pass; restored to the old
    SettingsCard header weight) + "Fan speed % at each temperature" **12 Regular**
    `HomeSecondaryTextBrush`.
  - `CurveCanvas` Height **176**, `SizeChanged=CurveCanvas_SizeChanged`: plot insets left
    **42**, right **8**, top **10**, bottom **30**; x linear 40..95 °C, y linear 0..100 %.
    Line `CurveGridH0..H4` / `CurveGridV0..V4` (`HomeChartGridBrush`), `CurveArea` Polygon
    (accent, Opacity **0.16**), `CurveLine` Polyline (accent, StrokeThickness **2**, round
    join/cap), `CurveDot0..4` Ellipse **10×10** accent fill + 2px `HomeChartRingBrush`
    stroke, y labels `CurveY0/25/50/75/100` (Width 36, right aligned, Top y−8), x labels
    `CurveX40..95` (Width 40, centered, Top plotBottom+6, Left clamped [0, w−40]).
  - Inputs: Grid ColumnSpacing 8, 5 `*` cells; each StackPanel `CurveCell40..95`
    (horizontal, Spacing 8, centered) with a 12px label ("40°C"…) + `NumberBox`
    `Curve40..95` Width **92**, MinWidth 0, Min 0, Max 100, `SpinButtonPlacementMode=Compact`,
    `ValueChanged=Curve_ValueChanged`.

Curve behaviour: `CurveTemps {40,55,70,85,95}`, `CurveFallbacks {30,40,65,85,100}`,
`CurveValue` (NaN-safe), `CurrentCurveDuties`, `BuildCurveCsv` →
`40:30;55:30;70:30;85:30;95:100`. `Curve_ValueChanged` re-renders the chart immediately
and debounces **600 ms** before saving state + `SendConfigure` + `RenderCurvePreview`.
`ApplyFanLayout(cardWidth)` (`FanExpander.SizeChanged`): segment Padding **28,0** when card
≥ **738** else **14,0**; `FanDescText` collapsed when card < **630**; curve input cells
stack (vertical, label over stretched NumberBox) when card < **760**.

Live-verified (Jan 2, device Cocoa): Custom segment → hardware `FanMode=2 EcFanMode=6
Detail "fan custom curve active"`, curve card shown with state values 30/30/30/30/100;
NumberBox spin-up 40°C 30→31 → `state.ini FanCurve=40:31;…` + `hardware-cmd.ini
Curve=40:31;…` → helper ack (`RunCurve` interpolates duty per temp); spin-down 31→30
restored; IQST → `FanMode=3 EcFanMode=9 Detail "fan iqst"`, curve hidden, scroll back to
top. Collapse/expand chevron works.

### Adaptive (Home)

`ApplyAdaptiveState(windowWidth)`: Wide ≥ **910**, Medium ≥ **720**, Small < **720**.
Wide: headers row 0 (col 0 / col 1), OverviewCard row 1 col 0 RowSpan 2, UsageGrid row 1
col 1, ProfilesCard row 2 col 1. Compact (small+medium): `UsageOverviewHeader`/`OverviewCard`
hidden, `OverviewCompactCard` row 0 span 2 Margin 0,0,0,20, `UsageHeader` row 1 col 0
span 2 Margin 0,0,0,8, UsageGrid row 2 span 2, ProfilesCard row 3 span 2. The wide branch
**restores** `UsageHeader` to Row 0 / Col 1 / Span 1 (see §11 framework finding).

Verified live renders at client 1002×840 (dark+light, top + custom scrolled), 1424×744
(pane open), 1904×1071, 986×751, 864×751 (+scrolled), 684×751 (+scrolled) — all in
`renders/CLEV-30/`.

### Template / platform findings (load-bearing)

- `HomeExpanderStyle` VSM **must** sit on the template ROOT Grid; on a child element it
  never drives the header chevron state.
- Header segments need `PointerPressed` marked handled, otherwise the `Expander.Header`
  ToggleButton swallows the press and collapses the card instead of switching mode.
- `PathIcon` renders raw geometry clipped to its box → normalize SVG paths to origin and
  set Width/Height to the ink box.
- `NumberBox` (`SpinButtonPlacementMode=Compact`): the spin buttons are a **separate
  transparent column to the right of the bordered TextBox** (up/down RepeatButtons ≈ 40px
  tall each, centred on the row), not inside the box border — a click on the box's right
  edge focuses the text instead (and shows the clear button). A click on the column
  increments/decrements and fires `ValueChanged`.

### Typography rollback (Jan 2, user feedback on the 68a8f84 redesign)

User feedback: *"font sizes are a bit smaller, roll it back to the previous look, dont
change the layout, layout is fine"*. The 68a8f84 layout geometry was kept pixel-for-pixel
(cards top 157, usage 157..330 / 337..510, profiles 517..580, KB 587..678, fan 695..814 at
client 1002×840; compact rows 243/416, 423/596, 603/666, 673/… unchanged) and every text
role the redesign had shrunk was restored to its 45f898c metrics:

| Element | 45f898c old look | 68a8f84 redesign | now (rollback) |
|---|---|---|---|
| Section headers Overview / System Usage | `SectionHeaderTextBlockStyle` 16 SemiBold, Margin 0,0,0,8 | `HomeSectionHeaderTextBlockStyle` 14 SemiBold, Margin 0,-3,0,9 | `SectionHeaderTextBlockStyle` 16 SemiBold, Margin **0,-3,0,6** (compact **0,0,0,5**) — same row height, cards stay at y157 / y243 |
| Metric rows (labels + values, `GpuOffText`) | `BodyTextBlockStyle` 14/20 secondary | `HomeMetricTextStyle` 12/16 | `HomeMetricTextStyle` **14/20** |
| Metric card internals | Padding 16,14; title gap 12; barred RowSpacing 6 / bottom 10; plain 0,2,0,2 | Padding 16,18; title gap 8; RowSpacing 5 / bottom 11; plain 0,0,0,2 | Padding **16,16**; title gap 8; RowSpacing **4** / bottom **6**; plain 0,0,0,2 → 174px card |
| Increment Level value (`FanOffsetLabel`) | 14 Regular secondary | 12 Regular primary | **14** Regular primary |
| Custom curve title | 14 Regular (SettingsCard header) | 14 SemiBold | **14 Regular** |
| Overview acer wordmark | Height 14 | Height 10 | **Height 14** |
| Badge title / sub | BodyStrong 14 SemiBold / Caption 12 | 14 SemiBold / 12 | unchanged |
| Hostname | BodyStrong 14 SemiBold | 14 SemiBold | unchanged |
| Keyboard Functions labels | 12 | 12 | unchanged |
| Fan mode title / desc | 14 / 12 (SettingsCard header/desc) | 14 / 12 | unchanged |
| Profiles labels / icons | 12 / 20 | 14 / 16 | unchanged (they grew, not shrank) |
| Chart axis/input labels | — (no labelled chart) | 12 | unchanged |

`HomeSectionHeaderTextBlockStyle` was removed (headers use the shared style again); the
wide branch of `ApplyAdaptiveState` sets the header margin to 0,-3,0,6 and the compact
branch to 0,0,0,5 so the 16px line box keeps the header rows at their 68a8f84 heights.
Re-verified live: card boundary rows at 1002×840, 1424×744, 1904×1071, 1002×760, 864×751
and 684×751 are identical to the 68a8f84 renders (only text ink rows moved); no clipping
or wrapping regressions in Swap Win-Fn, Memory & Storage rows, System Storage ellipsis
(1002/1309/1440 widths), Keyboard Functions row, Fan mode header or the curve card.

## 16. Monitors page (Jan 2) — PowerToys PowerDisplay port

Third tray-flyout page, transcribed 1:1 from the user's 393×495 mockup and built from
the same `FlyoutMetrics` / `Chips.xaml` toolkit. `LaptopTabButton` was renamed
**System** (label only; state keys `LastPage=laptop`, `ShowLaptopPage` stay for
back-compat, `LastPage=system` is also parsed). New `TrayMonitorsTabPage.xaml` hosts
`MonitorsHost` inside `PageScroll`; `TrayFlyoutWindow.RenderMonitors` builds the
content. New `Services/MonitorService.cs` is the data layer.

### Metrics (`FlyoutMetrics Mon`, cloned from `Lap`)

| Token | Value | Mockup |
|---|---|---|
| `PageBottomPad` / `SectionGap` | 15.5 / 14.0 | footer gap / section rhythm |
| `TileH` | 63.0 | Mode tiles 124..186 (62h + 1 stroke) |
| `TileIconFont` | 14.0 | 28×14 ink box for the stacked monitor glyphs |
| `CardPadBottom` | 9.0 | Controls card bottom padding |
| panel size | 395×496 (dark), Extend mode | mockup 393×495; 395 kept so the window does not resize on tab switch |

Measured live at 1x: footer separator y447, card top 229, card bottom ~430, tiles
124..186, slider dot centres 278.5/312.5/346.5/409.5, toggle bbox 336..375 × 62..81,
active-tab pill 339..361 × 43..45 — all within 1–2 px of the mockup.

### Sections (top to bottom)

1. **Link brightness** — `E71B` Link icon + label + `CreateToggle(State.MonitorLinked)`;
   ON makes the Brightness sliders move together (PowerDisplay
   `LinkedBrightnessPlanner` semantics: seed = percent of the first monitor in
   DisplayNumber/Id order, applied to every monitor with brightness capability).
2. **Mode** — `E7F4` + four `FlyoutTileStyle` tiles tagged `DisplayMode`:
   PC screen (`E7F7` + dim `E7FB`), Duplicate (`E7F7` + `E7F9`), Extend (`E7F7` +
   `E7FA`), 2nd screen (dim `E7F7` + `E7F9`); inactive half at Opacity 0.4, right icon
   Margin 0,-2,0,0, StackPanel Spacing 4. The checked tile is always the *actual* mode
   from `MonitorService.DetectMode()`; a click calls
   `SetDisplayConfig(SDC_TOPOLOGY_* | SDC_APPLY)` and waits up to 3 s for the topology
   to land. The flyout suppresses its deactivation-hide during the switch so the next
   click lands on the same window.
3. **Controls** — `E713` + one `FlyoutCard` (Padding `CardPadX/CardPadTop/CardPadX/CardPadBottom`),
   one group per present monitor: name (`FlyoutMonitorNameTextStyle`, height `LabelRowH`),
   then E706 Brightness / E793 Contrast / E767 Volume rows via `ClickableIconRow`. Only
   rows the monitor reports are shown (built-in: brightness only; external H24G30F: B/C/V).
   States: "Reading displays...", "No displays detected", "This display reports no
   brightness, contrast or volume control."

### Data layer (`MonitorService`)

- Enumeration: `EnumDisplayMonitors`/`GetMonitorInfoW` → child device via
  `EnumDisplayDevicesW(gdi, 0)` → id `MONITOR\<hwid>\{4d36e96e-...}\000N`; EDID name from
  `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\<hw>\*\Device Parameters\EDID` (0xFC
  descriptor, "H24G30F"); internal panel has no name descriptor → "Built-in display".
- Built-in vs external: internal = WMI `root\WMI WmiMonitorBrightness` instance name
  match (hardware id CMN1521, also persisted as `InternalHardwareId` so hot-plug keeps
  classifying it). Built-in brightness via `WmiMonitorBrightnessMethods.WmiSetBrightness`
  (Timeout 0); external brightness/contrast/volume via dxva2.dll DDC/CI
  `GetVCPFeatureAndVCPFeatureReply` / `SetVCPFeature` (VCP 0x10 / 0x12 / 0x62, percent
  over max, physical monitor opened per call, 3 retries).
- Writer: one background thread, latest-value-wins coalescing per (monitor, control);
  `HasPendingWrites` gates the 5 s external-change refresh so a poll never fights a drag.
- Live refresh: 1 s cheap topology poll (hot-plug, Win+P, mode change) triggers
  `RefreshAsync` + `Changed`; on the Monitors page a 5 s refresh picks up external
  changes (e.g. the monitor's own buttons) unless a slider moved in the last 1.5 s.
- Persistence: `state.ini [Monitors]` — `Linked`, `RestoreOnStartup`,
  `InternalHardwareId`, `Count`, `M<i>.Id/Name/Brightness/Contrast/Volume` (last
  brightness/contrast/volume written per monitor, debounced with the rest of state).
- Boot restore: `MainWindow.StartMonitorStartupRestore()` runs in the `--background`
  boot path (scheduled task `ClevoKbHelper`, ONLOGON): seed internal id → arm remembered
  values → `RefreshAsync` → retry up to 5× (2 s, 4 s backoff) while a present monitor
  still has a pending restore. `RefreshCore` applies pending brightness to every
  present monitor with brightness capability; failed writes stay pending and re-arm.
  Cold-boot DDC can lag (`caps=---` at 12:34:04 real boot), which is why the arming and
  retry exist; the log lines `monitors: restore '<name>' brightness=N ok=…`,
  `restore pass done, pending=…`, `startup restore armed=… pending=… retries=…` are
  the evidence trail.
- `DisplayMode` → `SDC_TOPOLOGY_INTERNAL/CLONE/EXTEND/EXTERNAL`; on this hybrid
  iGPU+dGPU machine `Duplicate` is not supported by the display stack — Windows accepts
  the call and lands on a single display (Win+P → Duplicate behaves identically); the
  tiles reflect the resulting real mode and the log records
  `monitors: Duplicate is not supported across these adapters; Windows fell back to …`.

### Layout dialog

`TrayLayoutDialog` gained "Show Monitors page" (state `TrayShowMonitorsPage`, default
true); the empty-state warning now reads "All pages are off — the flyout will show an
empty state." Reset re-enables all three pages.

### Not ported from PowerDisplay (out of mockup scope / unsupported here)

Colour temperature, rotation, input source (VCP 0x60), power state (VCP 0xD6), custom
VCP features, named profiles, tray-icon mouse-wheel brightness, monitor hide/blacklist,
light-sensor "LightSwitch", CLI (`PowerDisplay.Cli` + IPC pipe), telemetry, crash
recovery. This panel reports `caps=BCV` only, so input source / power state / colour
temperature would have nothing to drive anyway.

## 17. Flexikey page (Jan 2) — CC40 Flexikey port, Wave 2 engine wired

New top-level page (`FlexikeyPage.xaml/.cs`) reachable from the NavigationView item
**Flexikey** (tag `flexikey`, `FlexikeyNavItem`, glyph **E92E** keyboard-with-keys)
between Power and the External devices group. PageIndex: home 0, effects 1, battery 2,
flexikey 3, external 4, settings 5. Built from `PageShell` + `SectionCard` + the shared
Chips.xaml styles only; no per-page Style definitions. The page renders only from
`FlexikeyService.Instance.State` and mutates through the service, which owns storage,
the kb.dll/HKFltrLib driver apply, DCHU enable bits, mouse macro recording/playback and
filter-log statistics.

### Files

- `FlexikeyPage.xaml` / `FlexikeyPage.xaml.cs` — the page (views, editors, lists).
- `Controls/FlexikeyKeyboard.cs` — `FlexikeyKeyCatalog` (built-in layout → stable key
  ids `k0..k101`, human labels, PS/2 set-1 scancodes with `57344` extended prefix;
  Fn/Menu/Copilot follow CC40's table) + `FlexikeyKeyboard` interactive key grid.
- `Services/FlexikeyModels.cs` — `FlexikeyActionType` (None/ExpressKey/LaunchApp/
  ExpressText/Disable), `FlexikeyDeviceType`, `FlexikeyMakeBreak`, `FlexikeyMacroStep`,
  `FlexikeyAssignment`, `FlexikeyProfile`, `FlexikeyKeyStat` (heat level 1..5),
  `FlexikeyMouseStep`/`FlexikeyMouseMacro`, `FlexikeyState`, `FlexikeyMouse` button
  table (Left/Right/Middle/Backward/Forward, CC40 masks 1/4/16/64/256).
- `Services/FlexikeyService.cs` — singleton engine facade: own store
  `%LOCALAPPDATA%\ClevoKb\flexikey.xml` (CC40 XML schema) + `flexikey-macros.xml`,
  profile/assignment/mouse mutators, `SetEnabledAsync`, DCHU readback + OutLog
  `clevofnkey^205` (Fn+Backspace) sync, statistics log pump, import/export.
- `Services/FlexikeyXml.cs` — CC40-compatible `<root Active>`/`Profile_n`/`Set_n`/
  `Index_n`/`StartKey`/`Text`/`SendKey` reader/writer, sidecar macro store, stock
  messages (`The format is not correct in this profile!`, max 12 profiles).
- `Services/FlexikeyEngine.cs` — driver apply: `ClearFilterMacro`(+`_Mouse`),
  `EnableFilter`/`DisableFilter`, keyboard triple registration (`[key]`,
  `[57463,key]`, `[57464,key]` via `CreateMacroKeyEx`/`CreateStringKey`/
  `CreateMacroKey`/`CreateFilterSysEvent`), mouse `*_Mouse` variants, recorded mouse
  macros via HKFltrLib MOUSE nodes, `StartLog`/`StopLog`/`ReadLog`, `ClearAndDisable`.
- `Services/FlexikeyInput.cs` — `FlexikeyMouseRecorder` (WH_MOUSE_LL on a dedicated
  message-loop thread; ignores clicks on PackagedCocoa windows) and
  `FlexikeyMousePlayer` (SendInput replay).
- `Services/FlexikeyNative.cs` — kb.dll (20 exports + ClevoKB/ClevoKeyEx structs),
  HKFltrLib subset, InsydeDCHU P/Invoke. `Assets/Flexikey/kb.dll` and `HKFltrLib.dll`
  are copied to the output root beside `PackagedCocoa.exe`.
- `Themes/Chips.xaml` — "Flexikey (Jan 2)" block: `FlexiKeycapToggleStyle`,
  `FlexiKeyDotStyle`, `FlexiBodySecondaryTextStyle` (14 Regular secondary),
  `FlexiCaptionTextStyle` (12 Regular secondary), `FlexiIconStyle` (16 secondary),
  `FlexiRowDividerStyle` (1px `CardStrokeColorDefaultBrush`).

### Page structure

| Block | Recipe |
|---|---|
| Enable card | `SectionCard` row: `CardIcon` E92E · title "Enable Flexikey" `TileTitleTextBlockStyle` 16 Regular · caption 12 `FlexiCaptionTextStyle` "Use Fn+Backspace to enable or disable Flexikey" · `ToggleSwitch` right (OnContent/OffContent empty). Toggling calls `FlexikeyService.SetEnabledAsync` (profile flags + DCHU (1,8)/(1,9) + registry + driver apply). |
| Views | `SelectorBar` `ViewSelector`: Keyboard Macro · Statistics · Mouse Macro (`SelectorBarItem`; `KeyboardMacroView`/`StatisticsView`/`MouseMacroView` StackPanels toggle Visibility; switching views calls `PageShell.ScrollToTop()`; statistics view starts/stops the filter log + 1s refresh timer). |
| Profile card | `SectionCard` Grid [Auto "Profile" 14 secondary · `tk:WrapPanel` of pills · toolbar]: pills are `HomeSegmentToggleStyle` ToggleButtons Padding 16,0 MinWidth 88, 14px label, checked = accent; toolbar = `GhostIconButton` + `InlineIcon`: E710 new, E70F rename, E74D delete (disabled at 1 profile; new disabled at 12), 1×20 divider, E8B5 import, E8C5 export. Add/rename use a `ContentDialog` with a `TextBox`; delete confirms with a `ContentDialog`. Import/export use `FileDialogService` (XML filter) with CC40's schema. |
| Keyboard section | header 16 SemiBold "Keyboard" + `SectionCard`: caption row ("Select a key to edit its Flexikey assignment" + accent-dot "Assigned" legend; second caption "Scroll sideways to see all keys" appears only while `FlexikeyKeyboard.IsOverflowing`) + `FlexikeyKeyboard` |
| `FlexikeyKeyboard` | Built-in layout (`Assets/keyboard-builtin.json`, 102 keys, 18.84u × 5.57u) drawn on a Canvas at Unit 53.5 (1008×298 + 4 pad) inside a `Viewbox`. Each key = `ToggleButton` with `FlexiKeycapToggleStyle` (radius 4, `ControlFillColorSecondaryBrush` resting, hover Tertiary, pressed Default, checked = accent fill + on-accent legend); legend 12px (base legend of shifted pairs, "Caps Lock"/"Num Lock" wrap, Win/Copilot/Space labels). Assigned keys carry a 6px accent dot top-right (`FlexiKeyDotStyle`); the selected key is accent-filled and hides its dot. Viewbox width = max(860, card inner width) inside a horizontal `ScrollViewer`: fits 1:1 at ≥860, scrolls sideways (scrollbar visible + hint) below — 1002 window fits (874), 880 (752) and 700 (572) scroll; vertical wheel bubbles to the page scroller. `SetSelectedKey` / `SetAssignedKeys` / `KeyClicked` / `OverflowChanged`. |
| Key assignment editor | header 16 SemiBold + `SectionCard`. Empty state: E92E 24, "No key selected" 14 SemiBold, caption 12. Editor: `KeyCap` chip (Height 32, 14 SemiBold) + "Key X" 14 SemiBold + status caption ("Not assigned" / "Assigned · Express Key → Y" / "Assigned · Express Text" / "Assigned · Disable" / "Assigned · Launch App") + remove `GhostIconButton` E74D (enabled only when assigned). Row "Action type" 14 secondary + `HomeSegmentToggleStyle` segments Express Key / Express Text / Disable (Padding 14,0). Type panels: Express Key → `ComboBox` "Target key" (MinWidth 220, MaxWidth 340, all 102 keys) + second row `CheckBox` "Enable delay" + `TextBox KeyDelayBox` (width 72, default "50", 1–2000 ms) mapped to `IsKeypressDelay`/break-step `DelayMs`; Express Text → `TextBox` MaxLength 128 + "Send key" `ComboBox SendKeyCombo` (None/Enter/Tab/Space/Backspace/Esc → SendKey make+break steps); Disable → E711 + "Pressing this key will do nothing." Bottom-right: Revert (visible when dirty) + Apply (`AccentButtonStyle`, enabled when the draft is valid and dirty). |
| Assigned keys | header 16 SemiBold + count caption ("4 keys"); `SectionCard` Padding 0 with rows Padding 16,10 ColumnSpacing 12: key chip column 112 (`KeyCap` Height 26 MinWidth 44, 12px) · value 14 SemiBold + type caption 12 · edit E70F / delete E74D `GhostIconButton`; 1px `FlexiRowDividerStyle` between rows; sorted by keyboard order; empty state E71D "No keys assigned in this profile". |
| Statistics | header 16 SemiBold + Reset button (E777, `AutomationId ResetStatisticsButton`); summary `SectionCard` 3 columns (caption 12 + `SubtitleTextBlockStyle` 20 SemiBold): Total presses / Keys tracked / Most used key; list card Padding 0 rows: key chip column 96 (`KeyCap` MinWidth 44) · `Controls/MetricBar` (Value = count / max × 100) · right stack: count 14 SemiBold + "Heat N" caption 12 (level 1..5 from CC40 thresholds ≤4/≤8/≤12/≤16/>16), tooltip "N presses · heat level H/5"; empty state E9D9 when total = 0. |
| Mouse Macro | header 16 SemiBold. "Mouse buttons" `SectionCard`: `tk:WrapPanel MouseButtonHost` of `HomeSegmentToggleStyle` pills (Left/Right/Middle/Backward/Forward; accent dot when assigned) + editor (`MouseEditorPanel`: `KeyCap` chip + "Button X" + status caption + remove E74D; segments Express Key / Express Text / Disable / Launch App; Express Key → `MouseMacroCombo` (Key press → target key, or a recorded macro) + `MouseTargetKeyCombo` (only for key press); Express Text → `MouseExpressTextBox` + `MouseSendKeyCombo`; Disable → note; Launch App → `MouseAppPathBox` path text box; Revert/Apply). "Recorded macros" `SectionCard`: hint caption + Record button (`AccentButtonStyle`, E7C8/Stop E71A, `AutomationId RecordMacroButton`) + list rows: E962 16 (`FlexiIconStyle`) · name 14 SemiBold + summary caption 12 (+ " · bound to <button>") · duration 14 secondary · play E768 / delete E74D `GhostIconButton`; empty state E962 "No mouse macros yet". |

### Engine behaviour

- **Storage & ownership**: PackagedCocoa writes its own `%LOCALAPPDATA%\ClevoKb\flexikey.xml`
  and `flexikey-macros.xml`; CC40's `C:\ComboKey\profile.xml` is never touched.
  Export writes all profiles in CC40's schema; import replaces the profile list
  (stock parity, error `The format is not correct in this profile!`).
- **Enable**: toggle writes the active profile's `IsKbEnable`/`IsMouseEnable`, mirrors
  DCHU AppSettings `(1,8)`/`(1,9)` (helper `setflexikey` action with readback, direct
  InsydeDCHU fallback), writes `HKCU\Software\ControlCenter2.0\FlexiKey`, then applies
  or clears the filter. `FlexikeyService.Initialize()` runs at app startup and
  subscribes read-only to EventLog `OutLog`/`PowerBIOSServer_Out`; `clevofnkey^205`
  (Fn+Backspace from FnKey.exe) re-reads both DCHU bits and applies/clears after 300 ms.
- **Driver apply**: `ClearFilterMacro` + `ClearFilterMacro_Mouse`, enable/disable per
  device flag, keyboard triple registration (`[key]`, `[57463,key]`, `[57464,key]`),
  mouse button actions through kb.dll's `*_Mouse` exports, recorded mouse macros through
  HKFltrLib MOUSE nodes (`AddKeyCode` type 1 + `AddFilterMacro`). Launch App uses
  CC40's `CreateFilterSysEvent` AppEventId (256+); the SYSEVENT consumer is still
  unknown (open question from the native spec).
- **Mouse macros**: Record starts a WH_MOUSE_LL hook on its own message-loop thread
  (clicks on PackagedCocoa windows are ignored); Stop saves a macro with make/break
  steps + delays into `flexikey-macros.xml`. Play replays through SendInput. Binding a
  macro to a mouse button registers it as a MOUSE-node macro in the driver.
- **Statistics**: shown view starts the kb.dll filter log and polls `GetFilterLog`
  once per second; Reset stops/starts the log and clears counts; leaving the view
  stops logging. Counts only populate while Flexikey is enabled (the driver logs keys
  through the enabled filter).
- **Helper**: `HardwareMonitor.h/.cpp` adds `flexikeyKb`/`flexikeyMouse` to the
  snapshot telemetry (`FlexikeyKb=`/`FlexikeyMouse=`) and a `setflexikey` command
  action writing DCHU `(1,8)`/`(1,9)` with readback verify.

### Icons (Segoe Fluent Icons [S6])

Nav/page **E92E**; enable/toolbar **E710** add, **E70F** edit, **E74D** delete, **E8B5** import,
**E8C5** export; editor **E711** disable note; statistics **E777** reset, **E9D9** empty;
mouse **E962** mouse/empty, **E7C8** record, **E71A** stop, **E768** play; assigned empty **E71D**.

### Verification

Wave 1 renders remain in `renders/CLEV-35/` (30 view renders + 12 editor states).
Wave 2 live renders (real engine, assignments/statistics/mouse macros, dark + light)
are in `renders/CLEV-36/`. Alignment gate: `Tools/Verify-PageAlignment.ps1` includes
`Flexikey` in `$pages`/`$pageTitles`.

## 18. Fn Key page (Jan 2) — stock FnKey.exe feature surface, tray parity, dialogs

New top-level page (`FnKeyPage.xaml/.cs`) reachable from the NavigationView item
**Fn Key** (tag `fnkey`, `FnKeyNavItem`, user `fn-lock.svg` as a 17×14 `PathIcon`,
same normalized geometry as Home) right after Flexikey. PageIndex: home 0, effects 1,
battery 2, flexikey 3, fnkey 4, external 5, settings 6. Built from `PageShell` +
`SectionCard` + shared Chips.xaml styles; the only new styles are the four Fn Key
styles in `Themes/Chips.xaml` ("Fn Key (Jan 2)" block). The page renders the stock
`FnKey.exe` feature surface from `Services/FnKeyCatalog.cs` (labels, triggers, OSD
texts, glyphs, 18 locales, 5 power modes, 4 GPU modes) and mutates only through
existing PackagedCocoa paths (`Services/FnKeyActions.cs`).

### Files

- `FnKeyPage.xaml` / `FnKeyPage.xaml.cs` — the page: wired tiles, fan-mode segments,
  State-only list, tray-menu parity (power modes + OSD), GPU Switch list, tray
  State-only rows, language chips, dialog previews, InfoBar notice, 1 s state echo.
- `Services/FnKeyModels.cs` — `FnKeyPowerMode` (Quiet 0, PowerSaving 1, Performance 2,
  Entertainment 3, QuietPlus 4), `FnKeyPowerModeInfo`, `FnKeyLocale`, `FnKeyGpuMode`,
  `FnKeyFunctionInfo`, `FnKeyTrayItemInfo`, `FnKeyDgpuDialogResult`.
- `Services/FnKeyCatalog.cs` — single source of truth: `PowerModes` (5), `Locales`
  (18, `ja_ep` hidden), `GpuModes` (4), `Functions` (23; 16 wired + 7 state-only),
  `TrayStateOnly` (Battery Save, Open ControlCenter 3.0 = N/A, System Update).
- `Services/FnKeyActions.cs` — `IsLockOn`, `ToggleLockKey` (CC40 `keybd_event` scan 69,
  extended flag), `ApplyPowerModeAsync` (profile + optional dGPU detach through one
  `HardwareBridge.SendProfile` call; Power Saving / Quiet+ ask first when
  `DgpuAskBeforeSwitch`), `CyclePowerModeAsync` (0→1→2→3→0), `SetFanMode`
  (`SendConfigure`), `ToggleBacklight` (`State.Mode` off / `LastEffectMode`),
  `StepBacklight` (±64 on `State.Brightness` 0..255), `OpenControlCenter`
  (`ShowFromTray`).
- `Services/FnKeyDialogs.cs` — stock `ContentDialog`s with stock texts (title
  "Control Center"): `ShowGpuSwitchRestartAsync` (OK/Cancel; `RestartComputer()` runs
  `shutdown.exe -f -r -t 0` only for an explicit caller OK), `ShowPowerSavingConfirmAsync`,
  `ShowTurnOffNvAsync` (Quiet+; "Run the NVIDIA GPU" / "Close the NVIDIA GPU", Close
  checked by default, "Don't remind me again" checkbox), `ShowFlexiChargerReminderAsync`
  (Enable / No, Thanks.), `ShowReminderPermanentlyAsync`, `ShowBatteryTempWarningAsync`
  (stock Japanese literal + English translation line). Stock typo "NVIDA" corrected to
  "NVIDIA".
- `Themes/Chips.xaml` — "Fn Key (Jan 2)" block: `FnKeyTileToggleStyle` (BasedOn
  `HomeKbTileToggleStyle`, Width 116), `FnKeyActionTileStyle` (Button 116×64, same
  chrome, hover/pressed, no checked state), `FnKeyStateBadgeStyle` (rounded badge),
  `FnKeyRowIconStyle` (FontIcon 20 secondary).
- `MainWindow.xaml` / `.xaml.cs` — `FnKeyNavItem`, PageIndex/PageType mapping.
- `Tools/Verify-PageAlignment.ps1` — `Fn Key` added to `$pages` / `$pageTitles`.

### Page structure

| Block | Recipe |
|---|---|
| Fn Key functions | Section header 16 SemiBold + caption. Card 1 (`SectionCard`): `tk:WrapPanel` of 16 wired tiles, 8 per row at 1080 content width (116px each, gap 8). Toggle tiles (`FnKeyTileToggleStyle`, checked = accent): Fan speed (Fn+F1, Maximum ↔ Automatic), Touchpad, Camera, Airplane, Backlight, Flexikey, Fn-key Lock, Win-key lock, Swap Win-Fn, Caps Lock, Num Lock, Scr Lock — each shows live state from `HardwareBridge.Read()` or `GetKeyState` and calls its existing action (`SendTouchpad`, `SendCamera`, `SendAirplane`, `SendKeySettings`, `FlexikeyService.SetEnabledAsync`, `keybd_event`, `State.Mode`). Action tiles (`FnKeyActionTileStyle`): Power mode (Fn+3 cycle), Control Center, Backlight down (Fn+-), Backlight up (Fn++). Icons: six user SVGs as `PathIcon` (Fn-key Lock, Win-key lock, Swap Win-Fn, Caps Lock, Num Lock, Scr Lock — same geometry as HomePage) and verified Segoe Fluent glyphs for the rest (Fan speed F42F, Touchpad EFA5, Camera E722, Airplane E709, Power mode E9E9, Control Center E80F, Backlight ED39, Backlight down ED3A, Backlight up ED39, Flexikey E92E). Fan mode row: 22px glyph · "Fan mode" 14 + stock OSD caption 12 · `HomeSegmentToggleStyle` pills Automatic / Maximum / Custom / IQST (`SendConfigure`). Card 2: "State only" header + caption + `StateOnlyHost` rows. |
| State-only row | `AddStateRow`: 24px icon box (Fluent glyph 20 secondary; icon-less for Insert per icons.md) · label 14 + trigger/OSD caption 12 + wiring caption 12 (0.8 opacity) · right badge `FnKeyStateBadgeStyle` ("State only" / "N/A"); rows separated by `FlexiRowDividerStyle`. Seven rows: Camera mic, Insert, Mic mute, GPU OC, Docking, Silent mode, FlexiAccess. |
| Tray menu | Section header + caption. "Power modes" card: description + 5 equal-width `HomeSegmentToggleStyle` pills (Quiet E708, Power Saving E8BE, Performance EC4A, Entertainment E9E9, Quiet+ E708; Tags 0..4). Pills call `FnKeyActions.ApplyPowerModeAsync`; Power Saving / Quiet+ open the dGPU confirmation when `DgpuAskBeforeSwitch` is on; checked pill follows `State.PowerProfile`. "OSD" card: `CardIcon` E7F4 · "OSD" 14 + caption · `ToggleSwitch OsdToggle` right (`State.OsdEnabled`, `SaveState`, `SyncPageState`, `OsdMasterToggled`). "GPU Switch" card: 4 state-only rows (iGPU E950, dGPU E7F4, MSHybrid / Dynamic E7F8). `TrayStateOnlyHost`: Battery Save (F432, State only), Open ControlCenter 3.0 (E8A7, N/A), System Update (E777, State only). |
| Language | Section header "Language" + caption + card with `tk:WrapPanel LocaleHost`: 18 `KeyCap` chips (stock labels, `ja_ep` at 0.55 opacity, tooltip = locale tag). |
| Dialogs | Section header "Dialogs" + caption ("Stock FnKey prompts as WinUI ContentDialogs … previews never apply a change"). Card rows (icon 20 · title 14 + stock text caption 12 · right button(s)): GPU switch restart → Show; NVIDIA GPU confirmation → Power Saving… / Quiet+…; FlexiCharger reminder → Show; Battery temperature reminder → Show. Previews open `FnKeyDialogs` and, when OK is chosen, show an InfoBar notice stating nothing was applied; they never restart or change state. `NoticeBar` InfoBar (`IsClosable`) at the top of the page. |

### Wiring vs state only

- **Wired (existing PackagedCocoa paths only)**: Fan speed / fan mode segments
  (`SendConfigure`), Touchpad (`SendTouchpad`), Camera (`SendCamera`), Airplane
  (`SendAirplane`), Fn-key Lock / Win-key lock / Swap Win-Fn (`SendKeySettings`),
  Caps / Num / Scr Lock (`keybd_event` scan 69), Flexikey (`FlexikeyService.SetEnabledAsync`),
  Backlight on/off (`State.Mode` + `LastEffectMode`), Backlight up/down
  (`State.Brightness` ±64), Power mode cycle (0→1→2→3→0) and tray power modes 0..4
  (`SendProfile`), OSD toggle (`State.OsdEnabled`), Control Center tile
  (`ShowFromTray`). No new EC / DCHU / IOCTL writes were added.
- **State only (reserved for the Fn-event engine)**: Camera mic, Insert, Mic mute,
  GPU OC, Docking, Silent mode, FlexiAccess; tray Battery Save, System Update; GPU
  Switch iGPU / dGPU / MSHybrid / Dynamic; language selection (English-only app).
  Open ControlCenter 3.0 is N/A (PackagedCocoa replaces Control Center).
- **Dialogs** are reusable by the engine: `ShowGpuSwitchRestartAsync` returns true only
  on explicit OK; `RestartComputer()` is a separate call. `ShowTurnOffNvAsync` /
  `ShowPowerSavingConfirmAsync` return `(Confirmed, CloseGpu, DontAsk)`.

### Verification

Renders (dark + light, 1440×753) are in `renders/CLEV-42/`: `01_functions_top`,
`02_state_only`, `03_tray_menu`, `04_gpu_switch`, `05_language_dialogs`,
`06_dialog_restart`, `07_dialog_powersaving`, `08_dialog_quietplus`,
`09_dialog_flexicharger`, `10_dialog_batterytemp`, `11_notice_bar` (each `dark_`/`light_`).
Alignment gate: `Tools/Verify-PageAlignment.ps1` includes `Fn Key` in
`$pages`/`$pageTitles` (PASS at 1315×642 and 1600×900, spread 0). Live UIA/readback
results are in `reports/CLEV-42.md`.
