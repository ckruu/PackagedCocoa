using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ClevoKbGui.Controls;
using ClevoKbGui.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace ClevoKbGui;

/// <summary>
/// Flexikey page (CC40 Flexikey port). Wave 2 wires the shell to the real
/// engine: <see cref="FlexikeyService"/> loads PackagedCocoa's own store
/// (%LOCALAPPDATA%\ClevoKb\flexikey.xml in CC40's XML schema), applies the
/// active profile through kb.dll/HKFltrLib, mirrors the DCHU enable bits
/// (1,8)/(1,9) with Fn+Backspace, records mouse macros with WH_MOUSE_LL and
/// reads per-key statistics from the filter log.
/// </summary>
public sealed partial class FlexikeyPage : Page
{
    private sealed class TargetKeyOption
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
    }

    private sealed class SendKeyOption
    {
        public int ScanCode { get; init; }
        public string Label { get; init; } = "";
    }

    private sealed class MouseMacroOption
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
    }

    private const string KeyPressMacroId = "__key";

    private readonly FlexikeyService _service = FlexikeyService.Instance;
    private readonly Dictionary<string, FlexikeyKeyInfo> _keyById = new();
    private readonly List<TargetKeyOption> _targetOptions = new();
    private readonly List<SendKeyOption> _sendKeyOptions = new();
    private readonly List<MouseMacroOption> _mouseMacroOptions = new();
    private readonly DispatcherQueueTimer? _statsTimer;
    private MainWindow? _shell;
    private bool _loaded;
    private bool _suppress;
    private bool _statsViewActive;
    private string _currentView = "keyboard";

    // Keyboard editor draft
    private string? _selectedKeyId;
    private FlexikeyActionType _draftType = FlexikeyActionType.ExpressKey;
    private FlexikeyActionType _lastActionType = FlexikeyActionType.ExpressKey;
    private string? _draftTargetId;
    private string _draftText = "";
    private bool _draftDelayEnabled;
    private int _draftDelayMs = 50;
    private int _draftSendKey;

    // Mouse button editor draft
    private int _selectedMouseButton = FlexikeyMouse.Left;
    private FlexikeyActionType _mouseDraftType = FlexikeyActionType.ExpressKey;
    private FlexikeyActionType _mouseLastType = FlexikeyActionType.ExpressKey;
    private string _mouseDraftMacroId = KeyPressMacroId;
    private string? _mouseDraftTargetId;
    private string _mouseDraftText = "";
    private int _mouseDraftSendKey;
    private string _mouseDraftAppPath = "";

    public FlexikeyPage()
    {
        InitializeComponent();
        foreach (var key in FlexikeyKeyCatalog.BuiltIn)
        {
            _keyById[key.Id] = key;
            _targetOptions.Add(new TargetKeyOption { Id = key.Id, Label = key.Name });
        }
        _sendKeyOptions.AddRange(new[]
        {
            new SendKeyOption { ScanCode = 0, Label = "None" },
            new SendKeyOption { ScanCode = 28, Label = "Enter" },
            new SendKeyOption { ScanCode = 15, Label = "Tab" },
            new SendKeyOption { ScanCode = 57, Label = "Space" },
            new SendKeyOption { ScanCode = 14, Label = "Backspace" },
            new SendKeyOption { ScanCode = 1, Label = "Esc" },
        });
        TargetKeyCombo.ItemsSource = _targetOptions;
        MouseTargetKeyCombo.ItemsSource = _targetOptions;
        SendKeyCombo.ItemsSource = _sendKeyOptions;
        MouseSendKeyCombo.ItemsSource = _sendKeyOptions;
        Keyboard.OverflowChanged += overflow =>
            KeyboardScrollHint.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;

        _service.StateChanged += OnServiceStateChanged;
        _service.StatisticsChanged += OnServiceStatisticsChanged;
        _service.Error += OnServiceError;

        var dispatcher = DispatcherQueue.GetForCurrentThread();
        if (dispatcher is not null)
        {
            _statsTimer = dispatcher.CreateTimer();
            _statsTimer.Interval = TimeSpan.FromSeconds(1);
            _statsTimer.IsRepeating = true;
            _statsTimer.Tick += (_, _) => _service.RefreshStatistics();
        }

        Loaded += (_, _) => EnsureLoaded();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;
        EnsureLoaded();
        SyncToggle();
        RenderAll();
        if (_currentView == "statistics")
        {
            StartStatisticsView();
        }
        App.Log($"flexikey: navigated (enabled={_service.State.Enabled}, profile='{ActiveProfile?.Name}', profiles={_service.State.Profiles.Count}, macros={_service.State.MouseMacros.Count})");
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_statsViewActive)
        {
            StopStatisticsView();
        }
        if (_service.IsRecordingMouseMacro)
        {
            var macro = _service.StopMouseMacroRecording();
            UpdateRecordButton();
            if (macro is not null)
            {
                App.Log($"flexikey: recording auto-stopped on navigation '{macro.Name}'");
            }
        }
    }

    private FlexikeyProfile? ActiveProfile => _service.State.ActiveProfile;

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        _service.Initialize();
        _suppress = true;
        EnableToggle.IsOn = _service.State.Enabled;
        _suppress = false;
        RenderAll();
        ShowView("keyboard");
        if (!string.IsNullOrEmpty(_service.LastError))
        {
            ShowNotice("Flexikey", _service.LastError, InfoBarSeverity.Warning);
        }
    }

    private void Dispatch(Action action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() => action());
        }
    }

    private void OnServiceStateChanged() => Dispatch(() =>
    {
        if (!_loaded)
        {
            return;
        }
        SyncToggle();
        RenderAll();
    });

    private void OnServiceStatisticsChanged() => Dispatch(() =>
    {
        if (_loaded)
        {
            RenderStatistics();
        }
    });

    private void OnServiceError(string title, string message) => Dispatch(() =>
    {
        if (_loaded)
        {
            ShowNotice(title, message, InfoBarSeverity.Error);
        }
    });

    private void SyncToggle()
    {
        _suppress = true;
        EnableToggle.IsOn = _service.State.Enabled;
        _suppress = false;
    }

    private void RenderAll()
    {
        RenderProfiles();
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
        RenderStatistics();
        RenderMouseButtons();
        LoadMouseEditor();
        RenderMouseMacros();
        UpdateRecordButton();
    }

    // ---------------------------------------------------------------- enable

    private async void EnableToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        var enabled = EnableToggle.IsOn;
        App.Log($"flexikey: enable toggle -> {enabled}");
        var report = await _service.SetEnabledAsync(enabled);
        SyncToggle();
        RenderAll();
        if (report is not null && !report.Success)
        {
            ShowNotice("Flexikey driver error", string.Join("; ", report.Errors), InfoBarSeverity.Error);
        }
        else
        {
            App.Log($"flexikey: toggle applied (enabled={_service.State.Enabled}, kb={_service.State.KeyboardEnabled}, mouse={_service.State.MouseEnabled})");
        }
    }

    // ---------------------------------------------------------------- views

    private void ViewSelector_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (KeyboardMacroView is null || sender.SelectedItem is not SelectorBarItem item)
        {
            return;
        }
        var index = sender.Items.IndexOf(item);
        ShowView(index switch
        {
            1 => "statistics",
            2 => "mouse",
            _ => "keyboard",
        });
    }

    private void ShowView(string view)
    {
        _currentView = view;
        KeyboardMacroView.Visibility = view == "keyboard" ? Visibility.Visible : Visibility.Collapsed;
        StatisticsView.Visibility = view == "statistics" ? Visibility.Visible : Visibility.Collapsed;
        MouseMacroView.Visibility = view == "mouse" ? Visibility.Visible : Visibility.Collapsed;
        if (view == "statistics")
        {
            StartStatisticsView();
        }
        else
        {
            StopStatisticsView();
        }
        // Switching views behaves like a tab change: start the new view at the top.
        if (Content is Controls.PageShell shell)
        {
            shell.ScrollToTop();
        }
    }

    private void StartStatisticsView()
    {
        _service.StartStatistics();
        _statsViewActive = true;
        _statsTimer?.Start();
        _service.RefreshStatistics();
    }

    private void StopStatisticsView()
    {
        if (!_statsViewActive)
        {
            return;
        }
        _statsViewActive = false;
        _statsTimer?.Stop();
        _service.StopStatistics();
    }

    // ---------------------------------------------------------------- profiles

    private void RenderProfiles()
    {
        ProfilePillHost.Children.Clear();
        var pillStyle = (Style)Application.Current.Resources["HomeSegmentToggleStyle"];
        foreach (var profile in _service.State.Profiles)
        {
            var id = profile.Id;
            var pill = new ToggleButton
            {
                Style = pillStyle,
                Padding = new Thickness(16, 0, 16, 0),
                MinWidth = 88,
                IsChecked = profile.Id == ActiveProfile?.Id,
                Content = new TextBlock
                {
                    Text = profile.Name,
                    FontSize = 14,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                },
            };
            ToolTipService.SetToolTip(pill, profile.Name);
            AutomationProperties.SetName(pill, profile.Name);
            pill.Click += (_, _) => SelectProfile(id);
            ProfilePillHost.Children.Add(pill);
        }
        DeleteProfileButton.IsEnabled = _service.State.Profiles.Count > 1;
        RenameProfileButton.IsEnabled = ActiveProfile is not null;
        AddProfileButton.IsEnabled = _service.State.Profiles.Count < FlexikeyXml.MaxProfiles;
    }

    private void SelectProfile(string profileId)
    {
        if (ActiveProfile?.Id == profileId)
        {
            // Re-click on the active pill: ToggleButton unchecked itself; re-render restores it.
            RenderProfiles();
            return;
        }
        _service.SelectProfile(profileId);
        App.Log($"flexikey: select profile '{ActiveProfile?.Name}'");
    }

    private static string NextProfileName(FlexikeyState state)
    {
        for (var i = 0; i < FlexikeyXml.MaxProfiles; i++)
        {
            var candidate = "Profile" + i;
            if (state.Profiles.All(p => p.Name != candidate))
            {
                return candidate;
            }
        }
        return "Profile" + state.Profiles.Count;
    }

    private async void AddProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_service.State.Profiles.Count >= FlexikeyXml.MaxProfiles)
        {
            ShowNotice("Profile", FlexikeyXml.MaxProfilesMessage, InfoBarSeverity.Warning);
            return;
        }
        var name = await PromptProfileNameAsync("New profile", "Create", NextProfileName(_service.State));
        if (name is null)
        {
            return;
        }
        var profile = _service.AddProfile(name);
        if (profile is not null)
        {
            App.Log($"flexikey: add profile '{profile.Name}'");
        }
    }

    private async void RenameProfile_Click(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile;
        if (profile is null)
        {
            return;
        }
        var name = await PromptProfileNameAsync("Rename profile", "Rename", profile.Name);
        if (name is null)
        {
            return;
        }
        _service.RenameProfile(profile.Id, name);
        App.Log($"flexikey: rename profile -> '{name}'");
    }

    private async void DeleteProfile_Click(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile;
        if (profile is null || _service.State.Profiles.Count <= 1)
        {
            return;
        }
        if (!await ConfirmAsync("Delete profile", $"Delete \u201C{profile.Name}\u201D and its key assignments?", "Delete"))
        {
            return;
        }
        _service.RemoveProfile(profile.Id);
        App.Log($"flexikey: delete profile '{profile.Name}'");
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
            var file = FileDialogService.OpenFile(hwnd, "Import Flexikey profiles", FileDialogService.XmlProfileFilter);
            if (file is null)
            {
                return;
            }
            var error = _service.ImportProfilesXml(file);
            if (error.Length > 0)
            {
                ShowNotice("Import failed", error, InfoBarSeverity.Error);
            }
            else
            {
                ShowNotice("Profiles imported", $"Imported {_service.State.Profiles.Count} profile(s) from {System.IO.Path.GetFileName(file)}.", InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            App.Log("flexikey: import FAILED: " + ex.Message);
            ShowNotice("Import failed", ex.Message, InfoBarSeverity.Error);
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
            var file = FileDialogService.SaveFile(hwnd, "flexikey-profiles.xml", "Export Flexikey profiles", "xml", FileDialogService.XmlProfileFilter);
            if (file is null)
            {
                return;
            }
            var error = _service.ExportProfilesXml(file);
            if (error.Length > 0)
            {
                ShowNotice("Export failed", error, InfoBarSeverity.Error);
            }
            else
            {
                ShowNotice("Profiles exported", $"Exported {_service.State.Profiles.Count} profile(s) to {System.IO.Path.GetFileName(file)}.", InfoBarSeverity.Success);
            }
        }
        catch (Exception ex)
        {
            App.Log("flexikey: export FAILED: " + ex.Message);
            ShowNotice("Export failed", ex.Message, InfoBarSeverity.Error);
        }
    }

    private void NoticeBar_CloseButtonClick(InfoBar sender, object args)
    {
        NoticeBar.IsOpen = false;
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string title, string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.Severity = severity;
        NoticeBar.IsOpen = true;
        NoticeBar.Visibility = Visibility.Visible;
    }

    private async Task<string?> PromptProfileNameAsync(string title, string confirm, string initial)
    {
        if (XamlRoot is null)
        {
            return null;
        }
        var box = new TextBox
        {
            Text = initial,
            PlaceholderText = "Profile name",
            MaxLength = 24,
        };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            box.SelectAll();
        };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = confirm,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return null;
        }
        var name = box.Text.Trim();
        return name.Length == 0 ? null : name;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string confirm)
    {
        if (XamlRoot is null)
        {
            return false;
        }
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = confirm,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---------------------------------------------------------------- keyboard

    private void Keyboard_KeyClicked(FlexikeyKeyInfo info)
    {
        _selectedKeyId = info.Id;
        App.Log($"flexikey: select key {info.Name}");
        LoadEditorForSelectedKey();
    }

    private void RenderKeyboardAssigned()
    {
        var ids = ActiveProfile?.KeyboardAssignments.Select(a => a.KeyId) ?? Enumerable.Empty<string>();
        Keyboard.SetAssignedKeys(ids);
    }

    // ---------------------------------------------------------------- editor

    private FlexikeyKeyInfo? FindKey(string? keyId) =>
        keyId is not null && _keyById.TryGetValue(keyId, out var info) ? info : null;

    private void LoadEditorForSelectedKey()
    {
        if (FindKey(_selectedKeyId) is not { } info)
        {
            EditorEmptyState.Visibility = Visibility.Visible;
            EditorPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var existing = ActiveProfile?.FindKeyboard(info.Id);
        _draftType = existing?.ActionType ?? _lastActionType;
        if (_draftType == FlexikeyActionType.None || _draftType == FlexikeyActionType.LaunchApp)
        {
            _draftType = _lastActionType == FlexikeyActionType.LaunchApp ? FlexikeyActionType.ExpressKey : _lastActionType;
            if (_draftType == FlexikeyActionType.None || _draftType == FlexikeyActionType.LaunchApp)
            {
                _draftType = FlexikeyActionType.ExpressKey;
            }
        }
        _draftTargetId = existing?.ActionType == FlexikeyActionType.ExpressKey ? existing.TargetKeyId : null;
        if (string.IsNullOrEmpty(_draftTargetId))
        {
            _draftTargetId = null;
        }
        _draftText = existing?.ActionType == FlexikeyActionType.ExpressText ? existing.Text : "";
        _draftDelayEnabled = existing?.ActionType == FlexikeyActionType.ExpressKey && existing.IsKeypressDelay;
        _draftDelayMs = existing?.ActionType == FlexikeyActionType.ExpressKey && existing.MacroKey.Count > 1
            ? Math.Clamp(existing.MacroKey[1].DelayMs, 1, 2000)
            : 50;
        _draftSendKey = existing?.ActionType == FlexikeyActionType.ExpressText ? SendKeyScanFromSteps(existing.SendKey) : 0;

        _suppress = true;
        SelectedKeyCap.Text = info.Legend;
        SelectedKeyTitle.Text = "Key " + info.Name;
        ExpressTextBox.Text = _draftText;
        TargetKeyCombo.SelectedItem = _draftTargetId is null
            ? null
            : _targetOptions.FirstOrDefault(o => o.Id == _draftTargetId);
        KeyDelayCheck.IsChecked = _draftDelayEnabled;
        KeyDelayBox.IsEnabled = _draftDelayEnabled;
        KeyDelayBox.Text = _draftDelayMs.ToString();
        SendKeyCombo.SelectedItem = _sendKeyOptions.FirstOrDefault(o => o.ScanCode == _draftSendKey) ?? _sendKeyOptions[0];
        _suppress = false;

        EditorEmptyState.Visibility = Visibility.Collapsed;
        EditorPanel.Visibility = Visibility.Visible;
        UpdateEditorState();
    }

    private int SendKeyScanFromSteps(List<FlexikeyMacroStep> steps)
    {
        var make = steps.FirstOrDefault(s => s.MakeBreak == FlexikeyMakeBreak.KeyMake);
        if (make is null)
        {
            return 0;
        }
        return _sendKeyOptions.Any(o => o.ScanCode == make.ScanCode) ? make.ScanCode : 0;
    }

    private bool DraftHasContent => _draftType switch
    {
        FlexikeyActionType.ExpressKey => !string.IsNullOrEmpty(_draftTargetId),
        FlexikeyActionType.ExpressText => !string.IsNullOrWhiteSpace(_draftText),
        FlexikeyActionType.Disable => true,
        _ => false,
    };

    private bool DraftIsDirty(FlexikeyAssignment? existing)
    {
        if (existing is null)
        {
            return DraftHasContent || _draftType != _lastActionType;
        }
        if (existing.ActionType != _draftType)
        {
            return true;
        }
        return _draftType switch
        {
            FlexikeyActionType.ExpressKey => existing.TargetKeyId != (_draftTargetId ?? "")
                || existing.IsKeypressDelay != _draftDelayEnabled
                || (_draftDelayEnabled && existing.MacroKey.Count > 1 && existing.MacroKey[1].DelayMs != Math.Clamp(_draftDelayMs, 1, 2000)),
            FlexikeyActionType.ExpressText => existing.Text != _draftText || SendKeyScanFromSteps(existing.SendKey) != _draftSendKey,
            _ => false,
        };
    }

    private void UpdateEditorState()
    {
        var existing = _selectedKeyId is null ? null : ActiveProfile?.FindKeyboard(_selectedKeyId);
        var type = _draftType;

        _suppress = true;
        ActionExpressKey.IsChecked = type == FlexikeyActionType.ExpressKey;
        ActionExpressText.IsChecked = type == FlexikeyActionType.ExpressText;
        ActionDisable.IsChecked = type == FlexikeyActionType.Disable;
        _suppress = false;

        ExpressKeyPanel.Visibility = type == FlexikeyActionType.ExpressKey ? Visibility.Visible : Visibility.Collapsed;
        ExpressTextPanel.Visibility = type == FlexikeyActionType.ExpressText ? Visibility.Visible : Visibility.Collapsed;
        DisablePanel.Visibility = type == FlexikeyActionType.Disable ? Visibility.Visible : Visibility.Collapsed;

        SelectedKeyStatus.Text = existing is null
            ? "Not assigned"
            : "Assigned \u00B7 " + DescribeStatus(existing);
        RemoveAssignmentButton.IsEnabled = existing is not null;

        var dirty = DraftIsDirty(existing);
        ApplyButton.IsEnabled = DraftHasContent && dirty;
        RevertButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        RevertButton.IsEnabled = dirty;
    }

    private string DescribeStatus(FlexikeyAssignment assignment) => assignment.ActionType switch
    {
        FlexikeyActionType.ExpressKey => "Express Key \u2192 " + DescribeExpressKeyTarget(assignment),
        FlexikeyActionType.ExpressText => "Express Text",
        FlexikeyActionType.Disable => "Disable",
        FlexikeyActionType.LaunchApp => "Launch App",
        _ => "Unassigned",
    };

    private string DescribeExpressKeyTarget(FlexikeyAssignment assignment)
    {
        if (!string.IsNullOrEmpty(assignment.RecordedMacroId))
        {
            var name = !string.IsNullOrEmpty(assignment.RecordedMacroName)
                ? assignment.RecordedMacroName
                : _service.GetRecordedMacroName(assignment.RecordedMacroId);
            return name.Length > 0 ? name : "recorded macro";
        }
        return string.IsNullOrEmpty(assignment.TargetKeyLabel) ? "\u2014" : assignment.TargetKeyLabel;
    }

    private void ActionType_Click(object sender, RoutedEventArgs e)
    {
        if (_suppress || sender is not ToggleButton { Tag: string tag })
        {
            return;
        }
        if (!Enum.TryParse<FlexikeyActionType>(tag, out var type))
        {
            return;
        }
        _draftType = type;
        UpdateEditorState();
    }

    private void TargetKeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _draftTargetId = (TargetKeyCombo.SelectedItem as TargetKeyOption)?.Id;
        UpdateEditorState();
    }

    private void ExpressTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _draftText = ExpressTextBox.Text ?? "";
        UpdateEditorState();
    }

    private void KeyDelay_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _draftDelayEnabled = KeyDelayCheck.IsChecked == true;
        KeyDelayBox.IsEnabled = _draftDelayEnabled;
        if (_draftDelayEnabled && int.TryParse(KeyDelayBox.Text, out var ms))
        {
            _draftDelayMs = Math.Clamp(ms, 1, 2000);
        }
        UpdateEditorState();
    }

    private void KeyDelayBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        if (int.TryParse(KeyDelayBox.Text, out var ms))
        {
            _draftDelayMs = Math.Clamp(ms, 1, 2000);
        }
        UpdateEditorState();
    }

    private void SendKeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _draftSendKey = (SendKeyCombo.SelectedItem as SendKeyOption)?.ScanCode ?? 0;
        UpdateEditorState();
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (FindKey(_selectedKeyId) is not { } info || ActiveProfile is not { } profile || !DraftHasContent)
        {
            return;
        }
        var existing = profile.FindKeyboard(info.Id);
        var assignment = existing?.Clone() ?? new FlexikeyAssignment();
        assignment.KeyId = info.Id;
        assignment.KeyLabel = info.Name;
        assignment.KeyDisplay = info.Legend;
        assignment.Tip = info.Name;
        assignment.CheckBoxName = "CB_keyCode_" + info.ScanCode;
        assignment.Device = FlexikeyDeviceType.Keyboard;
        assignment.KeyCode = info.ScanCode;
        assignment.ActionType = _draftType;
        assignment.MacroKey.Clear();
        assignment.StartKey.Clear();
        assignment.SendKey.Clear();
        assignment.RecordedMacroId = "";
        assignment.RecordedMacroName = "";
        assignment.TargetKeyId = "";
        assignment.TargetKeyLabel = "";
        assignment.Text = "";
        assignment.AppPath = "";
        assignment.IsKeypressDelay = false;

        switch (_draftType)
        {
            case FlexikeyActionType.ExpressKey:
            {
                var target = FindKey(_draftTargetId);
                if (target is null)
                {
                    return;
                }
                var delay = _draftDelayEnabled ? Math.Clamp(_draftDelayMs, 1, 2000) : 0;
                assignment.TargetKeyId = target.Id;
                assignment.TargetKeyLabel = target.Name;
                assignment.IsKeypressDelay = _draftDelayEnabled;
                assignment.MacroKey.Add(new FlexikeyMacroStep
                {
                    ScanCode = target.ScanCode,
                    MakeBreak = FlexikeyMakeBreak.KeyMake,
                    DelayMs = 0,
                    KeyDisplay = target.Name,
                });
                assignment.MacroKey.Add(new FlexikeyMacroStep
                {
                    ScanCode = target.ScanCode,
                    MakeBreak = FlexikeyMakeBreak.KeyBreak,
                    DelayMs = delay,
                    KeyDisplay = target.Name,
                });
                break;
            }

            case FlexikeyActionType.ExpressText:
            {
                assignment.Text = _draftText.Trim();
                AppendSendKeySteps(assignment.SendKey, _draftSendKey);
                break;
            }
        }

        _service.SaveAssignment(profile.Id, assignment);
        _lastActionType = _draftType;
        App.Log($"flexikey: apply key={info.Name} type={assignment.ActionType} target={assignment.TargetKeyLabel} delay={assignment.IsKeypressDelay}/{_draftDelayMs} profile='{profile.Name}'");
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
    }

    private void AppendSendKeySteps(List<FlexikeyMacroStep> steps, int scanCode)
    {
        if (scanCode == 0)
        {
            return;
        }
        var label = _sendKeyOptions.FirstOrDefault(o => o.ScanCode == scanCode)?.Label ?? FlexikeyKeyCatalog.LabelForScanCode(scanCode);
        steps.Add(new FlexikeyMacroStep { ScanCode = scanCode, MakeBreak = FlexikeyMakeBreak.KeyMake, DelayMs = 0, KeyDisplay = label });
        steps.Add(new FlexikeyMacroStep { ScanCode = scanCode, MakeBreak = FlexikeyMakeBreak.KeyBreak, DelayMs = 0, KeyDisplay = label });
    }

    private void Revert_Click(object sender, RoutedEventArgs e)
    {
        LoadEditorForSelectedKey();
    }

    private void RemoveAssignment_Click(object sender, RoutedEventArgs e)
    {
        RemoveAssignment(_selectedKeyId);
    }

    private void RemoveAssignment(string? keyId)
    {
        if (keyId is null || ActiveProfile is not { } profile || FindKey(keyId) is not { } info)
        {
            return;
        }
        if (!_service.RemoveAssignment(profile.Id, keyId))
        {
            return;
        }
        App.Log($"flexikey: remove assignment key={info.Name} profile='{profile.Name}'");
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
    }

    // ---------------------------------------------------------------- assigned list

    private void RenderAssignedList()
    {
        AssignedListHost.Children.Clear();
        var items = (ActiveProfile?.KeyboardAssignments ?? Enumerable.Empty<FlexikeyAssignment>())
            .OrderBy(a => KeyOrder(a.KeyId))
            .ToList();

        AssignedCountText.Text = items.Count == 1 ? "1 key" : $"{items.Count} keys";
        AssignedEmptyState.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AssignedListHost.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var dividerStyle = (Style)Application.Current.Resources["FlexiRowDividerStyle"];
        var keyCapStyle = (Style)Application.Current.Resources["KeyCap"];
        var captionStyle = (Style)Application.Current.Resources["FlexiCaptionTextStyle"];
        var ghostStyle = (Style)Application.Current.Resources["GhostIconButton"];
        var iconStyle = (Style)Application.Current.Resources["InlineIcon"];

        for (var i = 0; i < items.Count; i++)
        {
            var assignment = items[i];
            if (i > 0)
            {
                AssignedListHost.Children.Add(new Border { Style = dividerStyle });
            }

            var row = new Grid
            {
                Padding = new Thickness(16, 10, 16, 10),
                ColumnSpacing = 12,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            var chip = new Border
            {
                Style = keyCapStyle,
                Height = 26,
                MinWidth = 44,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = assignment.KeyLabel,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 88,
                },
            };
            Grid.SetColumn(chip, 0);
            row.Children.Add(chip);

            var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = assignment.ValueLabel,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = assignment.TypeLabel,
                Style = captionStyle,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var edit = new Button
            {
                Style = ghostStyle,
                Tag = assignment.KeyId,
                Content = new FontIcon { Glyph = "\uE70F", Style = iconStyle },
            };
            ToolTipService.SetToolTip(edit, "Edit assignment");
            AutomationProperties.SetName(edit, "Edit assignment for " + assignment.KeyLabel);
            edit.Click += AssignedEdit_Click;
            var delete = new Button
            {
                Style = ghostStyle,
                Tag = assignment.KeyId,
                Content = new FontIcon { Glyph = "\uE74D", Style = iconStyle },
            };
            ToolTipService.SetToolTip(delete, "Delete assignment");
            AutomationProperties.SetName(delete, "Delete assignment for " + assignment.KeyLabel);
            delete.Click += AssignedDelete_Click;
            actions.Children.Add(edit);
            actions.Children.Add(delete);
            Grid.SetColumn(actions, 2);
            row.Children.Add(actions);

            AssignedListHost.Children.Add(row);
        }
    }

    private static int KeyOrder(string keyId)
    {
        if (keyId.Length > 1 && keyId[0] == 'k' && int.TryParse(keyId.AsSpan(1), out var index))
        {
            return index;
        }
        return int.MaxValue;
    }

    private void AssignedEdit_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string keyId })
        {
            return;
        }
        _selectedKeyId = keyId;
        Keyboard.SetSelectedKey(keyId);
        LoadEditorForSelectedKey();
        try
        {
            EditorPanel.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.4 });
        }
        catch
        {
            // Scrolling the editor into view is a convenience only.
        }
    }

    private void AssignedDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string keyId })
        {
            RemoveAssignment(keyId);
        }
    }

    // ---------------------------------------------------------------- statistics

    private void RenderStatistics()
    {
        var stats = _service.State.KeyStats
            .Where(s => s.PressCount > 0)
            .OrderByDescending(s => s.PressCount)
            .ThenBy(s => s.KeyLabel)
            .ToList();
        var total = stats.Sum(s => s.PressCount);
        var max = stats.Count > 0 ? stats[0].PressCount : 0;

        StatTotalText.Text = total.ToString("N0");
        StatTrackedText.Text = stats.Count.ToString();
        StatTopKeyText.Text = stats.Count > 0 ? stats[0].KeyLabel : "\u2014";
        ResetStatisticsButton.IsEnabled = total > 0 || _statsViewActive;

        StatsEmptyState.Visibility = stats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatsListHost.Visibility = stats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatsListHost.Children.Clear();

        var dividerStyle = (Style)Application.Current.Resources["FlexiRowDividerStyle"];
        var keyCapStyle = (Style)Application.Current.Resources["KeyCap"];
        var captionStyle = (Style)Application.Current.Resources["FlexiCaptionTextStyle"];

        for (var i = 0; i < stats.Count; i++)
        {
            var stat = stats[i];
            if (i > 0)
            {
                StatsListHost.Children.Add(new Border { Style = dividerStyle });
            }

            var row = new Grid
            {
                Padding = new Thickness(16, 10, 16, 10),
                ColumnSpacing = 12,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            ToolTipService.SetToolTip(row, $"{stat.PressCount} presses \u00B7 heat level {stat.HeatLevel}/5");

            var chip = new Border
            {
                Style = keyCapStyle,
                Height = 26,
                MinWidth = 44,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = stat.KeyLabel,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 80,
                },
            };
            Grid.SetColumn(chip, 0);
            row.Children.Add(chip);

            var bar = new MetricBar
            {
                Value = max > 0 ? stat.PressCount * 100.0 / max : 0,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);

            var countPanel = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            countPanel.Children.Add(new TextBlock
            {
                Text = stat.PressCount.ToString("N0"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            countPanel.Children.Add(new TextBlock
            {
                Text = "Heat " + stat.HeatLevel,
                Style = captionStyle,
                HorizontalAlignment = HorizontalAlignment.Right,
            });
            Grid.SetColumn(countPanel, 2);
            row.Children.Add(countPanel);

            StatsListHost.Children.Add(row);
        }
    }

    private void ResetStatistics_Click(object sender, RoutedEventArgs e)
    {
        _service.ResetStatistics();
        App.Log("flexikey: reset statistics");
        RenderStatistics();
    }

    // ---------------------------------------------------------------- mouse buttons

    private void RenderMouseButtons()
    {
        MouseButtonHost.Children.Clear();
        var pillStyle = (Style)Application.Current.Resources["HomeSegmentToggleStyle"];
        var profile = ActiveProfile;
        foreach (var (code, _, name, _) in FlexikeyMouse.Buttons)
        {
            var existing = profile?.FindMouse(code);
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (existing is not null)
            {
                content.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"],
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            var pill = new ToggleButton
            {
                Style = pillStyle,
                Padding = new Thickness(14, 0, 14, 0),
                MinWidth = 84,
                IsChecked = _selectedMouseButton == code,
                Content = content,
            };
            ToolTipService.SetToolTip(pill, existing is null ? name : $"{name} \u00B7 {existing.TypeLabel}");
            AutomationProperties.SetName(pill, existing is null ? name : name + ", assigned");
            var buttonCode = code;
            pill.Click += (_, _) => SelectMouseButton(buttonCode);
            MouseButtonHost.Children.Add(pill);
        }
    }

    private void SelectMouseButton(int code)
    {
        _selectedMouseButton = code;
        App.Log($"flexikey: select mouse button {FlexikeyMouse.NameFor(code)}");
        RenderMouseButtons();
        LoadMouseEditor();
    }

    private void LoadMouseEditor()
    {
        var buttonName = FlexikeyMouse.NameFor(_selectedMouseButton);
        var existing = ActiveProfile?.FindMouse(_selectedMouseButton);
        _mouseDraftType = existing?.ActionType ?? _mouseLastType;
        if (_mouseDraftType == FlexikeyActionType.None)
        {
            _mouseDraftType = FlexikeyActionType.ExpressKey;
        }
        _mouseDraftMacroId = existing?.ActionType == FlexikeyActionType.ExpressKey && !string.IsNullOrEmpty(existing.RecordedMacroId)
            ? existing.RecordedMacroId
            : KeyPressMacroId;
        _mouseDraftTargetId = existing?.ActionType == FlexikeyActionType.ExpressKey && !string.IsNullOrEmpty(existing.TargetKeyId)
            ? existing.TargetKeyId
            : null;
        _mouseDraftText = existing?.ActionType == FlexikeyActionType.ExpressText ? existing.Text : "";
        _mouseDraftSendKey = existing?.ActionType == FlexikeyActionType.ExpressText ? SendKeyScanFromSteps(existing.SendKey) : 0;
        _mouseDraftAppPath = existing?.ActionType == FlexikeyActionType.LaunchApp ? existing.AppPath : "";

        _mouseMacroOptions.Clear();
        _mouseMacroOptions.Add(new MouseMacroOption { Id = KeyPressMacroId, Label = "Key press \u2192 target key" });
        foreach (var macro in _service.State.MouseMacros)
        {
            _mouseMacroOptions.Add(new MouseMacroOption { Id = macro.Id, Label = macro.Name + " \u00B7 " + macro.Summary });
        }
        if (_mouseMacroOptions.All(o => o.Id != _mouseDraftMacroId))
        {
            _mouseDraftMacroId = KeyPressMacroId;
        }
        var macroId = _mouseDraftMacroId;
        _suppress = true;
        MouseMacroCombo.ItemsSource = null;
        MouseMacroCombo.ItemsSource = _mouseMacroOptions;
        MouseSelectedCap.Text = buttonName;
        MouseSelectedTitle.Text = "Button " + buttonName;
        MouseExpressTextBox.Text = _mouseDraftText;
        MouseAppPathBox.Text = _mouseDraftAppPath;
        MouseMacroCombo.SelectedItem = _mouseMacroOptions.FirstOrDefault(o => o.Id == macroId);
        MouseTargetKeyCombo.SelectedItem = _mouseDraftTargetId is null
            ? null
            : _targetOptions.FirstOrDefault(o => o.Id == _mouseDraftTargetId);
        MouseSendKeyCombo.SelectedItem = _sendKeyOptions.FirstOrDefault(o => o.ScanCode == _mouseDraftSendKey) ?? _sendKeyOptions[0];
        _suppress = false;

        MouseEditorEmptyState.Visibility = Visibility.Collapsed;
        MouseEditorPanel.Visibility = Visibility.Visible;
        UpdateMouseEditorState();
    }

    private bool MouseDraftHasContent => _mouseDraftType switch
    {
        FlexikeyActionType.ExpressKey => _mouseDraftMacroId != KeyPressMacroId
            ? _service.State.FindMacro(_mouseDraftMacroId) is not null
            : !string.IsNullOrEmpty(_mouseDraftTargetId),
        FlexikeyActionType.ExpressText => !string.IsNullOrWhiteSpace(_mouseDraftText),
        FlexikeyActionType.Disable => true,
        FlexikeyActionType.LaunchApp => !string.IsNullOrWhiteSpace(_mouseDraftAppPath),
        _ => false,
    };

    private bool MouseDraftIsDirty(FlexikeyAssignment? existing)
    {
        if (existing is null)
        {
            return MouseDraftHasContent || _mouseDraftType != _mouseLastType;
        }
        if (existing.ActionType != _mouseDraftType)
        {
            return true;
        }
        return _mouseDraftType switch
        {
            FlexikeyActionType.ExpressKey => _mouseDraftMacroId == KeyPressMacroId
                ? existing.RecordedMacroId.Length > 0 || existing.TargetKeyId != (_mouseDraftTargetId ?? "")
                : existing.RecordedMacroId != _mouseDraftMacroId,
            FlexikeyActionType.ExpressText => existing.Text != _mouseDraftText || SendKeyScanFromSteps(existing.SendKey) != _mouseDraftSendKey,
            FlexikeyActionType.LaunchApp => existing.AppPath != _mouseDraftAppPath,
            _ => false,
        };
    }

    private void UpdateMouseEditorState()
    {
        var existing = ActiveProfile?.FindMouse(_selectedMouseButton);
        var type = _mouseDraftType;

        _suppress = true;
        MouseActionExpressKey.IsChecked = type == FlexikeyActionType.ExpressKey;
        MouseActionExpressText.IsChecked = type == FlexikeyActionType.ExpressText;
        MouseActionDisable.IsChecked = type == FlexikeyActionType.Disable;
        MouseActionLaunch.IsChecked = type == FlexikeyActionType.LaunchApp;
        _suppress = false;

        MouseExpressKeyPanel.Visibility = type == FlexikeyActionType.ExpressKey ? Visibility.Visible : Visibility.Collapsed;
        MouseExpressTextPanel.Visibility = type == FlexikeyActionType.ExpressText ? Visibility.Visible : Visibility.Collapsed;
        MouseDisablePanel.Visibility = type == FlexikeyActionType.Disable ? Visibility.Visible : Visibility.Collapsed;
        MouseLaunchPanel.Visibility = type == FlexikeyActionType.LaunchApp ? Visibility.Visible : Visibility.Collapsed;

        var keyPressTarget = _mouseDraftMacroId == KeyPressMacroId;
        MouseTargetKeyLabel.Visibility = keyPressTarget ? Visibility.Visible : Visibility.Collapsed;
        MouseTargetKeyCombo.Visibility = keyPressTarget ? Visibility.Visible : Visibility.Collapsed;

        MouseSelectedStatus.Text = existing is null
            ? "Not assigned"
            : "Assigned \u00B7 " + DescribeStatus(existing);
        MouseRemoveAssignmentButton.IsEnabled = existing is not null;

        var dirty = MouseDraftIsDirty(existing);
        MouseApplyButton.IsEnabled = MouseDraftHasContent && dirty;
        MouseRevertButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        MouseRevertButton.IsEnabled = dirty;
    }

    private void MouseActionType_Click(object sender, RoutedEventArgs e)
    {
        if (_suppress || sender is not ToggleButton { Tag: string tag })
        {
            return;
        }
        if (!Enum.TryParse<FlexikeyActionType>(tag, out var type))
        {
            return;
        }
        _mouseDraftType = type;
        UpdateMouseEditorState();
    }

    private void MouseMacroCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _mouseDraftMacroId = (MouseMacroCombo.SelectedItem as MouseMacroOption)?.Id ?? KeyPressMacroId;
        UpdateMouseEditorState();
    }

    private void MouseTargetKeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _mouseDraftTargetId = (MouseTargetKeyCombo.SelectedItem as TargetKeyOption)?.Id;
        UpdateMouseEditorState();
    }

    private void MouseExpressTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _mouseDraftText = MouseExpressTextBox.Text ?? "";
        UpdateMouseEditorState();
    }

    private void MouseSendKeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _mouseDraftSendKey = (MouseSendKeyCombo.SelectedItem as SendKeyOption)?.ScanCode ?? 0;
        UpdateMouseEditorState();
    }

    private void MouseAppPathBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        _mouseDraftAppPath = MouseAppPathBox.Text ?? "";
        UpdateMouseEditorState();
    }

    private void MouseApply_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } profile || !MouseDraftHasContent)
        {
            return;
        }
        var button = _selectedMouseButton;
        var existing = profile.FindMouse(button);
        var assignment = existing?.Clone() ?? new FlexikeyAssignment();
        assignment.Device = FlexikeyDeviceType.Mouse;
        assignment.KeyId = FlexikeyMouse.KeyIdFor(button);
        assignment.KeyLabel = FlexikeyMouse.NameFor(button);
        assignment.KeyDisplay = assignment.KeyLabel;
        assignment.Tip = assignment.KeyLabel;
        assignment.CheckBoxName = FlexikeyMouse.CheckBoxFor(button);
        assignment.KeyCode = button;
        assignment.ActionType = _mouseDraftType;
        assignment.MacroKey.Clear();
        assignment.StartKey.Clear();
        assignment.SendKey.Clear();
        assignment.RecordedMacroId = "";
        assignment.RecordedMacroName = "";
        assignment.TargetKeyId = "";
        assignment.TargetKeyLabel = "";
        assignment.Text = "";
        assignment.AppPath = "";
        assignment.IsKeypressDelay = false;

        switch (_mouseDraftType)
        {
            case FlexikeyActionType.ExpressKey:
            {
                if (_mouseDraftMacroId != KeyPressMacroId)
                {
                    var macro = _service.State.FindMacro(_mouseDraftMacroId);
                    if (macro is null)
                    {
                        return;
                    }
                    assignment.RecordedMacroId = macro.Id;
                    assignment.RecordedMacroName = macro.Name;
                }
                else
                {
                    var target = FindKey(_mouseDraftTargetId);
                    if (target is null)
                    {
                        return;
                    }
                    assignment.TargetKeyId = target.Id;
                    assignment.TargetKeyLabel = target.Name;
                    assignment.MacroKey.Add(new FlexikeyMacroStep
                    {
                        ScanCode = target.ScanCode,
                        MakeBreak = FlexikeyMakeBreak.KeyMake,
                        DelayMs = 0,
                        KeyDisplay = target.Name,
                    });
                    assignment.MacroKey.Add(new FlexikeyMacroStep
                    {
                        ScanCode = target.ScanCode,
                        MakeBreak = FlexikeyMakeBreak.KeyBreak,
                        DelayMs = 0,
                        KeyDisplay = target.Name,
                    });
                }
                break;
            }

            case FlexikeyActionType.ExpressText:
            {
                assignment.Text = _mouseDraftText.Trim();
                AppendSendKeySteps(assignment.SendKey, _mouseDraftSendKey);
                break;
            }

            case FlexikeyActionType.LaunchApp:
            {
                assignment.AppPath = _mouseDraftAppPath.Trim();
                break;
            }
        }

        _service.SaveMouseAssignment(button, assignment);
        _mouseLastType = _mouseDraftType;
        App.Log($"flexikey: apply mouse button={assignment.KeyLabel} type={assignment.ActionType} target={assignment.TargetKeyLabel} macro='{assignment.RecordedMacroId}' profile='{profile.Name}'");
    }

    private void MouseRevert_Click(object sender, RoutedEventArgs e)
    {
        LoadMouseEditor();
    }

    private void MouseRemoveAssignment_Click(object sender, RoutedEventArgs e)
    {
        if (ActiveProfile is not { } profile)
        {
            return;
        }
        if (_service.RemoveMouseAssignment(_selectedMouseButton))
        {
            App.Log($"flexikey: remove mouse button={FlexikeyMouse.NameFor(_selectedMouseButton)} profile='{profile.Name}'");
        }
    }

    // ---------------------------------------------------------------- mouse macros

    private void RenderMouseMacros()
    {
        var macros = _service.State.MouseMacros;
        MouseEmptyState.Visibility = macros.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MouseMacroListHost.Visibility = macros.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        MouseMacroListHost.Children.Clear();

        var dividerStyle = (Style)Application.Current.Resources["FlexiRowDividerStyle"];
        var iconStyle = (Style)Application.Current.Resources["FlexiIconStyle"];
        var captionStyle = (Style)Application.Current.Resources["FlexiCaptionTextStyle"];
        var bodySecondaryStyle = (Style)Application.Current.Resources["FlexiBodySecondaryTextStyle"];
        var ghostStyle = (Style)Application.Current.Resources["GhostIconButton"];
        var inlineIconStyle = (Style)Application.Current.Resources["InlineIcon"];
        var profile = ActiveProfile;

        for (var i = 0; i < macros.Count; i++)
        {
            var macro = macros[i];
            if (i > 0)
            {
                MouseMacroListHost.Children.Add(new Border { Style = dividerStyle });
            }

            var bound = profile?.MouseAssignments.FirstOrDefault(a => a.RecordedMacroId == macro.Id);
            var summary = macro.Summary + (bound is null ? "" : " \u00B7 bound to " + bound.KeyLabel);

            var row = new Grid
            {
                Padding = new Thickness(16, 10, 16, 10),
                ColumnSpacing = 12,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

            var icon = new FontIcon { Glyph = "\uE962", Style = iconStyle };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var text = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = macro.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            text.Children.Add(new TextBlock
            {
                Text = summary,
                Style = captionStyle,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            var duration = new TextBlock
            {
                Text = macro.Duration,
                Style = bodySecondaryStyle,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(duration, 2);
            row.Children.Add(duration);

            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var play = new Button
            {
                Style = ghostStyle,
                Tag = macro.Id,
                Content = new FontIcon { Glyph = "\uE768", Style = inlineIconStyle },
            };
            ToolTipService.SetToolTip(play, "Play macro");
            AutomationProperties.SetName(play, "Play macro " + macro.Name);
            play.Click += PlayMacro_Click;
            var delete = new Button
            {
                Style = ghostStyle,
                Tag = macro.Id,
                Content = new FontIcon { Glyph = "\uE74D", Style = inlineIconStyle },
            };
            ToolTipService.SetToolTip(delete, "Delete macro");
            AutomationProperties.SetName(delete, "Delete macro " + macro.Name);
            delete.Click += DeleteMacro_Click;
            actions.Children.Add(play);
            actions.Children.Add(delete);
            Grid.SetColumn(actions, 3);
            row.Children.Add(actions);

            MouseMacroListHost.Children.Add(row);
        }
    }

    private void UpdateRecordButton()
    {
        var recording = _service.IsRecordingMouseMacro;
        RecordMacroText.Text = recording ? "Stop" : "Record";
        RecordMacroIcon.Glyph = recording ? "\uE71A" : "\uE7C8";
        MouseRecordingHint.Text = recording
            ? "Recording\u2026 click anywhere outside this window, then press Stop."
            : "Press Record, click anywhere outside this window, then press Stop.";
        AutomationProperties.SetName(RecordMacroButton, recording ? "Stop mouse macro recording" : "Record mouse macro");
    }

    private void RecordMacro_Click(object sender, RoutedEventArgs e)
    {
        if (_service.IsRecordingMouseMacro)
        {
            var macro = _service.StopMouseMacroRecording();
            UpdateRecordButton();
            if (macro is null)
            {
                ShowNotice("Mouse macro", "No mouse clicks were captured. Press Record, click outside this window, then press Stop.", InfoBarSeverity.Warning);
            }
            else
            {
                App.Log($"flexikey: recorded mouse macro '{macro.Name}' ({macro.Summary}, {macro.Duration})");
                ShowNotice("Mouse macro recorded", $"{macro.Name} \u00B7 {macro.Summary} \u00B7 {macro.Duration}", InfoBarSeverity.Success);
            }
        }
        else if (_service.StartMouseMacroRecording())
        {
            UpdateRecordButton();
        }
        RenderMouseMacros();
        RenderMouseButtons();
        LoadMouseEditor();
    }

    private void PlayMacro_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            if (_service.PlayMouseMacro(id))
            {
                var name = _service.State.FindMacro(id)?.Name;
                App.Log($"flexikey: play mouse macro '{name}'");
            }
        }
    }

    private void DeleteMacro_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && _service.DeleteMouseMacro(id))
        {
            App.Log($"flexikey: delete mouse macro '{id}'");
            RenderMouseMacros();
        }
    }
}
