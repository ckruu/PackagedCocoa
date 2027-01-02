using ClevoKbGui.Controls;
using Microsoft.UI;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace ClevoKbGui
{
    /// <summary>One selectable pill (effect mode or static colour source).</summary>
    public sealed class ModePill : INotifyPropertyChanged
    {
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ModePill(string key, string label, bool isSelected = false)
        {
            Key = key;
            Label = label;
            _isSelected = isSelected;
        }

        public string Key { get; }
        public string Label { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                Raise(nameof(IsSelected));
            }
        }

        private void Raise([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
    }

    /// <summary>One editable colour chip in the effect palette strip.</summary>
    public sealed class PaletteChip : INotifyPropertyChanged
    {
        private Color _color;
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public PaletteChip(Color color, bool isSelected = false)
        {
            _color = color;
            _isSelected = isSelected;
        }

        public Color Color
        {
            get => _color;
            set
            {
                if (_color == value)
                {
                    return;
                }

                _color = value;
                Raise(nameof(Brush));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                Raise(nameof(RingBrush));
            }
        }

        public Brush Brush => new SolidColorBrush(_color);
        public Brush RingBrush => new SolidColorBrush(_isSelected ? Colors.White : Color.FromArgb(0, 0, 0, 0));

        private void Raise([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
    }

    /// <summary>One swatch in the Recent / Built-in colour grids.</summary>
    public sealed class ColorSwatch : INotifyPropertyChanged
    {
        private readonly Color _colour;
        private bool _isCurrent;

        public event PropertyChangedEventHandler? PropertyChanged;

        public ColorSwatch(Color colour, bool isCurrent)
        {
            _colour = colour;
            _isCurrent = isCurrent;
        }

        public Color Colour => _colour;

        public bool IsCurrent
        {
            get => _isCurrent;
            set
            {
                if (_isCurrent == value)
                {
                    return;
                }

                _isCurrent = value;
                Raise(nameof(RingBrush));
                Raise(nameof(CheckVisibility));
                Raise(nameof(CheckBrush));
            }
        }

        public Brush Brush => new SolidColorBrush(_colour);
        public Brush RingBrush => new SolidColorBrush(_isCurrent ? Colors.White : Color.FromArgb(0, 0, 0, 0));

        // Exactly one swatch (the active colour) carries the checkmark.
        public Visibility CheckVisibility => _isCurrent ? Visibility.Visible : Visibility.Collapsed;

        // Contrast the checkmark against the swatch colour.
        public Brush CheckBrush
        {
            get
            {
                var luminance = (_colour.R * 299 + _colour.G * 587 + _colour.B * 114) / 1000;
                return new SolidColorBrush(luminance > 150 ? Colors.Black : Colors.White);
            }
        }

        private void Raise([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
    }

    /// <summary>One time-of-day point in the dynamic schedule.</summary>
    public sealed class SchedulePoint : INotifyPropertyChanged
    {
        private TimeSpan? _time;
        private Color _color;
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public SchedulePoint(TimeSpan time, Color color)
        {
            _time = time;
            _color = color;
        }

        public TimeSpan? Time
        {
            get => _time;
            set
            {
                if (_time == value)
                {
                    return;
                }

                _time = value;
                Raise(nameof(Time));
                Raise(nameof(Label));
            }
        }

        public Color Colour
        {
            get => _color;
            set
            {
                if (_color == value)
                {
                    return;
                }

                _color = value;
                Raise(nameof(Brush));
                Raise(nameof(Label));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                Raise(nameof(RingBrush));
            }
        }

        public Brush Brush => new SolidColorBrush(_color);
        public Brush RingBrush => new SolidColorBrush(_isSelected ? Colors.White : Color.FromArgb(0, 0, 0, 0));

        public string Label => $"{(Time?.Hours ?? 0):00}:{(Time?.Minutes ?? 0):00} - #{StateStore.ToHex(Colour)}";

        private void Raise([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name!));
    }

    public sealed partial class EffectsPage : Page
    {
        /// <summary>Preset swatches for the Static page (Built-in colors).</summary>
        public static readonly Color[] BuiltInColors =
        {
            FromHex("#1FDDEE"), FromHex("#00E77F"), FromHex("#21E786"), FromHex("#71E62F"), FromHex("#6DFF00"),
            FromHex("#FFE81A"), FromHex("#FF9C7A"), FromHex("#FF9100"), FromHex("#FE1B1B"), FromHex("#FF1D77"),
            FromHex("#EE2BFF"), FromHex("#8E2BFF"), FromHex("#1B31FF"), FromHex("#1D7AFE"), FromHex("#2E9CB5"),
        };

        private static Color FromHex(string hex) =>
            StateStore.ParseColorSafe(hex.TrimStart('#')) ?? Colors.Gray;

        private MainWindow? _shell;
        private bool _updatingUi;
        private int _selectedChip;
        private int _selectedScheduleRow = -1;
        private string _pickerTarget = "static";
        private bool _narrowLayout;
        private DispatcherQueueTimer? _recentDebounce;
        private Color? _pendingRecent;
        private readonly SolidColorBrush _hexSwatchBrush = new(Colors.Transparent);
        private DispatcherQueueTimer? _hwTimer;
        private bool _bootEffectBusy;
        private bool _sleepTimerBusy;
        private bool _sleepDraftDirty;

        public EffectsPage()
        {
            InitializeComponent();
            HexSwatch.Background = _hexSwatchBrush;
            UpdatePreviewState(StateStore.FromRgb(0x00, 0x00, 0xFF), 100, true);
            // Page_SizeChanged was authored but never wired — the narrow stack
            // (customization under the picker) only ran if something
            // subscribed. The Page element resizes with the window, so this is
            // reliable (XamlRoot/AdaptiveTrigger variants proved flaky here).
            SizeChanged += Page_SizeChanged;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _shell = e.Parameter as MainWindow ?? App.Window;
            // Reload the live EC keyboard settings on every visit; a draft typed
            // while the sleep timer was off does not survive navigation.
            _sleepDraftDirty = false;
            RenderState();
            StartHardwareTimer();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _hwTimer?.Stop();
        }

        private KbState State => _shell?.State ?? new KbState();

        private MainWindow Shell => _shell ?? App.Window!;

        private static bool IsEffectMode(string mode) =>
            mode is "breathe" or "colorbreathe" or "transform" or "blink" or "music";

        private static string PaletteKey(string mode) => mode;

        private string BuildModeCaption(string mode)
        {
            return mode switch
            {
                "static" => "Static color, manually picked or based on system.",
                "dynamic" => "Shifts smoothly through your schedule across the day.",
                "breathe" => "Breathe pulses each colour of your palette in turn.",
                "colorbreathe" => "The whole keyboard breathes through every palette colour.",
                "transform" => "Smoothly cross-fades through your palette colours.",
                "blink" => "Flashes each palette colour with a dark pause between.",
                "music" => "Pulses with whatever is playing systemwide.",
                "off" => "Keyboard backlight is off.",
                _ => string.Empty,
            };
        }

        public void RenderState()
        {
            _updatingUi = true;

            try
            {
                var mode = State.Mode;
                var lit = mode != "off";

                // Backlight switch.
                BacklightToggle.IsOn = lit;

                // Mode pills (no Off - the switch above owns it now).
                ModePills.ItemsSource = EffectModes
                    .Select(m => new ModePill(m.Key, m.Label, mode == m.Key))
                    .ToList();

                ModeCaption.Text = BuildModeCaption(mode);

                var isEffect = IsEffectMode(mode);
                var isStatic = mode == "static";
                var isDynamic = mode == "dynamic";
                var syncActive = isStatic && State.SyncSource != "none";

                // The "Based on" selector exists only on Static; the whole block
                // (title + pills + note) hides everywhere else.
                BasedOnSection.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
                PaletteSection.Visibility = isEffect ? Visibility.Visible : Visibility.Collapsed;
                CustomizationSection.Visibility = isEffect ? Visibility.Visible : Visibility.Collapsed;
                EffectTuneExpander.Visibility = mode == "music" ? Visibility.Visible : Visibility.Collapsed;
                // Sync sources keep Recent/Built-in in the layout, dimmed and
                // non-interactive (Settings-app disabled look), never hidden.
                RecentSection.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
                BuiltInSection.Visibility = isStatic ? Visibility.Visible : Visibility.Collapsed;
                ScheduleSection.Visibility = isDynamic ? Visibility.Visible : Visibility.Collapsed;

                // Disabled + dimmed controls (not the section labels) at ~40%.
                // Border is not a Control in WinUI 3 (no IsEnabled) - block hit
                // testing instead so the swatches inside become unclickable.
                ColorPick.IsEnabled = !syncActive;
                ColorPick.Opacity = syncActive ? 0.4 : 1.0;
                RecentCard.IsHitTestVisible = !syncActive;
                RecentCard.Opacity = syncActive ? 0.4 : 1.0;
                BuiltInCard.IsHitTestVisible = !syncActive;
                BuiltInCard.Opacity = syncActive ? 0.4 : 1.0;

                if (isStatic)
                {
                    UpdateSyncPills();
                    SyncNote.Visibility = syncActive ? Visibility.Visible : Visibility.Collapsed;
                    SyncNote.Text = State.SyncSource switch
                    {
                        "accent" => "Managed by the Windows accent colour - switch to Manual to pick your own.",
                        "wallpaper" => "Managed by the wallpaper colour - switch to Manual to pick your own.",
                        _ => string.Empty,
                    };

                    SetPickerColor(State.Color);
                    _pickerTarget = "static";
                }
                else
                {
                    SyncNote.Visibility = Visibility.Collapsed;
                }

                if (isEffect)
                {
                    RebuildChips(mode);
                    SyncPickerWithSelectedChip();
                }
                else if (isDynamic)
                {
                    RebuildScheduleRows();
                    var rows = ScheduleRowCollection();
                    if (_selectedScheduleRow >= 0 && _selectedScheduleRow < rows.Count)
                    {
                        SetPickerColor(rows[_selectedScheduleRow].Colour);
                        _pickerTarget = $"schedule:{_selectedScheduleRow}";
                    }
                    else
                    {
                        SetPickerColor(State.Color);
                        _pickerTarget = "static";
                    }
                }

                // Sliders. Value is set BEFORE the bounds because RangeBase queues a
                // Minimum-changed coercion that would otherwise stomp the value.
                SpeedSlider.Value = State.Speed;
                SpeedSlider.Minimum = 0.25;
                SpeedSlider.Maximum = 4.0;
                SpeedSlider.StepFrequency = 0.05;
                SpeedSlider.SnapsTo = SliderSnapsTo.StepValues;
                UpdateSpeedLabel();

                // Speed is an animation property: static colour and the dynamic
                // schedule have no animation to time, so dim the control instead of
                // letting a change silently do nothing (the old "speed never applies"
                // confusion).
                var speedApplies = isEffect || mode == "music";
                SpeedCard.IsEnabled = speedApplies;
                SpeedCard.Opacity = speedApplies ? 1.0 : 0.4;
                SpeedCard.Description = speedApplies ? "How fast the effect plays" : "Not used by this effect";

                var percent = Math.Round(State.Brightness * 100.0 / 255.0);
                BrightnessSlider.Value = percent;
                UpdateBrightnessLabel();

                if (mode == "music")
                {
                    UpdateAudioBandPills();

                    IntensitySlider.Value = Math.Max(State.AudioIntensity, 0.25);
                    IntensitySlider.Minimum = 0.25;
                    IntensitySlider.Maximum = 2.0;
                    IntensitySlider.StepFrequency = 0.05;
                    IntensitySlider.SnapsTo = SliderSnapsTo.StepValues;

                    SmoothSlider.Value = State.AudioSmooth;
                    SmoothSlider.Minimum = 0;
                    SmoothSlider.Maximum = 1;
                    SmoothSlider.StepFrequency = 0.05;
                    SmoothSlider.SnapsTo = SliderSnapsTo.StepValues;

                    UpdateIntensityLabel();
                    UpdateSmoothLabel();
                }

                UpdatePreviewState(State.Color, (int)percent, lit);

                if (isStatic)
                {
                    RebuildSwatches();
                }

                RefreshKeyboardBehavior();
            }
            finally
            {
                _updatingUi = false;
            }
        }

        // ---------------------------------------------------------------- preview

        /// <summary>Called by the shell's realtime feed; updates the keyboard render + hex.</summary>
        public void UpdatePreviewState(Color glow, int brightnessPercent, bool lit)
        {
            Preview.SetState(glow, brightnessPercent, lit);

            // Avoid per-tick string + brush allocations (this runs ~30 fps while
            // the page is visible).
            var hex = "#" + StateStore.ToHex(glow);
            if (HexText.Text != hex)
            {
                HexText.Text = hex;
            }
            if (_hexSwatchBrush.Color != glow)
            {
                _hexSwatchBrush.Color = glow;
            }
        }

        private void PushLocalPreview()
        {
            var percent = (int)Math.Round(State.Brightness * 100.0 / 255.0);
            UpdatePreviewState(State.Color, percent, State.Mode != "off");
        }

        // ---------------------------------------------------------------- colour

        private void SetPickerColor(Color color)
        {
            _updatingUi = true;
            try
            {
                ColorPick.Color = color;
            }
            finally
            {
                _updatingUi = false;
            }
        }

        private void ColorPick_ColorChanged(object sender, Microsoft.UI.Xaml.Controls.ColorChangedEventArgs args)
        {
            if (_updatingUi)
            {
                return;
            }

            var color = args.NewColor;
            var percent = (int)Math.Round(State.Brightness * 100.0 / 255.0);

            if (_pickerTarget.StartsWith("schedule:") && State.Mode == "dynamic")
            {
                var rows = ScheduleRowCollection();
                if (_selectedScheduleRow >= 0 && _selectedScheduleRow < rows.Count)
                {
                    rows[_selectedScheduleRow].Colour = color;
                    WriteScheduleToState(rows);
                    Shell.SaveState();
                }
                UpdatePreviewState(color, percent, true);
                return;
            }

            if (IsEffectMode(State.Mode))
            {
                var palette = State.Palettes[PaletteKey(State.Mode)];
                if (_selectedChip < palette.Count)
                {
                    palette[_selectedChip] = color;
                    if (_selectedChip < PaletteChips.Items.Count
                        && PaletteChips.Items[_selectedChip] is PaletteChip chip)
                    {
                        chip.Color = color;
                    }
                }

                UpdatePreviewState(color, percent, true);
                Shell.SaveState();
            }
            else if (State.Mode == "static" && State.SyncSource == "none")
            {
                // Live applying: throttled save keeps the keyboard updating while
                // the picker is still being dragged.
                State.Color = color;
                Shell.SaveState();
                PushLocalPreview();
                StartRecentDebounce(color);
            }
        }

        // ---------------------------------------------------------------- mode pills

        // Fixed pill order; the effect-switch slide direction follows it.
        private static readonly string[] ModeOrder =
        {
            "static", "breathe", "colorbreathe", "transform", "blink", "music", "dynamic",
        };

        /// <summary>
        /// Canonical effect list (key + display label) in fixed order; shared with
        /// the tray flyout's Recent Effects row so both surfaces agree.
        /// </summary>
        public static readonly (string Key, string Label)[] EffectModes =
        {
            ("static", "Static"),
            ("breathe", "Breathe"),
            ("colorbreathe", "Color Breathe"),
            ("transform", "Transform"),
            ("blink", "Blink"),
            ("music", "Music Pulse"),
            ("dynamic", "Dynamic"),
        };

        private static int ModeIndex(string mode)
        {
            for (var i = 0; i < ModeOrder.Length; i++)
            {
                if (ModeOrder[i] == mode)
                {
                    return i;
                }
            }

            return -1;
        }

        private void ModePill_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton button || button.DataContext is not ModePill pill)
            {
                return;
            }

            if (pill.Key == State.Mode)
            {
                // Single-select group: re-clicking the active pill is a no-op -
                // the click toggled the button off, so restore it.
                button.IsChecked = true;
                return;
            }

            var fromIndex = ModeIndex(State.Mode);
            var toIndex = ModeIndex(pill.Key);

            State.Mode = pill.Key;
            if (pill.Key != "off")
            {
                State.LastEffectMode = pill.Key;
                State.RecentEffects = StateStore.PushRecentEffects(State.RecentEffects, pill.Key);
            }

            _selectedChip = 0;
            _selectedScheduleRow = -1;
            ModeCaption.Text = BuildModeCaption(pill.Key);
            PlayModeSwitchSlide(fromIndex, toIndex, RenderState);
            Shell.SaveState();
            Shell.UpdateStatusText();
        }

        // Pin target resolved at menu-opening time (the flyout instance is
        // per-templated-button, but the handler is shared).
        private string? _pinKey;

        private void PinMenu_Opening(object sender, object e)
        {
            if (sender is not MenuFlyout menu || menu.Target is not FrameworkElement target
                || target.DataContext is not ModePill pill)
            {
                return;
            }

            _pinKey = pill.Key;
            var pinned = State.PinnedEffects
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(k => k.Equals(pill.Key, StringComparison.OrdinalIgnoreCase));
            var item = menu.Items.OfType<MenuFlyoutItem>().FirstOrDefault();
            if (item is not null)
            {
                item.Text = pinned ? "Unpin from favorites" : "Pin to favorites";
            }
        }

        private void PinMenu_Click(object sender, RoutedEventArgs e)
        {
            if (_pinKey is not { } key)
            {
                return;
            }

            State.PinnedEffects = StateStore.TogglePinnedEffect(State.PinnedEffects, key);
            _pinKey = null;
            Shell.SaveState();
        }

        private Storyboard? _modeSwitchStoryboard;
        private Action? _pendingModeRender;

        /// <summary>
        /// Effect-to-effect switching is sub-page content change (the panels are
        /// visibility-switched inside one Page, not Frame-navigated), so the
        /// built-in EntranceNavigationTransitionInfo storyboard cannot run here.
        /// This reproduces its exact keyframes from the WinUI source
        /// (ThemeTransitions.cpp, EntranceNavigationTransitionInfo): the outgoing
        /// body fades out over 150 ms on KeySpline (0.7,0)-(1,0.5); the incoming
        /// body appears at +140 DIP and slides to 0 over 300 ms on KeySpline
        /// (0.1,0.9)-(0.2,1.0) - the Windows 11 Settings page transition the
        /// Frame navigations play. The new content is rendered at the 150 ms
        /// hand-off, while the body is hidden at +140 DIP.
        /// </summary>
        private void PlayModeSwitchSlide(int fromIndex, int toIndex, Action applyNewContent)
        {
            FinishModeSwitch();

            if (fromIndex == toIndex || fromIndex < 0 || toIndex < 0)
            {
                applyNewContent();
                return;
            }

            try
            {
                BodyShift.Y = 0;
                BodyGrid.Opacity = 1;
                _pendingModeRender = applyNewContent;

                var fadeOut = new DoubleAnimationUsingKeyFrames();
                fadeOut.KeyFrames.Add(new DiscreteDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = 1,
                });
                fadeOut.KeyFrames.Add(new SplineDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150)),
                    Value = 0,
                    KeySpline = new KeySpline
                    {
                        ControlPoint1 = new Windows.Foundation.Point(0.7, 0.0),
                        ControlPoint2 = new Windows.Foundation.Point(1.0, 0.5),
                    },
                });

                var storyboard = new Storyboard();
                Storyboard.SetTarget(fadeOut, BodyGrid);
                Storyboard.SetTargetProperty(fadeOut, "Opacity");
                storyboard.Children.Add(fadeOut);
                storyboard.Completed += (_, _) => StartModeEnterSlide();
                _modeSwitchStoryboard = storyboard;
                storyboard.Begin();
            }
            catch
            {
                // The transition is cosmetic; never let it break effect switching.
                FinishModeSwitch();
            }
        }

        private void StartModeEnterSlide()
        {
            _modeSwitchStoryboard = null;
            var render = _pendingModeRender;
            _pendingModeRender = null;
            try
            {
                BodyGrid.Opacity = 0;
                BodyShift.Y = 140;
                render?.Invoke();
                BodyGrid.Opacity = 1;
            }
            catch
            {
                BodyGrid.Opacity = 1;
                BodyShift.Y = 0;
                return;
            }

            try
            {
                var slide = new DoubleAnimationUsingKeyFrames();
                slide.KeyFrames.Add(new DiscreteDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                    Value = 140,
                });
                slide.KeyFrames.Add(new SplineDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(300)),
                    Value = 0,
                    KeySpline = new KeySpline
                    {
                        ControlPoint1 = new Windows.Foundation.Point(0.1, 0.9),
                        ControlPoint2 = new Windows.Foundation.Point(0.2, 1.0),
                    },
                });

                var storyboard = new Storyboard();
                Storyboard.SetTarget(slide, BodyShift);
                Storyboard.SetTargetProperty(slide, "Y");
                storyboard.Children.Add(slide);
                storyboard.Completed += (_, _) =>
                {
                    _modeSwitchStoryboard = null;
                    BodyShift.Y = 0;
                    BodyGrid.Opacity = 1;
                };
                _modeSwitchStoryboard = storyboard;
                storyboard.Begin();
            }
            catch
            {
                FinishModeSwitch();
            }
        }

        private void FinishModeSwitch()
        {
            try
            {
                _modeSwitchStoryboard?.Stop();
            }
            catch
            {
            }

            _modeSwitchStoryboard = null;
            var render = _pendingModeRender;
            _pendingModeRender = null;
            try
            {
                render?.Invoke();
            }
            catch
            {
            }

            BodyGrid.Opacity = 1;
            BodyShift.Y = 0;
        }

        // ---------------------------------------------------------------- backlight switch

        private void Backlight_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            if (!BacklightToggle.IsOn)
            {
                if (State.Mode != "off")
                {
                    State.LastEffectMode = State.Mode;
                }
                State.Mode = "off";
            }
            else
            {
                State.Mode = State.LastEffectMode is "off" or null or "" ? "static" : State.LastEffectMode;
            }

            RenderState();
            Shell.SaveState();
            Shell.UpdateStatusText();
        }

        // ---------------------------------------------------------------- keyboard behavior

        private void StartHardwareTimer()
        {
            if (_hwTimer is null)
            {
                _hwTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
                _hwTimer.Interval = TimeSpan.FromSeconds(1);
                _hwTimer.IsRepeating = true;
                _hwTimer.Tick += (_, _) => RefreshKeyboardBehavior();
            }

            _hwTimer.Start();
        }

        /// <summary>
        /// Reads the helper's hardware feed and mirrors the live EC keyboard
        /// state (Override Boot Effect, sleep timer status/duration) into the
        /// controls. Runs once on navigation and once per second while visible.
        /// </summary>
        private void RefreshKeyboardBehavior()
        {
            ApplyKeyboardBehaviorUi(HardwareBridge.Read());
        }

        private void ApplyKeyboardBehaviorUi(HardwareBridge.HardwareSnapshot hw)
        {
            var wasUpdating = _updatingUi;
            _updatingUi = true;
            try
            {
                // CC40 hides the checkbox when DCHU 13 byte 43 bit 0 is clear.
                var supported = hw.BootEffectSupported;
                BootEffectCard.Visibility = supported == 0 ? Visibility.Collapsed : Visibility.Visible;
                BootEffectCard.IsEnabled = supported != 0;
                if (!_bootEffectBusy && hw.OverrideBootEffect >= 0)
                {
                    BootEffectToggle.IsOn = hw.OverrideBootEffect == 1;
                }

                if (!_sleepTimerBusy)
                {
                    if (hw.SleepTimerEnabled >= 0)
                    {
                        SleepTimerToggle.IsOn = hw.SleepTimerEnabled == 1;
                    }

                    if (!_sleepDraftDirty && hw.SleepTimerSeconds >= 0)
                    {
                        var seconds = Math.Clamp(hw.SleepTimerSeconds, 0, 7199);
                        SetSleepBoxes(seconds / 3600, (seconds / 60) % 60, seconds % 60);
                    }
                }

                // CC40 dims the H/M/S row while the timer is off but keeps it
                // editable so a duration can be picked before enabling.
                SleepTimerDurationCard.Opacity = SleepTimerToggle.IsOn ? 1.0 : 0.5;
            }
            finally
            {
                _updatingUi = wasUpdating;
            }
        }

        private void SetSleepBoxes(int hours, int minutes, int seconds)
        {
            SleepHoursBox.Value = hours;
            SleepMinutesBox.Value = minutes;
            SleepSecondsBox.Value = seconds;
        }

        private (int Hours, int Minutes, int Seconds) ReadSleepBoxes()
        {
            static int Read(double value, int max) =>
                double.IsNaN(value) ? 0 : Math.Clamp((int)Math.Round(value), 0, max);

            return (
                Read(SleepHoursBox.Value, 1),
                Read(SleepMinutesBox.Value, 59),
                Read(SleepSecondsBox.Value, 59));
        }

        private async void BootEffect_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || _bootEffectBusy)
            {
                return;
            }

            _bootEffectBusy = true;
            try
            {
                var generation = HardwareBridge.SendBootEffect(BootEffectToggle.IsOn);
                await HardwareBridge.WaitForAckAsync(generation, 2500);
            }
            finally
            {
                _bootEffectBusy = false;
            }

            RefreshKeyboardBehavior();
        }

        private async void SleepTimer_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || _sleepTimerBusy)
            {
                return;
            }

            await ApplySleepTimerAsync(SleepTimerToggle.IsOn);
        }

        private async void SleepTimerBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
        {
            if (_updatingUi || _sleepTimerBusy)
            {
                return;
            }

            if (SleepTimerToggle.IsOn)
            {
                // CC40 re-applies the timer whenever H/M/S changes while enabled.
                await ApplySleepTimerAsync(true);
            }
            else
            {
                // Keep the user's chosen duration until they enable the timer;
                // the 1 Hz EC readback must not overwrite the draft.
                _sleepDraftDirty = true;
            }
        }

        private async Task ApplySleepTimerAsync(bool enabled)
        {
            if (_sleepTimerBusy)
            {
                return;
            }

            _sleepTimerBusy = true;
            try
            {
                var (hours, minutes, seconds) = ReadSleepBoxes();
                if (enabled && hours == 0 && minutes == 0 && seconds < 5)
                {
                    // CC40 clamps H=0/M=0/S<5 to 5 seconds when enabling.
                    seconds = 5;
                    var wasUpdating = _updatingUi;
                    _updatingUi = true;
                    try
                    {
                        SetSleepBoxes(0, 0, 5);
                    }
                    finally
                    {
                        _updatingUi = wasUpdating;
                    }
                }

                var total = hours * 3600 + minutes * 60 + seconds;
                var generation = HardwareBridge.SendSleepTimer(enabled, total);
                await HardwareBridge.WaitForAckAsync(generation, 3000);
                _sleepDraftDirty = false;
            }
            finally
            {
                _sleepTimerBusy = false;
            }

            RefreshKeyboardBehavior();
        }

        // ---------------------------------------------------------------- palette

        private void RebuildChips(string mode)
        {
            var palette = State.Palettes[PaletteKey(mode)];

            // With two-keyboard sync on, breathe must stay single-colour: the VIA
            // breathing effect carries exactly one colour, so a multi-colour
            // internal palette would silently desync.
            if (mode == "breathe" && State.ExternalSync && palette.Count > 1)
            {
                palette.RemoveRange(1, palette.Count - 1);
                Shell.SaveState();
            }

            _selectedChip = Math.Clamp(_selectedChip, 0, Math.Max(0, palette.Count - 1));

            PaletteChips.Items.Clear();
            for (var i = 0; i < palette.Count; i++)
            {
                PaletteChips.Items.Add(new PaletteChip(palette[i], i == _selectedChip));
            }

            // Hide the add/remove controls for the locked single-colour palette.
            var breatheLocked = mode == "breathe" && State.ExternalSync;
            AddChipButton.Visibility = breatheLocked ? Visibility.Collapsed : Visibility.Visible;
            RemoveChipButton.Visibility = breatheLocked ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SyncPickerWithSelectedChip()
        {
            var palette = State.Palettes[PaletteKey(State.Mode)];
            if (_selectedChip < palette.Count)
            {
                SetPickerColor(palette[_selectedChip]);
                UpdatePreviewState(palette[_selectedChip], (int)Math.Round(State.Brightness * 100.0 / 255.0), true);
            }
        }

        private void Chip_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not FrameworkElement element || element.DataContext is not PaletteChip chip)
            {
                return;
            }

            // The Items collection holds the PaletteChip objects, not the
            // generated buttons - resolve the index through the DataContext.
            var index = PaletteChips.Items.IndexOf(chip);
            if (index < 0)
            {
                return;
            }

            _selectedChip = index;
            _pickerTarget = "palette";

            for (var i = 0; i < PaletteChips.Items.Count; i++)
            {
                if (PaletteChips.Items[i] is PaletteChip other)
                {
                    other.IsSelected = i == index;
                }
            }

            SyncPickerWithSelectedChip();
        }

        private void AddChip_Click(object sender, RoutedEventArgs e)
        {
            if (!IsEffectMode(State.Mode) || (State.ExternalSync && State.Mode == "breathe"))
            {
                return;
            }

            var palette = State.Palettes[PaletteKey(State.Mode)];
            if (palette.Count >= 8)
            {
                return;
            }

            var source = palette.Count > 0 ? palette[_selectedChip] : StateStore.FromRgb(0xFF, 0xFF, 0xFF);
            var insertAt = Math.Min(_selectedChip + 1, palette.Count);
            palette.Insert(insertAt, source);
            _selectedChip = insertAt;

            RebuildChips(State.Mode);
            SyncPickerWithSelectedChip();
            Shell.SaveState();
        }

        private void RemoveChip_Click(object sender, RoutedEventArgs e)
        {
            if (!IsEffectMode(State.Mode) || (State.ExternalSync && State.Mode == "breathe"))
            {
                return;
            }

            var palette = State.Palettes[PaletteKey(State.Mode)];
            if (palette.Count <= 1)
            {
                return;
            }

            palette.RemoveAt(_selectedChip);
            _selectedChip = Math.Clamp(_selectedChip, 0, palette.Count - 1);

            RebuildChips(State.Mode);
            SyncPickerWithSelectedChip();
            Shell.SaveState();
        }

        private void ResetChip_Click(object sender, RoutedEventArgs e)
        {
            if (!IsEffectMode(State.Mode))
            {
                return;
            }

            var fallback = State.Mode switch
            {
                "breathe" => StateStore.DefaultPaletteBreathe,
                "colorbreathe" => StateStore.DefaultPaletteColourBreathe,
                "transform" => StateStore.DefaultPaletteTransform,
                "blink" => StateStore.DefaultPaletteBlink,
                "music" => StateStore.DefaultPaletteMusic,
                _ => string.Empty,
            };

            var parsed = fallback
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(StateStore.ParseColorSafe)
                .Where(c => c is not null)
                .Select(c => c!.Value)
                .ToList();

            State.Palettes[PaletteKey(State.Mode)] = parsed;
            _selectedChip = 0;

            RebuildChips(State.Mode);
            SyncPickerWithSelectedChip();
            Shell.SaveState();
        }

        // ---------------------------------------------------------------- recent + built-in swatches

        private void RebuildSwatches()
        {
            var current = State.Color;

            var recent = new List<ColorSwatch>();
            foreach (var colour in StateStore.ParseRecentColors(State.RecentColors))
            {
                recent.Add(new ColorSwatch(colour, colour == current));
            }
            RecentChips.ItemsSource = recent;

            var builtIn = new List<ColorSwatch>();
            foreach (var colour in BuiltInColors)
            {
                builtIn.Add(new ColorSwatch(colour, colour == current));
            }
            BuiltInChips.ItemsSource = builtIn;
        }

        private void ApplyStaticColour(Color colour)
        {
            if (State.Mode != "static" || State.SyncSource != "none")
            {
                return;
            }

            State.Color = colour;
            State.RecentColors = StateStore.PushRecentColor(State.RecentColors, colour);
            SetPickerColor(colour);
            PushLocalPreview();
            RenderState();
            Shell.SaveState();
        }

        private void RecentSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not FrameworkElement element || element.DataContext is not ColorSwatch swatch)
            {
                return;
            }

            ApplyStaticColour(swatch.Colour);
        }

        private void BuiltInSwatch_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not FrameworkElement element || element.DataContext is not ColorSwatch swatch)
            {
                return;
            }

            ApplyStaticColour(swatch.Colour);
        }

        private void StartRecentDebounce(Color colour)
        {
            _pendingRecent = colour;
            _recentDebounce ??= DispatcherQueue.GetForCurrentThread().CreateTimer();
            _recentDebounce.Stop();
            _recentDebounce.IsRepeating = false;
            _recentDebounce.Interval = TimeSpan.FromMilliseconds(800);
            _recentDebounce.Tick += RecentDebounce_Tick;
            _recentDebounce.Start();
        }

        private void RecentDebounce_Tick(object? sender, object e)
        {
            if (_pendingRecent is not { } colour)
            {
                return;
            }

            _pendingRecent = null;
            State.RecentColors = StateStore.PushRecentColor(State.RecentColors, colour);
            Shell.SaveStateNow();
            if (RecentSection.Visibility == Visibility.Visible)
            {
                RebuildSwatches();
            }
        }

        // ---------------------------------------------------------------- sliders

        private void SpeedSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            UpdateSpeedLabel();

            if (_updatingUi)
            {
                return;
            }

            if (Math.Abs(SpeedSlider.Value - State.Speed) < 0.001)
            {
                return; // echo of a programmatic update
            }

            State.Speed = Math.Clamp(SpeedSlider.Value, 0.25, 4.0);
            Shell.SaveState();
        }

        private void UpdateSpeedLabel() =>
            SpeedLabel.Text = $"{SpeedSlider.Value:0.##}\u00d7";

        private void BrightnessSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            UpdateBrightnessLabel();

            if (_updatingUi)
            {
                return;
            }

            var raw = (int)Math.Clamp(Math.Round(BrightnessSlider.Value * 255.0 / 100.0), 0, 255);
            if (raw == State.Brightness)
            {
                return;
            }

            State.Brightness = raw;
            Shell.SaveState();
            PushLocalPreview();
        }

        private void UpdateBrightnessLabel() =>
            BrightnessLabel.Text = $"{(int)Math.Round(BrightnessSlider.Value)}%";

        private void ResetBrightness_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.Brightness = 255;
            BrightnessSlider.Value = 100; // echo guard in ValueChanged skips the extra save
            UpdateBrightnessLabel();
            PushLocalPreview();
            Shell.SaveState();
        }

        private void ResetSpeed_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.Speed = 1.0;
            SpeedSlider.Value = 1.0; // echo guard in ValueChanged skips the extra save
            UpdateSpeedLabel();
            Shell.SaveState();
        }

        // ---------------------------------------------------------------- music tuning

        private void UpdateAudioBandPills()
        {
            AudioBandPills.ItemsSource = new List<ModePill>
            {
                new("bass", "Bass", State.AudioBand == "bass"),
                new("mid", "Mid", State.AudioBand == "mid"),
                new("treble", "Treble", State.AudioBand == "treble"),
                new("full", "Full", State.AudioBand == "full"),
            };
        }

        private void AudioBandPill_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton button || button.DataContext is not ModePill pill)
            {
                return;
            }

            if (pill.Key == State.AudioBand)
            {
                // Single-select group: re-clicking the active pill is a no-op -
                // the click toggled the button off, so restore it.
                button.IsChecked = true;
                return; // already active
            }

            State.AudioBand = pill.Key;
            UpdateAudioBandPills();
            Shell.SaveState();
        }

        private void IntensitySlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            UpdateIntensityLabel();

            if (_updatingUi)
            {
                return;
            }

            if (Math.Abs(IntensitySlider.Value - State.AudioIntensity) < 0.001)
            {
                return; // echo of a programmatic update
            }

            State.AudioIntensity = Math.Clamp(IntensitySlider.Value, 0.25, 2.0);
            Shell.SaveState();
        }

        private void SmoothSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            UpdateSmoothLabel();

            if (_updatingUi)
            {
                return;
            }

            if (Math.Abs(SmoothSlider.Value - State.AudioSmooth) < 0.001)
            {
                return; // echo of a programmatic update
            }

            State.AudioSmooth = Math.Clamp(SmoothSlider.Value, 0.0, 1.0);
            Shell.SaveState();
        }

        private void UpdateIntensityLabel() =>
            IntensityLabel.Text = $"{IntensitySlider.Value * 100.0:0}%";

        private void UpdateSmoothLabel() =>
            SmoothLabel.Text = $"{SmoothSlider.Value * 100.0:0}%";

        private void ResetMusic_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.AudioBand = StateStore.DefaultAudioBand;
            State.AudioIntensity = StateStore.DefaultAudioIntensity;
            State.AudioSmooth = StateStore.DefaultAudioSmooth;

            UpdateAudioBandPills();
            IntensitySlider.Value = State.AudioIntensity; // echo guards skip the extra saves
            SmoothSlider.Value = State.AudioSmooth;
            UpdateIntensityLabel();
            UpdateSmoothLabel();
            Shell.SaveState();
        }

        // ---------------------------------------------------------------- static sync

        private void UpdateSyncPills()
        {
            SyncPills.ItemsSource = new List<ModePill>
            {
                new("wallpaper", "Wallpaper", State.SyncSource == "wallpaper"),
                new("accent", "Windows accent", State.SyncSource == "accent"),
                new("none", "Manual", State.SyncSource == "none"),
            };
        }

        private void SyncPill_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not ToggleButton button || button.DataContext is not ModePill pill)
            {
                return;
            }

            if (pill.Key == State.SyncSource)
            {
                // Single-select group: re-clicking the active pill is a no-op -
                // the click toggled the button off, so restore it.
                button.IsChecked = true;
                return;
            }

            State.SyncSource = pill.Key;
            RenderState();
            Shell.SaveState();
            Shell.UpdateStatusText();
        }

        // ---------------------------------------------------------------- dynamic schedule

        private System.Collections.ObjectModel.ObservableCollection<SchedulePoint> ScheduleRowCollection()
        {
            var rows = ScheduleRows.ItemsSource as System.Collections.ObjectModel.ObservableCollection<SchedulePoint>;
            if (rows is null)
            {
                rows = new System.Collections.ObjectModel.ObservableCollection<SchedulePoint>();
                ScheduleRows.ItemsSource = rows;
            }
            return rows;
        }

        private void RebuildScheduleRows()
        {
            var rows = new System.Collections.ObjectModel.ObservableCollection<SchedulePoint>();
            foreach (var (minutes, colour) in StateStore.ParseSchedule(State.Schedule))
            {
                rows.Add(new SchedulePoint(TimeSpan.FromMinutes(minutes), colour));
            }

            rows.CollectionChanged += (_, _) => WriteScheduleToState(rows);
            ScheduleRows.ItemsSource = rows;
            _selectedScheduleRow = rows.Count > 0 ? Math.Min(Math.Max(_selectedScheduleRow, 0), rows.Count - 1) : -1;
            HighlightScheduleSelection(rows);
        }

        private void HighlightScheduleSelection(System.Collections.ObjectModel.ObservableCollection<SchedulePoint> rows)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                rows[i].IsSelected = i == _selectedScheduleRow;
            }
        }

        private void WriteScheduleToState(System.Collections.ObjectModel.ObservableCollection<SchedulePoint> rows)
        {
            State.Schedule = string.Join(';', rows
                .Where(r => r.Time is not null)
                .OrderBy(r => r.Time!.Value)
                .Select(r => $"{(int)r.Time!.Value.TotalHours:00}:{r.Time.Value.Minutes:00}={StateStore.ToHex(r.Colour)}"));
        }

        private void ScheduleTime_Changed(TimePicker sender, TimePickerSelectedValueChangedEventArgs args)
        {
            if (_updatingUi || sender is not TimePicker picker || picker.DataContext is not SchedulePoint row)
            {
                return;
            }

            WriteScheduleToState(ScheduleRowCollection());
            Shell.SaveState();
        }

        private void ScheduleChip_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not Button button || button.DataContext is not SchedulePoint row)
            {
                return;
            }

            var rows = ScheduleRowCollection();
            _selectedScheduleRow = rows.IndexOf(row);
            _pickerTarget = $"schedule:{_selectedScheduleRow}";
            HighlightScheduleSelection(rows);

            SetPickerColor(row.Colour);
            UpdatePreviewState(row.Colour, (int)Math.Round(State.Brightness * 100.0 / 255.0), true);
        }

        private void ScheduleRemove_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || sender is not Button button || button.DataContext is not SchedulePoint row)
            {
                return;
            }

            var rows = ScheduleRowCollection();
            var index = rows.IndexOf(row);
            rows.Remove(row);
            _selectedScheduleRow = Math.Clamp(_selectedScheduleRow, -1, rows.Count - 1);
            HighlightScheduleSelection(rows);
            WriteScheduleToState(rows);
            Shell.SaveState();
        }

        private void ScheduleAdd_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            var rows = ScheduleRowCollection();
            var nextMinutes = rows
                .Where(r => r.Time is not null)
                .Select(r => (int)r.Time!.Value.TotalMinutes)
                .DefaultIfEmpty(420)
                .Max() + 60;
            nextMinutes %= 24 * 60;

            var colour = State.Palettes.TryGetValue("breathe", out var p) && p.Count > 0
                ? p[0]
                : StateStore.FromRgb(0xFF, 0x88, 0x30);

            var row = new SchedulePoint(TimeSpan.FromMinutes(nextMinutes), colour);
            rows.Add(row);
            _selectedScheduleRow = rows.Count - 1;
            _pickerTarget = $"schedule:{_selectedScheduleRow}";
            HighlightScheduleSelection(rows);
            WriteScheduleToState(rows);
            Shell.SaveState();
        }

        private void ScheduleReset_Click(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.Schedule = StateStore.DefaultSchedule;
            _selectedScheduleRow = 0;
            _pickerTarget = "static";
            RenderState();
            Shell.SaveState();
        }

        // ---------------------------------------------------------------- responsive layout

        private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            var narrow = e.NewSize.Width < 760;
            if (narrow == _narrowLayout)
            {
                return;
            }

            _narrowLayout = narrow;

            // RowSpacing applies between row 0 and the empty row 1 in the wide
            // layout, adding a phantom 20px at the bottom. Only the stacked
            // narrow layout needs the section gap.
            BodyGrid.RowSpacing = narrow
                ? (double)Application.Current.Resources["SectionSpacing"]
                : 0;

            if (narrow)
            {
                // Stack the customization column under the picker.
                if (BodyGrid.RowDefinitions.Count == 0)
                {
                    BodyGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Auto) });
                }
                Grid.SetRow(RightPanel, 1);
                Grid.SetColumn(RightPanel, 0);
                Grid.SetColumnSpan(RightPanel, 2);
            }
            else
            {
                Grid.SetRow(RightPanel, 0);
                Grid.SetColumn(RightPanel, 1);
                Grid.SetColumnSpan(RightPanel, 1);
            }
        }
    }
}
