using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ClevoKbGui.Controls;
using ClevoKbGui.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;

namespace ClevoKbGui;

/// <summary>
/// Flexikey page (CC40 Flexikey port). Wave 1 UI shell: Keyboard Macro
/// (profiles, action type, interactive keyboard, assignment editor, assigned
/// keys list, toolbar), Statistics and Mouse Macro views, all rendered from the
/// placeholder <see cref="FlexikeyService"/>. Wave 2 swaps the service bodies
/// for the real Flexikey backend without touching this layout.
/// </summary>
public sealed partial class FlexikeyPage : Page
{
    private sealed class TargetKeyOption
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
    }

    private readonly FlexikeyService _service = new();
    private readonly Dictionary<string, FlexikeyKeyInfo> _keyById = new();
    private readonly List<TargetKeyOption> _targetOptions = new();
    private MainWindow? _shell;
    private bool _loaded;
    private bool _suppress;
    private string? _selectedKeyId;
    private FlexikeyActionType _draftType = FlexikeyActionType.ExpressKey;
    private FlexikeyActionType _lastActionType = FlexikeyActionType.ExpressKey;
    private string? _draftTargetId;
    private string _draftText = "";

    public FlexikeyPage()
    {
        InitializeComponent();
        foreach (var key in FlexikeyKeyCatalog.BuiltIn)
        {
            _keyById[key.Id] = key;
            _targetOptions.Add(new TargetKeyOption { Id = key.Id, Label = key.Name });
        }
        TargetKeyCombo.ItemsSource = _targetOptions;
        Keyboard.OverflowChanged += overflow =>
            KeyboardScrollHint.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        Loaded += (_, _) => EnsureLoaded();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        _shell = e.Parameter as MainWindow ?? App.Window;
        EnsureLoaded();
        App.Log($"flexikey: navigated (placeholder data, enabled={_service.State.Enabled}, profile={ActiveProfile?.Name})");
    }

    private FlexikeyProfile? ActiveProfile => _service.State.ActiveProfile;

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }
        _loaded = true;
        _suppress = true;
        EnableToggle.IsOn = _service.State.Enabled;
        _suppress = false;
        RenderAll();
        ShowView("keyboard");
    }

    private void RenderAll()
    {
        RenderProfiles();
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
        RenderStatistics();
        RenderMouseMacros();
    }

    // ---------------------------------------------------------------- enable

    private void EnableToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppress)
        {
            return;
        }
        var enabled = EnableToggle.IsOn;
        _service.SetEnabled(enabled); // TODO(Wave 2): send EC + perkeyhook enable/disable command
        App.Log($"flexikey: enable toggle -> {enabled} (placeholder)");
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
        KeyboardMacroView.Visibility = view == "keyboard" ? Visibility.Visible : Visibility.Collapsed;
        StatisticsView.Visibility = view == "statistics" ? Visibility.Visible : Visibility.Collapsed;
        MouseMacroView.Visibility = view == "mouse" ? Visibility.Visible : Visibility.Collapsed;
        // Switching views behaves like a tab change: start the new view at the top.
        if (Content is Controls.PageShell shell)
        {
            shell.ScrollToTop();
        }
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
    }

    private void SelectProfile(string profileId)
    {
        if (ActiveProfile?.Id == profileId)
        {
            // Re-click on the active pill: ToggleButton unchecked itself; re-render restores it.
            RenderProfiles();
            return;
        }
        _service.State.ActiveProfileId = profileId;
        App.Log($"flexikey: select profile {ActiveProfile?.Name} (placeholder)");
        RenderProfiles();
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
    }

    private async void AddProfile_Click(object sender, RoutedEventArgs e)
    {
        var name = await PromptProfileNameAsync("New profile", "Create", "Profile" + _service.State.Profiles.Count);
        if (name is null)
        {
            return;
        }
        var profile = _service.AddProfile(name); // TODO(Wave 2): real Flexikey profile store
        App.Log($"flexikey: add profile '{profile.Name}' (placeholder)");
        RenderProfiles();
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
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
        _service.RenameProfile(profile.Id, name); // TODO(Wave 2): real Flexikey profile store
        App.Log($"flexikey: rename profile -> '{name}' (placeholder)");
        RenderProfiles();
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
        _service.RemoveProfile(profile.Id); // TODO(Wave 2): real Flexikey profile store
        App.Log($"flexikey: delete profile '{profile.Name}' (placeholder)");
        RenderProfiles();
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        ShowNotice("Flexikey engine not connected",
            "Profile import and export become active once the Flexikey backend is wired in Wave 2.");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var profile = ActiveProfile;
        if (profile is not null)
        {
            App.Log($"flexikey: export placeholder json ({_service.ExportProfileJson(profile.Id).Length} chars)");
        }
        ShowNotice("Flexikey engine not connected",
            "Profile import and export become active once the Flexikey backend is wired in Wave 2.");
    }

    private void NoticeBar_CloseButtonClick(InfoBar sender, object args)
    {
        NoticeBar.IsOpen = false;
        NoticeBar.Visibility = Visibility.Collapsed;
    }

    private void ShowNotice(string title, string message)
    {
        NoticeBar.Title = title;
        NoticeBar.Message = message;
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
        App.Log($"flexikey: select key {info.Name} (placeholder)");
        LoadEditorForSelectedKey();
    }

    private void RenderKeyboardAssigned()
    {
        var ids = ActiveProfile?.Assignments.Select(a => a.KeyId) ?? Enumerable.Empty<string>();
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

        var existing = ActiveProfile?.Find(info.Id);
        _draftType = existing?.ActionType ?? _lastActionType;
        if (_draftType == FlexikeyActionType.None)
        {
            _draftType = FlexikeyActionType.ExpressKey;
        }
        _draftTargetId = existing?.ActionType == FlexikeyActionType.ExpressKey ? existing.TargetKeyId : null;
        _draftText = existing?.ActionType == FlexikeyActionType.ExpressText ? existing.Text : "";

        _suppress = true;
        SelectedKeyCap.Text = info.Legend;
        SelectedKeyTitle.Text = "Key " + info.Name;
        ExpressTextBox.Text = _draftText;
        TargetKeyCombo.SelectedItem = _draftTargetId is null
            ? null
            : _targetOptions.FirstOrDefault(o => o.Id == _draftTargetId);
        _suppress = false;

        EditorEmptyState.Visibility = Visibility.Collapsed;
        EditorPanel.Visibility = Visibility.Visible;
        UpdateEditorState();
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
            FlexikeyActionType.ExpressKey => existing.TargetKeyId != (_draftTargetId ?? ""),
            FlexikeyActionType.ExpressText => existing.Text != _draftText,
            _ => false,
        };
    }

    private void UpdateEditorState()
    {
        var existing = _selectedKeyId is null ? null : ActiveProfile?.Find(_selectedKeyId);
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

    private static string DescribeStatus(FlexikeyAssignment assignment) => assignment.ActionType switch
    {
        FlexikeyActionType.ExpressKey => "Express Key \u2192 " + (string.IsNullOrEmpty(assignment.TargetKeyLabel) ? "\u2014" : assignment.TargetKeyLabel),
        FlexikeyActionType.ExpressText => "Express Text",
        FlexikeyActionType.Disable => "Disable",
        _ => "Unassigned",
    };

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

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (FindKey(_selectedKeyId) is not { } info || ActiveProfile is not { } profile || !DraftHasContent)
        {
            return;
        }
        var target = _draftType == FlexikeyActionType.ExpressKey ? FindKey(_draftTargetId) : null;
        var assignment = new FlexikeyAssignment
        {
            KeyId = info.Id,
            KeyLabel = info.Name,
            ActionType = _draftType,
            TargetKeyId = target?.Id ?? "",
            TargetKeyLabel = target?.Name ?? "",
            Text = _draftType == FlexikeyActionType.ExpressText ? _draftText.Trim() : "",
        };
        _service.SaveAssignment(profile.Id, assignment); // TODO(Wave 2): persist + push to the hook engine
        _lastActionType = _draftType;
        App.Log($"flexikey: apply (placeholder) key={info.Name} type={assignment.ActionType} target={assignment.TargetKeyLabel} profile={profile.Name}");
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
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
        if (!_service.RemoveAssignment(profile.Id, keyId)) // TODO(Wave 2): remove from the hook engine too
        {
            return;
        }
        App.Log($"flexikey: remove assignment key={info.Name} profile={profile.Name} (placeholder)");
        RenderKeyboardAssigned();
        RenderAssignedList();
        LoadEditorForSelectedKey();
    }

    // ---------------------------------------------------------------- assigned list

    private void RenderAssignedList()
    {
        AssignedListHost.Children.Clear();
        var items = (ActiveProfile?.Assignments ?? new List<FlexikeyAssignment>())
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
        ResetStatisticsButton.IsEnabled = total > 0;

        StatsEmptyState.Visibility = stats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        StatsListHost.Visibility = stats.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatsListHost.Children.Clear();

        var dividerStyle = (Style)Application.Current.Resources["FlexiRowDividerStyle"];
        var keyCapStyle = (Style)Application.Current.Resources["KeyCap"];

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
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });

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

            var count = new TextBlock
            {
                Text = stat.PressCount.ToString("N0"),
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(count, 2);
            row.Children.Add(count);

            StatsListHost.Children.Add(row);
        }
    }

    private void ResetStatistics_Click(object sender, RoutedEventArgs e)
    {
        _service.ResetStatistics(); // TODO(Wave 2): reset the real per-key counters
        App.Log("flexikey: reset statistics (placeholder)");
        RenderStatistics();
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

        for (var i = 0; i < macros.Count; i++)
        {
            var macro = macros[i];
            if (i > 0)
            {
                MouseMacroListHost.Children.Add(new Border { Style = dividerStyle });
            }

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
                Text = macro.Summary,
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

    private void RecordMacro_Click(object sender, RoutedEventArgs e)
    {
        var macro = _service.AddPlaceholderMouseMacro(); // TODO(Wave 2): start real mouse capture
        App.Log($"flexikey: record mouse macro placeholder '{macro.Name}'");
        RenderMouseMacros();
    }

    private void PlayMacro_Click(object sender, RoutedEventArgs e)
    {
        var name = (sender as Button)?.Tag is string id
            ? _service.State.MouseMacros.FirstOrDefault(m => m.Id == id)?.Name
            : null;
        App.Log($"flexikey: play mouse macro placeholder '{name}'");
        ShowNotice("Flexikey engine not connected",
            "Mouse macro playback becomes active once the Flexikey backend is wired in Wave 2.");
    }

    private void DeleteMacro_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && _service.DeleteMouseMacro(id)) // TODO(Wave 2): real macro store
        {
            App.Log($"flexikey: delete mouse macro '{id}' (placeholder)");
            RenderMouseMacros();
        }
    }
}
