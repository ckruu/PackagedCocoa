using ClevoKbGui.Services;
using ClevoKbGui.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.ComponentModel;
using Microsoft.UI.Xaml.Controls.Primitives;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Windows.Foundation;

namespace ClevoKbGui
{
    /// <summary>One effect chip (favorite / recent / all rows on the Lightning tab).</summary>
    public sealed class ExternalPill : INotifyPropertyChanged
    {
        public byte Id { get; }
        public string Label { get; }
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
        }
        public ExternalPill(byte id, string label, bool selected) { Id = id; Label = label; IsSelected = selected; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One keycode chip in the Keymap picker. Shifted pairs render as a
    /// stacked tile (TopLabel = "!", Label = "1") per the VIA KB_Mapping.png.</summary>
    public sealed class KeycodePill : INotifyPropertyChanged
    {
        public int Value { get; }
        public string Code { get; }
        public string Label { get; }
        public string TopLabel { get; }
        public Visibility TopVisibility => string.IsNullOrEmpty(TopLabel) ? Visibility.Collapsed : Visibility.Visible;
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
        }
        public KeycodePill(int value, string code, string label, string topLabel, bool selected)
        {
            Value = value; Code = code; Label = label; TopLabel = topLabel; IsSelected = selected;
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One category pill in the Keymap picker (Basic/Media/...).</summary>
    public sealed class CategoryPill : INotifyPropertyChanged
    {
        public string Label { get; }
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
        }
        public CategoryPill(string label, bool selected) { Label = label; IsSelected = selected; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One layer chip in the preview footer.</summary>
    public sealed class LayerPill : INotifyPropertyChanged
    {
        public int Index { get; }
        public string Label => Index.ToString();
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
        }
        public LayerPill(int index, bool selected) { Index = index; IsSelected = selected; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One macro slot chip (M1..Mn).</summary>
    public sealed class MacroPill : INotifyPropertyChanged
    {
        public int Index { get; }
        public string Label => "M" + (Index + 1);
        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); } }
        }
        public MacroPill(int index, bool selected) { Index = index; IsSelected = selected; }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>One captured key event chip in the macro recorder: the mockup
    /// renders "^ Win &gt; ⌄ Shift &gt; s" — a press/release prefix glyph and a
    /// "&gt;" separator between chips (all but the last).</summary>
    public sealed class RecordEventChip
    {
        public string Label { get; }
        public string Prefix { get; }
        public bool Separator { get; }
        public Visibility SeparatorVisibility => Separator ? Visibility.Visible : Visibility.Collapsed;
        public RecordEventChip(string label, string prefix = "", bool separator = false)
        {
            Label = label; Prefix = prefix; Separator = separator;
        }
    }

    public sealed partial class ExternalPage : Page
    {
        private MainWindow? _shell;
        private bool _updatingUi;
        private bool _trimMode;
        private DispatcherQueueTimer? _saveDebounce;
        private DispatcherQueueTimer? _applyDebounce;
        private readonly Throttle _applyThrottle;
        private bool _applyInFlight;
        private bool _applyAgain;
        private bool _allEffectsExpanded = true;
        private DispatcherQueueTimer? _previewTimer;
        private readonly Stopwatch _previewClock = Stopwatch.StartNew();

        private double _flashLevel;
        private double _flashDecay;
        private int _flashHue;
        private double _nextFlash;
        private string? _pinKey;
        private int _lastLitEffect = -1;

        // ---- VIA keymap / macros / encoder state ----
        private int _layerCount = -1;
        private int _selectedLayer;
        private int _selectedKey = -1;
        private (int r, int c)? _selectedMatrix;
        private int[][]? _keymapData;
        // The Essential75 firmware reports a 6x16 dynamic-keymap matrix (probe
        // dump 2026-11-20: values only in rows 0-5 / cols 0-15; the earlier
        // 8x22 assumption made each layer read overrun into the next layer's
        // data, which produced phantom GESC labels and wrong positions).
        private const int MatrixRows = 6;
        private const int MatrixCols = 16;
        private (int r, int c)[]? _keyMatrix;
        private string _selectedCategory = "Basic";

        private int _macroCount = -1;
        private int _macroSize = -1;
        private List<byte[]>? _macroRaw;
        private List<string>? _macroExpressions;
        private int _selectedMacro = -1;
        private int _selectedKeycode = -1;
        private bool _macroCodeMode;

        private MacroRecorder? _recorder;

        // ---- SelectorBar tab pages (WinUI-Gallery SelectorBarPage pattern) ----
        internal ExternalKeymapPage? KeymapTab;
        internal ExternalMacrosPage? MacrosTab;
        internal ExternalLightningPage? LightningTab;
        private int _previousTabIndex;

        internal void RegisterTab(Page tab)
        {
            KeymapTab = tab as ExternalKeymapPage;
            MacrosTab = tab as ExternalMacrosPage;
            LightningTab = tab as ExternalLightningPage;
        }

        internal void UnregisterTab(Page tab)
        {
            if (ReferenceEquals(tab, KeymapTab)) { KeymapTab = null; }
            if (ReferenceEquals(tab, MacrosTab)) { MacrosTab = null; }
            if (ReferenceEquals(tab, LightningTab)) { LightningTab = null; }
        }

        internal void TabSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
        {
            if (TabFrame is null) { return; }  // parse-time selection: frame not built yet
            var index = sender.Items.IndexOf(sender.SelectedItem);
            NavigateToTabIndex(index, sender);
        }

        private void NavigateToTabIndex(int index, SelectorBar sender)
        {
            System.Type pageType = index switch
            {
                0 => typeof(ExternalKeymapPage),
                1 => typeof(ExternalMacrosPage),
                _ => typeof(ExternalLightningPage),
            };

            // WinUI's built-in page-refresh entrance (the Windows 11 Settings
            // page transition), same as the top-level pages: the old tab fades
            // out over 150 ms, the new tab enters from +140 DIP over 300 ms.
            TabFrame.Navigate(pageType, this, new EntranceNavigationTransitionInfo());
            _previousTabIndex = index;
        }

        private KbState State => _shell?.State ?? App.Window!.State;
        private MainWindow Shell => _shell ?? App.Window!;
        private ViaHidService Hid => Shell.ViaHid;
        private ViaSyncService? Sync => Shell.SyncService;
        private ViaKeymapService? _keymapService;
        private ViaKeymapService Keymap => _keymapService ??= new ViaKeymapService(Hid);
        private readonly DispatcherQueue _uiQueue = DispatcherQueue.GetForCurrentThread();

        public ExternalPage()
        {
            InitializeComponent();
            // Sub-tab transitions: NavigationThemeTransition runs the built-in
            // page-refresh entrance for the EntranceNavigationTransitionInfo
            // passed in NavigateToTabIndex (same as the main PageHost).
            TabFrame.ContentTransitions = new TransitionCollection
            {
                new NavigationThemeTransition(),
            };
            // Leading-edge throttle: the first colour change applies immediately,
            // then at most every 60 ms while the picker is still being dragged
            // (same recipe as MainWindow's save throttle). A trailing debounce
            // here made the keyboard wait until the cursor stopped moving.
            _applyThrottle = new Throttle(_uiQueue, TimeSpan.FromMilliseconds(60), apply => _ = ApplyAsync());

            // Create + subscribe the preview timer ONCE. This page is cached
            // (NavigationCacheMode=Enabled), so doing this in OnNavigatedTo added
            // another Tick handler on every visit and multiplied the per-frame
            // preview cost.
            _previewTimer = _uiQueue.CreateTimer();
            _previewTimer.Interval = TimeSpan.FromMilliseconds(33);
            _previewTimer.Tick += OnPreviewTick;
        }

        private void OnPreviewTick(DispatcherQueueTimer? sender, object args) => RenderPreviewFrame();

        // ---------------------------------------------------------------- lifecycle

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _shell = e.Parameter as MainWindow ?? App.Window;

            Hid.Connected += OnHidConnected;
            Hid.Disconnected += OnHidDisconnected;
            if (Sync is { } sync) { sync.DeviceStateMirrored += OnDeviceMirrored; }
            PreviewEssential75.KeyClicked += OnPreviewKeyClicked;

            // Always render the live connection state first: a launch with the
            // board unplugged (or a cached page revisited while disconnected)
            // must show the empty state, never the stale controls.
            RenderConnectionState();
            if (Hid.IsConnected)
            {
                _ = RefreshDeviceStateAsync();
                _ = LoadKeymapAsync();
                _ = LoadMacrosAsync();
            }
            else
            {
                _ = TryConnectAsync();
            }

            RenderState();
            RenderGlowIndicator();
            RenderCategories();

            _previewTimer?.Start();
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            _previewTimer?.Stop();
            Hid.Connected -= OnHidConnected;
            Hid.Disconnected -= OnHidDisconnected;
            if (Sync is { } sync) { sync.DeviceStateMirrored -= OnDeviceMirrored; }
            PreviewEssential75.KeyClicked -= OnPreviewKeyClicked;
            _recorder?.Stop();
            _recorder = null;
        }

        private void OnHidConnected()
        {
            _ = _uiQueue.TryEnqueue(() =>
            {
                RenderConnectionState();
                _ = RefreshDeviceStateAsync();
                _ = LoadKeymapAsync();
                _ = LoadMacrosAsync();
            });
        }

        private void OnHidDisconnected()
        {
            _ = _uiQueue.TryEnqueue(() =>
            {
                _layerCount = -1;
                _keymapData = null;
                _keyMatrix = null;
                _macroRaw = null;
                _macroExpressions = null;
                _macroCount = -1;
                _macroSize = -1;
                RenderConnectionState();
                RenderLayers();
                RenderGlowIndicator();
            });
        }

        private void OnDeviceMirrored() => _ = _uiQueue.TryEnqueue(() => RenderState());

        private async Task TryConnectAsync()
        {
            // A successful open raises Connected, whose handler refreshes the
            // device state / keymap / macros exactly once.
            await Hid.ConnectAsync();
            RenderConnectionState();
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            ViaDefinitionStore.Reload();
            _ = TryConnectAsync();
        }

        private async void ImportDefinition_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
                var file = FileDialogService.OpenFile(hwnd, "Import a VIA definition JSON");
                if (file is null) { return; }
                Directory.CreateDirectory(ViaDefinitionStore.DefinitionsDirectory);
                var target = Path.Combine(ViaDefinitionStore.DefinitionsDirectory, Path.GetFileName(file));
                File.Copy(file, target, overwrite: true);
                ViaDefinitionStore.Reload();
                App.Log($"definition imported: {Path.GetFileName(file)}");
                await TryConnectAsync();
            }
            catch (Exception ex)
            {
                App.Log("definition import failed: " + ex.Message);
            }
        }

        private async void ClearDefinition_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                foreach (var f in Directory.GetFiles(ViaDefinitionStore.DefinitionsDirectory, "*.json"))
                {
                    File.Delete(f);
                }
                ViaDefinitionStore.Reload();
                App.Log("definition cleared");
                await TryConnectAsync();
            }
            catch (Exception ex)
            {
                App.Log("definition clear failed: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- connection + Lightning tab

        private async Task RefreshDeviceStateAsync()
        {
            try
            {
                var effect = await Hid.GetEffectAsync();
                var color = await Hid.GetColorAsync();
                var brightness = await Hid.GetBrightnessAsync();
                var speed = await Hid.GetSpeedAsync();

                if (_updatingUi) { return; }
                _updatingUi = true;
                try
                {
                    if (effect is { } ef) { State.ExternalEffect = ef; }
                    if (brightness is { } br) { State.ExternalBrightness = br; }
                    if (speed is { } sp) { State.ExternalSpeed = sp; }
                    if (color is { } c)
                    {
                        State.ExternalHue = c.Hue;
                        State.ExternalSat = c.Sat;
                    }
                    Sync?.MarkExternalApplied(State.ExternalEffect, State.ExternalHue,
                        State.ExternalSat, State.ExternalBrightness, State.ExternalSpeed);
                }
                finally
                {
                    _updatingUi = false;
                }
                RenderState();
            }
            catch
            {
                // A failed device read must not take the page down.
            }
        }

        private void RenderConnectionState()
        {
            var connected = Hid.IsConnected;
            EmptyState.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
            ConnectedContent.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            if (connected)
            {
                State.ExternalDevice = $"{Hid.VendorId:X4}:{Hid.ProductId:X4}";
                // The mockup titles the page AND the nav item after the board.
                var name = Hid.DeviceSummary.Split(" (")[0];
                if (string.IsNullOrWhiteSpace(name)) { name = "VIA Keyboard"; }
                State.ExternalDeviceName = name;
                Shell.SaveState();
                PageShellRoot.Title = Shell.SetExternalNavTitle(name);
            }
            else
            {
                // The device name is persisted only as the last-connected label;
                // the page title and nav item must not keep claiming a board is
                // connected while nothing is present.
                PageShellRoot.Title = Shell.SetExternalNavTitle(null);
            }
        }

        internal void RenderState()
        {
            RenderGlowIndicator();
            if (LightningTab is null) { return; }

            var definition = Hid.IsConnected
                ? ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId)
                : ViaDefinitionStore.GetForDevice(0, 0);

            var favKeys = (State.ExternalPinnedEffects ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
            var recKeys = (State.ExternalRecentEffects ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
            var currentKey = definition.Effects.FirstOrDefault(e => e.Id == State.ExternalEffect)?.Key;
            if (LightningTab is not null)
            {
                LightningTab.EffectPills.ItemsSource = definition.Effects
                .Where(e => !_trimMode || !State.ExternalDisabledEffects.Contains(e.Id))
                .Select(e => new ExternalPill(e.Id, e.Label, e.Key == currentKey));
                LightningTab.FavoriteEffectChips.ItemsSource = favKeys
                .Select(k => definition.Effects.FirstOrDefault(e => e.Key == k))
                .Where(e => e is not null)
                .Select(e => new ExternalPill(e!.Id, e.Label, e.Key == currentKey));
                LightningTab.RecentEffectChips.ItemsSource = recKeys
                .Select(k => definition.Effects.FirstOrDefault(e => e.Key == k))
                .Where(e => e is not null)
                .Select(e => new ExternalPill(e!.Id, e.Label, e.Key == currentKey));
            }

            if (!_updatingUi)
            {
                _updatingUi = true;
                try
                {
                    if (LightningTab is { } tab)
                    {
                        tab.BrightnessSlider.Value = State.ExternalBrightness;
                        tab.SpeedSlider.Value = State.ExternalSpeed;
                        tab.SyncToggle.IsOn = State.ExternalSync;
                        tab.BacklightToggle.IsOn = State.ExternalEffect != 0;
                        tab.BrightnessLabel.Text = $"{Math.Round(State.ExternalBrightness * 100.0 / 255.0):0}%";
                        tab.SpeedLabel.Text = $"{Math.Round(State.ExternalSpeed * 100.0 / 255.0):0}%";
                        tab.ColorPick.Color = ViaSyncService.HsvToRgb(State.ExternalHue, State.ExternalSat, 255);
                    }
                }
                finally
                {
                    _updatingUi = false;
                }
            }
        }

        internal void AssignEffect(string key, string label)
        {
            var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
            var id = definition.Effects.FirstOrDefault(e2 => e2.Key == key)?.Id ?? 0;
            State.ExternalEffect = id;
            State.ExternalRecentEffects = StateStore.PushRecentEffects(State.ExternalRecentEffects, key);
            QueueApply();
            RenderState();
        }

        internal void EffectPill_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: ExternalPill pill }) { return; }
            var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
            var key = definition.Effects.FirstOrDefault(e2 => e2.Id == pill.Id)?.Key;
            if (key is null) { return; }
            AssignEffect(key, pill.Label);
        }

        internal void EffectChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: ExternalPill pill }) { return; }
            var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
            var key = definition.Effects.FirstOrDefault(e2 => e2.Id == pill.Id)?.Key;
            if (key is null) { return; }
            AssignEffect(key, pill.Label);
        }

        private void Trim_Click(object sender, RoutedEventArgs e)
        {
            _trimMode = !_trimMode;
            RenderState();
        }

        internal void PinMenu_Opening(object sender, object e)
        {
            try
            {
                if (sender is not MenuFlyout flyout) { return; }
                var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
                var current = definition.Effects.FirstOrDefault(e2 => e2.Id == State.ExternalEffect);
                _pinKey = current?.Key;
                if (_pinKey is not null && flyout.Items.Count > 0)
                {
                    var pinned = (State.ExternalPinnedEffects ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Contains(_pinKey);
                    ((MenuFlyoutItem)flyout.Items[0]).Text = pinned ? "Unpin from favorites" : "Pin to favorites";
                }
            }
            catch
            {
                _pinKey = null;
            }
        }

        internal void PinMenu_Click(object sender, RoutedEventArgs e)
        {
            if (_pinKey is null) { return; }
            State.ExternalPinnedEffects = StateStore.TogglePinnedEffect(State.ExternalPinnedEffects, _pinKey);
            Shell.SaveState();
            RenderState();
        }

        internal void BrightnessSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            if (LightningTab is null) { return; }
            if (_updatingUi) { return; }
            State.ExternalBrightness = (int)Math.Clamp(LightningTab.BrightnessSlider.Value, 0, LightningTab.BrightnessSlider.Maximum);
            LightningTab.BrightnessLabel.Text = $"{Math.Round(State.ExternalBrightness * 100.0 / 255.0):0}%";
            _applyThrottle.Notify();
        }

        private void ResetBrightness_Click(object sender, RoutedEventArgs e)
        {
            if (!_updatingUi) { State.ExternalBrightness = 255; }
            if (LightningTab is { } tab) { tab.BrightnessSlider.Value = 255; }
        }

        internal void SpeedSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            if (LightningTab is null) { return; }
            if (_updatingUi) { return; }
            State.ExternalSpeed = (int)Math.Clamp(LightningTab.SpeedSlider.Value, 0, LightningTab.SpeedSlider.Maximum);
            LightningTab.SpeedLabel.Text = $"{Math.Round(State.ExternalSpeed * 100.0 / 255.0):0}%";
            _applyThrottle.Notify();
        }

        private void ResetSpeed_Click(object sender, RoutedEventArgs e)
        {
            if (!_updatingUi) { State.ExternalSpeed = 128; }
            if (LightningTab is { } tab) { tab.SpeedSlider.Value = 128; }
        }

        internal void ColorPick_ColorChanged(object sender, Microsoft.UI.Xaml.Controls.ColorChangedEventArgs args)
        {
            if (LightningTab is null) { return; }
            if (_updatingUi) { return; }
            // Use the event payload (not ColorPick.Color): the toolkit raises
            // ColorChanged with the new colour before the Color property settles,
            // which is why the old code only saw the final value on release.
            var (hue, sat) = ViaSyncService.RgbToHsv(args.NewColor);
            State.ExternalHue = hue;
            State.ExternalSat = sat;
            // Live apply while dragging, including when Sync is on (ApplyAsync
            // mirrors into State.Color + Shell.SaveState for the built-in board).
            _applyThrottle.Notify();
        }

        internal void Sync_Toggled(object sender, RoutedEventArgs e)
        {
            if (LightningTab is null) { return; }
            if (_updatingUi) { return; }
            State.ExternalSync = LightningTab.SyncToggle.IsOn;
            Shell.SaveState();
            Shell.RefreshExternalNavTitle();
        }

        /// <summary>The Lightning tab's backlight toggle = lights on/off on the board.</summary>
        internal void BacklightToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (LightningTab is null) { return; }
            if (_updatingUi) { return; }
            if (!(LightningTab.BacklightToggle.IsOn))
            {
                _lastLitEffect = State.ExternalEffect;
                State.ExternalEffect = 0; // "none"
            }
            else
            {
                State.ExternalEffect = _lastLitEffect > 0 ? _lastLitEffect : 1;
            }
            QueueApply();
        }

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            App.Log("lighting: saving to keyboard");
            await Hid.SaveEepromAsync();
            App.Log("lighting: saved to the keyboard");
        }

        internal void QueueApply()
        {
            if (_applyDebounce is null)
            {
                _applyDebounce = _uiQueue.CreateTimer();
            }
            _applyDebounce.Debounce(TimeSpan.FromMilliseconds(400), () => _ = ApplyAsync());
        }

        private async Task ApplyAsync()
        {
            // Serialize whole apply passes: the live picker throttle can overlap
            // a slider debounce, and interleaving their HID transactions would
            // make the diff against Sync.LastPushed unreliable. A second request
            // during a pass just re-runs once with the newest state.
            if (_applyInFlight)
            {
                _applyAgain = true;
                return;
            }

            _applyInFlight = true;
            try
            {
                do
                {
                    _applyAgain = false;
                    await ApplyOnceAsync();
                }
                while (_applyAgain);
            }
            finally
            {
                _applyInFlight = false;
            }
        }

        private async Task ApplyOnceAsync()
        {
            try
            {
                if (!Hid.IsConnected)
                {
                    return; // disconnected: the page shows the empty state instead
                }
                var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
                var matched = definition.Effects.FirstOrDefault(e => e.Id == State.ExternalEffect)
                    ?? definition.Effects.FirstOrDefault(e => e.Key == "solid_color");
                var effectKey = matched?.Key ?? "solid_color";
                var effectId = matched?.Id ?? 0;
                var brightness = State.ExternalEffect == 0 ? 0 : Math.Clamp(State.ExternalBrightness, 0, 255);
                var speed = State.ExternalSpeed;

                if (effectId != Sync?.LastPushed.Effect)
                {
                    await Hid.SetEffectAsync((byte)effectId);
                }
                if (State.ExternalHue != Sync?.LastPushed.Hue || State.ExternalSat != Sync?.LastPushed.Sat)
                {
                    await Hid.SetColorAsync((byte)State.ExternalHue, (byte)State.ExternalSat);
                }
                if (Math.Abs(brightness - (Sync?.LastPushed.Brightness ?? -1)) > 2)
                {
                    await Hid.SetBrightnessAsync((byte)brightness);
                }
                if (speed != Sync?.LastPushed.Speed)
                {
                    await Hid.SetSpeedAsync((byte)speed);
                }
                if (!Hid.IsConnected)
                {
                    return; // the handle died mid-write; the page is switching to the empty state
                }

                if (State.ExternalSync)
                {
                    State.Color = ViaSyncService.HsvToRgb(State.ExternalHue, State.ExternalSat, 255);
                    State.Brightness = brightness;
                    State.Speed = Math.Clamp(0.25 + speed / 68.0, 0.25, 4.0);
                    State.Mode = ViaSyncService.ExternalEffectToInternal(effectKey) ?? State.LastEffectMode;
                }

                State.ExternalEffect = effectId;
                State.ExternalBrightness = brightness;
                State.ExternalSpeed = speed;
                Shell.SaveState();

                if (_saveDebounce is null)
                {
                    _saveDebounce = _uiQueue.CreateTimer();
                }
                _saveDebounce.Debounce(TimeSpan.FromSeconds(2.5), () => _ = Hid.SaveEepromAsync());
            }
            catch
            {
                // apply failures surface on the next device poll
            }
        }

        // ---------------------------------------------------------------- keymap (Keymap tab)

        private async Task LoadKeymapAsync()
        {
            try
            {
                _layerCount = await Keymap.GetLayerCountAsync();
                App.Log($"LoadKeymap: layerCount={_layerCount}");
                if (_layerCount <= 0)
                {
                    App.Log("keymap: firmware reports no dynamic keymap layers");
                    return;
                }
                _keymapData = await Keymap.ReadKeymapAsync(_layerCount, MatrixRows, MatrixCols);
                App.Log($"LoadKeymap: read {_keymapData[0].Length} positions/layer");
                BuildKeyMatrix();
                RenderLayers();
                App.Log($"keymap loaded: {_layerCount} layers, matrix {MatrixRows}x{MatrixCols}");
            }
            catch (Exception ex)
            {
                App.Log($"LoadKeymap FAILED: {ex}");
            }
        }

        /// <summary>
        /// Maps every visual key to its matrix position by matching the key's
        /// expected default keycode (data `kc`) against the layer-0 keymap read
        /// from the board - the firmware's matrix column order doesn't follow the
        /// visual order beyond the first row (probe + live render confirmed).
        /// Unmatched keys (knob, Fn, extras) pair with leftover matrix positions
        /// in the same row band.
        /// </summary>
        private void BuildKeyMatrix()
        {
            if (_keymapData is null || _keymapData.Length == 0)
            {
                return;
            }
            var layer0 = _keymapData[0];
            var layout = KeyboardLayoutData.Essential75;
            // (-1,-1) sentinel = unmapped: renders the physical legend and
            // reports "no matrix position" instead of the (0,0) default.
            _keyMatrix = new (int r, int c)[layout.Keys.Count];
            for (var i = 0; i < _keyMatrix.Length; i++) { _keyMatrix[i] = (-1, -1); }

            // matrix rows: group the read positions by the row echo (8 rows, 22 cols)
            // claimed[layer, pos] guards against double-assignment.
            var claimed = new bool[MatrixRows, MatrixRows * MatrixCols];  // matrix rows, not layers

            // pass 1: prefer an unclaimed position in the same matrix row band
            for (var rowIndex = 0; rowIndex < layout.Keys.Count; rowIndex++)
            {
                var key = layout.Keys[rowIndex];
                if (key.Kc is null || key.Shape == KeyShape.Knob)
                {
                    continue;
                }
                if (ViaMacroCodec.ByteForName(key.Kc) is not { } expected)
                {
                    continue;
                }
                var matrixRow = RowBandOf(rowIndex);
                if (matrixRow >= MatrixRows) { continue; }

                for (var c = 0; c < MatrixCols; c++)
                {
                    var pos = matrixRow * MatrixCols + c;
                    if (claimed[matrixRow, pos] || pos >= layer0.Length)
                    {
                        continue;
                    }
                    if (layer0[pos] == expected)
                    {
                        _keyMatrix[rowIndex] = (matrixRow, c);
                        claimed[matrixRow, pos] = true;
                        break;
                    }
                }
            }

            // pass 2: the firmware's matrix column order doesn't follow the visual
            // order beyond row 0 (live render proved it) - search the whole matrix
            for (var rowIndex = 0; rowIndex < layout.Keys.Count; rowIndex++)
            {
                var key = layout.Keys[rowIndex];
                if (_keyMatrix[rowIndex].r >= 0 || key.Kc is null || key.Shape == KeyShape.Knob)
                {
                    continue;
                }
                if (ViaMacroCodec.ByteForName(key.Kc) is not { } expected)
                {
                    continue;
                }
                for (var mr = 0; mr < MatrixRows; mr++)
                {
                    var matched = false;
                    for (var c = 0; c < MatrixCols; c++)
                    {
                        var pos = mr * MatrixCols + c;
                        if (claimed[mr, pos] || pos >= layer0.Length)
                        {
                            continue;
                        }
                        if (layer0[pos] == expected)
                        {
                            _keyMatrix[rowIndex] = (mr, c);
                            claimed[mr, pos] = true;
                            matched = true;
                            break;
                        }
                    }
                    if (matched) { break; }
                }
            }

            // pass 3: keys whose value never appeared stay unmapped (they render
            // their physical legend and report "no matrix position" on click).

            // debug: dump the derived mapping + raw layer-0 rows
            for (var mr = 0; mr < 6; mr++)
            {
                var rowVals = new List<string>();
                for (var c = 0; c < 15; c++)
                {
                    var v = layer0[mr * MatrixCols + c];
                    rowVals.Add(layer0[mr * MatrixCols + c] == 0x7C16
                        ? "GESC"
                        : ViaMacroCodec.NameForByte(v) ?? v.ToString("X4"));
                }
                App.Log($"keymap row {mr}: {string.Join(' ', rowVals)}");
            }
            for (var i2 = 0; i2 < layout.Keys.Count; i2++)
            {
                App.Log($"keymap map: idx={i2} '{layout.Keys[i2].Label}' kc={layout.Keys[i2].Kc} -> ({_keyMatrix[i2].r},{_keyMatrix[i2].c})");
            }
        }

        /// <summary>Visual row band (0..5) for a key index, from the layout's y values.</summary>
        private int RowBandOf(int keyIndex)
        {
            var layout = KeyboardLayoutData.Essential75;
            var y = layout.Keys[keyIndex].Y;
            var bands = layout.Keys.Select((k, i2) => (k.Y, i2))
                .GroupBy(t => t.Y).OrderBy(g => g.Key).ToList();
            for (var b = 0; b < bands.Count; b++)
            {
                if (bands[b].Any(t => t.i2 == keyIndex))
                {
                    return b < MatrixRows ? b : MatrixRows - 1;
                }
            }
            return MatrixRows - 1;
        }

        internal void RenderLayers()
        {
            if (_layerCount <= 0)
            {
                LayerChips.ItemsSource = Array.Empty<LayerPill>();
                return;
            }
            LayerChips.ItemsSource = Enumerable.Range(0, _layerCount)
                .Select(i => new LayerPill(i, i == _selectedLayer))
                .ToList();
        }

        private void LayerChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: LayerPill pill })
            {
                return;
            }
            _selectedLayer = pill.Index;
            RenderLayers();
        }

        internal void RenderCategories()
        {
            if (KeymapTab is null) { return; }
            KeymapTab.CategoryChips.ItemsSource = new[] { "Basic", "Media", "Macro", "Layers", "Special", "Lightning", "Custom" }
                .Select(c => new CategoryPill(c, c == _selectedCategory))
                .ToList();
            RenderKeycodeChips();
        }

        internal void CategoryChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: CategoryPill pill })
            {
                return;
            }
            _selectedCategory = pill.Label;
            RenderCategories();
        }

        // Shifted legends for the stacked keycode tiles (VIA KB_Mapping.png:
        // "! over 1", "@ over 2", ...).
        private static readonly System.Collections.Generic.Dictionary<string, string> ShiftedLegends = new()
        {
            ["KC_1"] = "!", ["KC_2"] = "@", ["KC_3"] = "#", ["KC_4"] = "$", ["KC_5"] = "%",
            ["KC_6"] = "^", ["KC_7"] = "&", ["KC_8"] = "*", ["KC_9"] = "(", ["KC_0"] = ")",
            ["KC_MINS"] = "_", ["KC_EQL"] = "+", ["KC_LBRC"] = "{", ["KC_RBRC"] = "}",
            ["KC_BSLS"] = "|", ["KC_SCLN"] = ":", ["KC_QUOT"] = "\"",
            ["KC_COMM"] = "<", ["KC_DOT"] = ">", ["KC_SLSH"] = "?",
        };

        internal void RenderKeycodeChips()
        {
            if (KeymapTab is null) { return; }
            var current = SelectedKeycodeValue();
            var list = ViaMacroCodec.Keycodes
                .Where(k => k.Category == _selectedCategory)
                .OrderBy(k => k.Value)
                .ToList();

            // The mockup's Basic order opens with Nothing, the transparent arrow
            // and Esc before the letters — pull Esc up next to them.
            if (_selectedCategory == "Basic")
            {
                var escIndex = list.FindIndex(k => k.Code is "KC_ESCAPE" or "KC_ESC");
                if (escIndex >= 0)
                {
                    var esc = list[escIndex];
                    list.RemoveAt(escIndex);
                    var at = list.FindIndex(k => k.Code == "KC_TRNS") + 1;
                    list.Insert(Math.Min(Math.Max(at, 2), list.Count), esc);
                }
            }

            KeymapTab.KeycodeChips.ItemsSource = list
                .Select(k => new KeycodePill(
                    k.Value, k.Code, k.Label,
                    ShiftedLegends.TryGetValue(k.Code, out var shifted) ? shifted : "",
                    k.Value == current))
                .ToList();
        }

        private int? SelectedKeycodeValue()
        {
            if (_selectedKey < 0 || _keymapData is null || _keyMatrix is null || _selectedKey >= _keyMatrix.Length)
            {
                return null;
            }
            var (r, c) = _keyMatrix[_selectedKey];
            if (r < 0 || c < 0 || _selectedLayer >= _keymapData.Length || r * MatrixCols + c >= _keymapData[_selectedLayer].Length)
            {
                return null;
            }
            var kc = _keymapData[_selectedLayer][r * MatrixCols + c];
            return kc >= 0 ? kc : null;
        }

        private void OnPreviewKeyClicked(int keyIndex)
        {
            if (!Hid.IsConnected || _keymapData is null || _keyMatrix is null || keyIndex >= _keyMatrix.Length)
            {
                return;
            }
            _selectedKey = keyIndex;
            PreviewEssential75.SetSelectedKey(keyIndex);
            if (KeyboardLayoutData.Essential75.Keys[keyIndex].Shape == KeyShape.Knob)
            {
                _selectedMatrix = null;
                RenderKeycodeChips();
                var cw = Keymap.GetEncoderAsync(_selectedLayer, 0, true).Result;
                var ccw = Keymap.GetEncoderAsync(_selectedLayer, 0, false).Result;
                App.Log("encoder selected");
                return;
            }
            var mapped = _keyMatrix[keyIndex];
            _selectedMatrix = mapped.r >= 0 && mapped.c >= 0 ? mapped : null;
            _selectedKeycode = SelectedKeycodeValue() ?? -1;
            RenderKeycodeChips();
            App.Log(_selectedMatrix is { } m
                ? $"key selected at (row {m.r}, col {m.c}) on layer {_selectedLayer}"
                : "key selected - no matrix position");
        }

        internal async void KeycodeChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: KeycodePill pill } || _selectedKey < 0)
            {
                return;
            }
            if (_selectedMatrix is null && _selectedKey >= 0 &&
                KeyboardLayoutData.Essential75.Keys[_selectedKey].Shape == KeyShape.Knob)
            {
                var okE = await Keymap.SetEncoderAsync(_selectedLayer, 0, true, pill.Value);
                var read = await Keymap.GetEncoderAsync(_selectedLayer, 0, true);
            App.Log(okE ? "encoder CW written" : "encoder write failed");
                return;
            }
            if (_selectedMatrix is not { } m || m.r < 0 || _keymapData is null)
            {
                App.Log("assign: this key has no matrix position");
                return;
            }
            var ok = await Keymap.SetKeycodeAsync(_selectedLayer, m.r, m.c, pill.Value);
            if (!ok)
            {
                App.Log("assign: keycode write failed - no answer");
                return;
            }
            var verify = await Keymap.GetKeycodeAsync(_selectedLayer, m.r, m.c);
            _keymapData[_selectedLayer][m.r * MatrixCols + m.c] = verify;
            App.Log(verify == pill.Value
                ? $"assign: {pill.Label} -> (row {m.r}, col {m.c}) layer {_selectedLayer} verified by read-back"
                : $"assign: {pill.Label} -> (row {m.r}, col {m.c}) read-back returned 0x{verify:X4} - FLAG");
            RenderKeycodeChips();
        }

        // ---------------------------------------------------------------- macros (Macros tab)

        private async Task LoadMacrosAsync()
        {
            // The interface occasionally answers with misaligned reports after a
            // fresh open (probe-verified); a retry clears it, and a stubborn
            // desync needs a full interface re-open.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await LoadMacrosCoreAsync();
                if (_macroCount > 0 && _macroSize > 0)
                {
                    if (attempt > 0) { App.Log("macros: recovery attempt " + attempt + " succeeded"); }
                    break;
                }
                App.Log("macros: read looked misaligned - attempt " + (attempt + 1));
                if (attempt == 1)
                {
                    App.Log("macros: re-opening the interface");
                    await Hid.ConnectAsync();
                }
                await Task.Delay(120);
            }
        }

        private async Task LoadMacrosCoreAsync()
        {
            _macroCount = await Keymap.GetMacroCountAsync();
            _macroSize = await Keymap.GetMacroBufferSizeAsync();
            if (_macroCount <= 0 || _macroSize <= 0)
            {
                return;
            }
            var buffer = await Keymap.GetMacroBufferAsync(_macroSize);
            if (buffer is null)
            {
                return;
            }
            _macroRaw = ViaMacroCodec.SplitMacros(buffer);
            _macroExpressions = _macroRaw.Select(ViaMacroCodec.BytesToExpression).ToList();
            _selectedMacro = 0;
            RenderMacroChips();
            RenderMacroEditor();
        }

        internal void RenderMacroChips()
        {
            if (_macroCount <= 0 || MacrosTab is null) { return; }
            MacrosTab.MacroChips.ItemsSource = Enumerable.Range(0, _macroCount)
                .Select(i => new MacroPill(i, i == _selectedMacro))
                .ToList();
        }

        internal void MacroChip_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { DataContext: MacroPill pill })
            {
                return;
            }
            _selectedMacro = pill.Index;
            RenderMacroChips();
            RenderMacroEditor();
        }

        internal void RenderMacroEditor()
        {
            if (MacrosTab is null) { return; }
            if (_macroExpressions is null || _selectedMacro < 0 || _selectedMacro >= _macroExpressions.Count)
            {
                return;
            }
            var expression = _macroExpressions[_selectedMacro];
            MacrosTab.RecordModeToggle.IsChecked = !_macroCodeMode;
            MacrosTab.CodeModeToggle.IsChecked = _macroCodeMode;
            MacrosTab.RecordPanel.Visibility = _macroCodeMode ? Visibility.Collapsed : Visibility.Visible;
            MacrosTab.CodePanel.Visibility = _macroCodeMode ? Visibility.Visible : Visibility.Collapsed;
            MacrosTab.RecordStartButton.Visibility = _macroCodeMode ? Visibility.Collapsed : Visibility.Visible;

            if (_macroCodeMode)
            {
                MacrosTab.MacroCodeBox.Text = expression;
            }
            else
            {
                RenderRecordSequence(expression);
            }

            var bytes = ViaMacroCodec.ExpressionToBytes(expression);
            UpdateByteMeter(bytes.Count);
        }

        internal void RenderRecordSequence(string expression)
        {
            if (MacrosTab is null) { return; }
            // Walk the expression IN ORDER so literal characters land between the
            // modifier actions the way they were recorded ("^ Win > ⌄ Shift > s").
            var events = new List<(string Label, string Prefix)>();
            foreach (var m in System.Text.RegularExpressions.Regex.Matches(expression, @"\{[^{}]*\}|[^{}]+"))
            {
                var token = m.ToString() ?? "";
                if (token.StartsWith("{"))
                {
                    var inner = token[1..^1];
                    if (inner.StartsWith('+'))
                    {
                        events.Add((ViaMacroCodec.ShortLabel(inner[1..]), "↓"));
                    }
                    else if (inner.StartsWith('-'))
                    {
                        events.Add((ViaMacroCodec.ShortLabel(inner[1..]), "↑"));
                    }
                    else if (inner.All(char.IsDigit))
                    {
                        events.Add(($"{inner}ms", "⏱"));
                    }
                    else
                    {
                        foreach (var name in inner.Split(','))
                        {
                            events.Add((ViaMacroCodec.ShortLabel(name.Trim()), ""));
                        }
                    }
                }
                else
                {
                    foreach (var ch in token)
                    {
                        events.Add((ch.ToString(), ""));
                    }
                }
            }

            var chips = events
                .Select((e2, i2) => new RecordEventChip(e2.Label, e2.Prefix, i2 < events.Count - 1))
                .ToList();
            MacrosTab.RecordSequence.ItemsSource = chips.Count == 0
                ? new[] { new RecordEventChip("No macros recorded yet, to begin, click Start.") }
                : chips;
        }

        internal void UpdateByteMeter(int used)
        {
            if (MacrosTab is not { } tab) { return; }
            tab.ByteMeterText.Text = $"{used} / {Math.Max(_macroSize, 0)} Bytes of Space used";
            tab.ByteMeter.Value = _macroSize > 0 ? Math.Clamp((double)used / _macroSize, 0, 1) : 0;
        }

        private void SetMacroMode(bool code)
        {
            _macroCodeMode = code;
            if (MacrosTab is not null)
            {
                MacrosTab.RecordModeToggle.IsChecked = !code;
                MacrosTab.CodeModeToggle.IsChecked = code;
            }
            RenderMacroEditor();
        }

        internal void RecordMode_Click(object sender, RoutedEventArgs e)
        {
            SetMacroMode(code: false);
        }

        internal void CodeMode_Click(object sender, RoutedEventArgs e)
        {
            SetMacroMode(code: true);
        }

        internal void RecordStart_Click(object sender, RoutedEventArgs e)
        {
            if (MacrosTab is null) { return; }
            if (_recorder is { Recording: true })
            {
                _recorder.Stop();
                _recorder = null;
                MacrosTab.RecordStartButton.Content = "Start";
                MacrosTab.RecordStartButton.IsEnabled = true;
                return;
            }
            MacrosTab.RecordSequence.ItemsSource = Array.Empty<RecordEventChip>();
            _recorder = new MacroRecorder();
            _recorder.EventCaptured += ev => _ = _uiQueue.TryEnqueue(() =>
            {
                var current = (MacrosTab?.RecordSequence.ItemsSource as IEnumerable<RecordEventChip>) ?? Array.Empty<RecordEventChip>();
                if (MacrosTab is not null)
                {
                    MacrosTab.RecordSequence.ItemsSource = current.Append(new RecordEventChip(ev)).ToList();
                }
            });
            _recorder.Start();
            MacrosTab.RecordStartButton.Content = "Stop";
        }

        internal async void MacroSave_Click(object sender, RoutedEventArgs e) => await SaveMacroAsync();

        private async Task SaveMacroAsync()
        {
            if (_macroRaw is null || _selectedMacro < 0 || _macroSize <= 0)
            {
                return;
            }
            var expression = _macroCodeMode
                ? MacrosTab?.MacroCodeBox.Text ?? ""
                : RecordSequenceToExpression();
            var newBytes = ViaMacroCodec.ExpressionToBytes(expression);
            if (newBytes.Count > _macroSize - 1)
            {
                return;
            }
            _macroExpressions![_selectedMacro] = expression;

            var macroList = _macroRaw.Select(b => b.ToList()).ToList();
            while (macroList.Count < _macroCount) { macroList.Add(new List<byte>()); }
            macroList[_selectedMacro] = newBytes;

            var buffer = new List<byte>();
            foreach (var m in macroList)
            {
                buffer.AddRange(m);
                buffer.Add(0x00);
            }
            while (buffer.Count < _macroSize) { buffer.Add(0x00); }
            buffer[^1] = 0x00;

            var ok = await Keymap.SetMacroBufferAsync(buffer, _macroSize);
            var reread = await Keymap.GetMacroBufferAsync(_macroSize);
            var match = reread is not null && reread.SequenceEqual(buffer);
            _macroRaw = ViaMacroCodec.SplitMacros(buffer);
            RenderRecordSequence(expression);
        }

        /// <summary>Converts the recorded event chips into a macro expression.</summary>
        private string RecordSequenceToExpression()
        {
            var parts = new List<string>();
            foreach (var chip in (MacrosTab?.RecordSequence.ItemsSource as IEnumerable<RecordEventChip>) ?? Array.Empty<RecordEventChip>())
            {
                var label = chip.Label;
                if (label.StartsWith('\u2302')) { parts.Add("{+" + ViaMacroCodec.NameForLabel(label[2..]) + "}"); }
                else if (label.StartsWith('\u2713')) { parts.Add("{-" + ViaMacroCodec.NameForLabel(label[2..]) + "}"); }
                else
                {
                    var name = ViaMacroCodec.NameForLabel(label);
                    parts.Add(name is null ? label.Replace("{", "\\{") : "{" + name + "}");
                }
            }
            return string.Join("", parts);
        }

        internal async void MacroUndo_Click(object sender, RoutedEventArgs e)
        {
            if (_macroSize <= 0) { return; }
            var buffer = await Keymap.GetMacroBufferAsync(_macroSize);
            if (buffer is null) { return; }
            _macroRaw = ViaMacroCodec.SplitMacros(buffer);
            _macroExpressions = _macroRaw.Select(ViaMacroCodec.BytesToExpression).ToList();
            RenderMacroEditor();
        }

        internal async void MacroDelete_Click(object sender, RoutedEventArgs e)
        {
            if (MacrosTab is null || _selectedMacro < 0 || _macroExpressions is null) { return; }
            MacrosTab.MacroCodeBox.Text = "";
            _macroExpressions[_selectedMacro] = "";
            await SaveMacroAsync();
        }

        internal void MacroCode_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (MacrosTab is null) { return; }
            var bytes = ViaMacroCodec.ExpressionToBytes(MacrosTab.MacroCodeBox.Text);
            UpdateByteMeter(bytes.Count);
        }

        // ---------------------------------------------------------------- layouts (save/load bundle)

        private async void ExportLayout_Click(object sender, RoutedEventArgs e)
        {
            if (!Hid.IsConnected || _keymapData is null)
            {
                App.Log("layout: connect the keyboard first");
                return;
            }
            try
            {
                var macros = _macroRaw ?? new List<byte[]>();
                if (_macroExpressions is not null && _macroExpressions.Count == macros.Count)
                {
                    macros = _macroExpressions.Select(ViaMacroCodec.ExpressionToBytes).Select(m => m.ToArray()).ToList();
                }
                var bundle = new
                {
                    device = $"{Hid.VendorId:X4}:{Hid.ProductId:X4}",
                    layers = _layerCount,
                    rows = MatrixRows,
                    cols = MatrixCols,
                    keymap = _keymapData,
                    // The import path decodes VIA expression text, so serialize the
                    // bytes as expressions (base64 here would be re-encoded as
                    // literal characters on import and corrupt the device macros).
                    macros = macros.Select(ViaMacroCodec.BytesToExpression),
                    lighting = new
                    {
                        effect = State.ExternalEffect,
                        hue = State.ExternalHue,
                        sat = State.ExternalSat,
                        brightness = State.ExternalBrightness,
                        speed = State.ExternalSpeed,
                    },
                };
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
                var file = FileDialogService.SaveFile(hwnd, $"layout-{Hid.ProductId:X4}.json");
                if (file is null) { return; }
                await File.WriteAllTextAsync(file, System.Text.Json.JsonSerializer.Serialize(bundle,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                App.Log("layout exported to " + file);
            }
            catch (Exception ex)
            {
                App.Log("layout export failed: " + ex.Message);
            }
        }

        private async void ImportLayout_Click(object sender, RoutedEventArgs e)
        {
            if (!Hid.IsConnected || _layerCount <= 0)
            {
                App.Log("layout: connect the keyboard first");
                return;
            }
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
                var file = FileDialogService.OpenFile(hwnd);
                if (file is null) { return; }
                using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(file));
                var root = doc.RootElement;

                if (root.TryGetProperty("keymap", out var km))
                {
                    var map = System.Text.Json.JsonSerializer.Deserialize<int[][]>(km);
                    if (map is not null && map.Length == _layerCount)
                    {
                        _keymapData = map;
                        await Keymap.WriteKeymapAsync(_layerCount, MatrixRows, MatrixCols, map);
                    }
                }
                if (root.TryGetProperty("macros", out var mc))
                {
                    var macroTexts = System.Text.Json.JsonSerializer.Deserialize<string[]>(mc);
                    if (macroTexts is not null)
                    {
                        var buffer = new List<byte>();
                        foreach (var expr in macroTexts)
                        {
                            var b = ViaMacroCodec.ExpressionToBytes(expr);
                            b.Add(0x00);
                            buffer.AddRange(b.Take(Math.Max(_macroSize - buffer.Count - 1, 0)));
                        }
                        while (buffer.Count < _macroSize) { buffer.Add(0x00); }
                        buffer[_macroSize - 1] = 0x00;
                        await Keymap.SetMacroBufferAsync(buffer, _macroSize);
                        _macroRaw = ViaMacroCodec.SplitMacros(buffer);
                        _macroExpressions = _macroRaw.Select(ViaMacroCodec.BytesToExpression).ToList();
                        RenderMacroEditor();
                    }
                }
                if (root.TryGetProperty("lighting", out var li))
                {
                    if (li.TryGetProperty("effect", out var ef)) { State.ExternalEffect = ef.GetInt32(); }
                    if (li.TryGetProperty("hue", out var hu)) { State.ExternalHue = hu.GetInt32(); }
                    if (li.TryGetProperty("sat", out var sa)) { State.ExternalSat = sa.GetInt32(); }
                    if (li.TryGetProperty("brightness", out var br)) { State.ExternalBrightness = br.GetInt32(); }
                    if (li.TryGetProperty("speed", out var sp)) { State.ExternalSpeed = sp.GetInt32(); }
                    QueueApply();
                }
                RenderState();
                App.Log("layout imported and written to the keyboard");
            }
            catch (Exception ex)
            {
                App.Log("layout import failed: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------- preview

        internal void RecentChevron_Click(object sender, RoutedEventArgs e)
        {
            if (LightningTab is null) { return; }
            _allEffectsExpanded = !_allEffectsExpanded;
            AnimateAllEffects(_allEffectsExpanded);
        }

        /// <summary>
        /// Reveals/collapses the All effects child card inside the Recent effects
        /// card. The card's height is animated (with a clip that tracks it) so the
        /// layout below moves smoothly, matching the SettingsExpander reveal used
        /// elsewhere; the chevron rotates with the same timing.
        /// </summary>
        private void AnimateAllEffects(bool expand)
        {
            var tab = LightningTab;
            if (tab?.AllEffectsClip is null || tab.AllEffectsCard is null) { return; }

            var host = tab.AllEffectsClip;
            var card = tab.AllEffectsCard;

            if (tab.RecentChevronRotate is { } rotate)
            {
                var spin = new Storyboard();
                var angle = new DoubleAnimation
                {
                    To = expand ? 0d : 180d,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(angle, rotate);
                Storyboard.SetTargetProperty(angle, "Angle");
                spin.Children.Add(angle);
                spin.Begin();
            }

            // Clip to the animated height so the card's content cannot spill out
            // while it is smaller than its natural size.
            if (host.Clip is not RectangleGeometry clip)
            {
                clip = new RectangleGeometry();
                host.Clip = clip;
            }
            clip.Rect = new Rect(0, 0, host.ActualWidth, Math.Max(0, host.ActualHeight));

            var storyboard = new Storyboard();
            var fade = new DoubleAnimation
            {
                To = expand ? 1d : 0d,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(fade, card);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);

            if (expand)
            {
                host.Margin = new Thickness(0, 8, 0, 0);
                var width = host.ActualWidth > 0 ? host.ActualWidth : Math.Max(0, tab.ActualWidth - 32);
                card.Measure(new Size(width, double.PositiveInfinity));
                var target = Math.Max(0, card.DesiredSize.Height);
                host.Height = 0;

                var grow = new DoubleAnimation
                {
                    From = 0,
                    To = target,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Storyboard.SetTarget(grow, host);
                Storyboard.SetTargetProperty(grow, "Height");
                storyboard.Children.Add(grow);
                storyboard.Completed += (_, _) =>
                {
                    host.Height = double.NaN;
                    host.Clip = null;
                    card.Opacity = 1;
                };
            }
            else
            {
                var shrink = new DoubleAnimation
                {
                    From = host.ActualHeight,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true,
                };
                Storyboard.SetTarget(shrink, host);
                Storyboard.SetTargetProperty(shrink, "Height");
                storyboard.Children.Add(shrink);
                storyboard.Completed += (_, _) =>
                {
                    host.Height = 0;
                    host.Margin = new Thickness(0);
                    card.Opacity = 0;
                };
            }

            storyboard.Begin();
        }

        internal void MacroEdit_Click(object sender, RoutedEventArgs e)
        {
            if (MacrosTab is null) { return; }
            SetMacroMode(code: true);
            MacrosTab.MacroCodeBox.Focus(FocusState.Programmatic);
        }

        internal void MacroDelay_Click(object sender, RoutedEventArgs e)
        {
            if (MacrosTab is null) { return; }
            SetMacroMode(code: true);
            var insert = "{100}";
            var at = MacrosTab.MacroCodeBox.SelectionStart;
            MacrosTab.MacroCodeBox.Text = MacrosTab.MacroCodeBox.Text.Insert(at, insert);
            MacrosTab.MacroCodeBox.SelectionStart = at + insert.Length;
            MacrosTab.MacroCodeBox.Focus(FocusState.Programmatic);
        }

        private void RenderPreviewFrame()
        {
            try
            {
                if (!Hid.IsConnected)
                {
                    PreviewEssential75.SetState(Microsoft.UI.Colors.Black, 0, lit: false);
                    return;
                }

                var definition = ViaDefinitionStore.GetForDevice(Hid.VendorId, Hid.ProductId);
                var key = definition.Effects.FirstOrDefault(e => e.Id == State.ExternalEffect)?.Key ?? "solid_color";
                var brightness = Math.Clamp(State.ExternalBrightness / 255.0, 0, 1);
                var speedFactor = Math.Max(0.25, State.ExternalSpeed / 128.0);
                var t = _previewClock.Elapsed.TotalSeconds;

                double level = 1.0;
                var hueShift = 0.0;
                if (key == "none")
                {
                    level = 0;
                }
                else if (key == "breathing")
                {
                    level = 0.35 + 0.65 * (0.5 + 0.5 * Math.Sin(t * 2.5 * speedFactor));
                }
                else if (key.StartsWith("hue_"))
                {
                    hueShift = t * 45 * speedFactor;
                    level = 0.65 + 0.35 * (0.5 + 0.5 * Math.Sin(t * 2.0 * speedFactor));
                }
                else if (key.StartsWith("cycle_") || key.StartsWith("rainbow_") || key.StartsWith("band_"))
                {
                    hueShift = t * 55 * speedFactor;
                }
                else if (key.Contains("raindrops") || key.Contains("splash") || key.Contains("reactive") ||
                         key.Contains("pixel") || key.StartsWith("starlight") || key is "digital_rain" or "riverflow")
                {
                    if (t >= _nextFlash)
                    {
                        _nextFlash = t + 0.12 + Random.Shared.NextDouble() * 0.4;
                        _flashLevel = 1.0;
                        _flashHue = (State.ExternalHue + Random.Shared.Next(90) - 45 + 255) % 255;
                        _flashDecay = 3.0 + 3.0 * speedFactor;
                    }

                    _flashLevel = Math.Max(0, _flashLevel - _flashDecay * 0.033);
                    level = 0.15 + 0.85 * _flashLevel;
                    hueShift = _flashHue - State.ExternalHue;
                }

                var hue = ((State.ExternalHue + (int)Math.Round(hueShift)) % 255 + 255) % 255;
                var colour = ViaSyncService.HsvToRgb(hue, State.ExternalSat, 255);
                var lit = key != "none" && brightness > 0;
                var percent = (int)Math.Round((lit ? 0.25 + 0.75 * brightness : 0) * 100);
                var glow = Windows.UI.Color.FromArgb(255,
                    (byte)Math.Round(colour.R * level * brightness),
                    (byte)Math.Round(colour.G * level * brightness),
                    (byte)Math.Round(colour.B * level * brightness));

                PreviewEssential75.SetState(glow, percent, lit);
                if (_selectedKey >= 0)
                {
                    PreviewEssential75.SetSelectedKey(_selectedKey);
                }
            }
            catch
            {
                // The preview must never take the page down.
            }
        }

        /// <summary>
        /// The preview footer hex/swatch (VIA KB mockups keep it inside the preview
        /// card). The keyboard itself stays flat/dark — no per-key animation.
        /// </summary>
        private void RenderGlowIndicator()
        {
            try
            {
                var lit = Hid.IsConnected && State.ExternalEffect != 0 && State.ExternalBrightness > 0;
                if (!lit)
                {
                    GlowHexText.Text = "";
                    GlowSwatch.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
                    return;
                }

                var colour = ViaSyncService.HsvToRgb(State.ExternalHue, State.ExternalSat, 255);
                var glow = Windows.UI.Color.FromArgb(255,
                    (byte)Math.Round(colour.R * (State.ExternalBrightness / 255.0)),
                    (byte)Math.Round(colour.G * (State.ExternalBrightness / 255.0)),
                    (byte)Math.Round(colour.B * (State.ExternalBrightness / 255.0)));
                GlowHexText.Text = "#" + StateStore.ToHex(glow);
                GlowSwatch.Background = new SolidColorBrush(glow);
            }
            catch
            {
                // The preview must never take the page down.
            }
        }
    }

    /// <summary>
    /// Global low-level keyboard recorder for the Macros tab (VIA-style macro
    /// recording captures system-wide keys while Start is active).
    /// </summary>
    public sealed class MacroRecorder
    {
        public event Action<string>? EventCaptured;
        public bool Recording { get; private set; }

        private nint _hook;
        private nint _hookDelegate;
        private readonly LowLevelProc _proc;

        public MacroRecorder()
        {
            _proc = HookProc;
        }

        private delegate nint LowLevelProc(int code, nint wParam, nint lParam);

        public void Start()
        {
            if (Recording) { return; }
            Recording = true;
            _hookDelegate = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_proc);
            _hook = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, _hookDelegate, 0, 0);
            if (_hook == 0)
            {
                Recording = false;
            }
        }

        public void Stop()
        {
            if (_hook != 0) { UnhookWindowsHookEx(_hook); }
            _hook = 0;
            Recording = false;
        }

        private nint HookProc(int code, nint wParam, nint lParam)
        {
            if (code >= 0 && Recording)
            {
                var kb = System.Runtime.InteropServices.Marshal.PtrToStructure<KbdllHookStruct>(lParam);
                var down = wParam == 0x0100 || wParam == 0x0104;
                var up = wParam == 0x0101 || wParam == 0x0105;
                var hid = VkToHid((int)kb.vkCode);
                if (hid is { } h && down)
                {
                    EventCaptured?.Invoke("\u2302 " + HidName(h));
                }
                else if (hid is { } h2 && up)
                {
                    EventCaptured?.Invoke("\u2713 " + HidName(h2));
                }
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        /// <summary>US-layout VK to HID usage for the common keys (macro recording).</summary>
        private static int? VkToHid(int vk)
        {
            if (vk is >= 0x41 and <= 0x5A) { return 0x04 + vk - 0x41; }
            if (vk is >= 0x30 and <= 0x39) { return vk == 0x30 ? 0x27 : 0x1E + vk - 0x31; }
            return vk switch
            {
                0x20 => 0x2C, 0x0D => 0x28, 0x1B => 0x29, 0x08 => 0x2A, 0x09 => 0x2B,
                0xA0 or 0xA1 => 0xE1, 0xA2 or 0xA3 => 0xE0, 0x12 => 0xE2,
                0x5B => 0xE3, 0x5C => 0xE7, 0x14 => 0x39,
                0x21 => 0x4B, 0x22 => 0x4E, 0x23 => 0x4D, 0x24 => 0x4A,
                0x25 => 0x50, 0x26 => 0x52, 0x27 => 0x4F, 0x28 => 0x51,
                0x2D => 0x49, 0x2E => 0x4C,
                0x70 => 0x3A, 0x71 => 0x3B, 0x72 => 0x3C, 0x73 => 0x3D, 0x74 => 0x3E,
                0x75 => 0x3F, 0x76 => 0x40, 0x77 => 0x41, 0x78 => 0x42, 0x79 => 0x43,
                0x7A => 0x44, 0x7B => 0x45,
                _ => null,
            };
        }

        private static string HidName(int hid)
        {
            if (hid is >= 0x04 and <= 0x1D) { return ((char)('a' + hid - 0x04)).ToString(); }
            if (hid is >= 0x1E and <= 0x26) { return (hid - 0x1D).ToString(); }
            if (hid == 0x27) { return "0"; }
            if (hid is >= 0x3A and <= 0x45) { return "F" + (hid - 0x39); }
            return hid switch
            {
                0x28 => "Enter", 0x29 => "Esc", 0x2A => "Backspace", 0x2B => "Tab",
                0x2C => "Space", 0x39 => "Caps", 0x4B => "PgUp", 0x4C => "Del",
                0x4D => "End", 0x4E => "PgDn", 0x4F => "\u2192", 0x50 => "\u2190",
                0x51 => "\u2193", 0x52 => "\u2191",
                0xE0 => "Ctrl", 0xE1 => "Shift", 0xE2 => "Alt", 0xE3 => "Win",
                0xE4 => "RCtrl", 0xE5 => "RShift", 0xE6 => "RAlt", 0xE7 => "RWin",
                _ => "0x" + hid.ToString("X2"),
            };
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct KbdllHookStruct
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public nint extraInfo;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern nint SetWindowsHookEx(int idHook, nint lpfn, nint hMod, uint dwThreadId);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(nint hhk);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    }
}

/// <summary>DispatcherQueueTimer.Debounce equivalent (single pending callback).</summary>
file static class TimerExtensions
{
    public static void Debounce(this DispatcherQueueTimer timer, TimeSpan due, Action callback)
    {
        timer.Stop();
        timer.Interval = due;
        timer.IsRepeating = false;
        timer.Tick -= OnTick;
        timer.Tick += OnTick;
        timer.Start();

        void OnTick(DispatcherQueueTimer? sender, object? args)
        {
            timer.Tick -= OnTick;
            callback();
        }
    }
}
