using ClevoKbGui.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ClevoKbGui
{
    public sealed partial class SettingsPage : Page
    {
        private MainWindow? _shell;
        private bool _updatingUi;

        private static readonly (string Label, string Key)[] SectionOptions =
        {
            ("Effect mode", "mode"),
            ("Static colour", "staticColor"),
            ("Speed", "speed"),
            ("Brightness", "brightness"),
            ("Music Pulse tuning", "audio"),
            ("Dynamic schedule", "schedule"),
            ("Breathe palette", "palette:breathe"),
            ("Color Breathe palette", "palette:colorbreathe"),
            ("Transform palette", "palette:transform"),
            ("Blink palette", "palette:blink"),
            ("Music Pulse palette", "palette:music"),
        };

        public SettingsPage()
        {
            InitializeComponent();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            _shell = e.Parameter as MainWindow ?? App.Window;

            // About expander version line (moved from the deleted AboutPage).
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = $"v{version?.Major ?? 0}.{version?.Minor ?? 0}.{version?.Build ?? 0}";

            RefreshHelperStatus();
            RenderState();
        }

        private KbState State => _shell?.State ?? new KbState();

    private void RenderState()
    {
        _updatingUi = true;
        try
        {
            BackdropCombo.SelectedIndex = State.Backdrop switch
            {
                "micaalt" => 1,
                "acrylic" => 2,
                "none" => 3,
                _ => 0,
            };
            BootToggle.IsOn = State.RestoreOnBoot;

            // Native OSD section.
            OsdToggle.IsOn = State.OsdEnabled;
            OsdStyleCombo.SelectedIndex = State.OsdStyle == "compact" ? 1 : 0;
            OsdPositionCombo.SelectedIndex = State.OsdPosition switch
            {
                "bottom-left" => 1,
                "bottom-right" => 2,
                "top-left" => 3,
                "top-center" => 4,
                "top-right" => 5,
                _ => 0,
            };
            OsdBackdropCombo.SelectedIndex = State.OsdBackdrop switch
            {
                "mica" => 1,
                "micaAlt" => 2,
                "none" => 3,
                _ => 0,
            };
            OsdAnimationCombo.SelectedIndex = State.OsdAnimation == "fade" ? 1 : 0;
            OsdPauseGamesToggle.IsOn = State.OsdPauseInGames;
            OsdLockCapsToggle.IsOn = State.OsdLockCaps;
            OsdLockNumToggle.IsOn = State.OsdLockNum;
            OsdLockScrollToggle.IsOn = State.OsdLockScroll;
            OsdLockInsertToggle.IsOn = State.OsdLockInsert;
            // The "When the app closes" combo was removed (batch 4 item 11):
            // closing the window always hides to the tray now.
        }
        finally
        {
            _updatingUi = false;
        }

        _ = RenderOemStatusAsync();
    }

    // ---------------------------------------------------------------- experimental (stock OEM software)

    /// <summary>Live status of the stock OEM stack (queried off-thread).</summary>
    private async Task RenderOemStatusAsync()
    {
        try
        {
            var status = await System.Threading.Tasks.Task.Run(Services.OemCenterService.GetStatus);
            OemStatusText.Text = status.OverallText;
            var details = status.Items.Select(i => $"{i.Name}: {i.State}");
            OemDetailText.Text = string.Join(Environment.NewLine, details);
            if (status.StashRecordNote.Length > 0)
            {
                OemDetailText.Text += Environment.NewLine + status.StashRecordNote;
            }
        }
        catch (Exception ex)
        {
            OemStatusText.Text = "Query failed";
            OemDetailText.Text = ex.Message;
        }
    }

    private void OemRefresh_Click(object sender, RoutedEventArgs e) => _ = RenderOemStatusAsync();

    /// <summary>Runs one OEM operation with elevation + a busy state, then refreshes the status.</summary>
    private async Task RunOemOperationAsync(string operation, Button button)
    {
        var original = button.Content;
        button.IsEnabled = false;
        button.Content = "Working\u2026";
        try
        {
            var ok = await System.Threading.Tasks.Task.Run(() => Services.OemCenterService.RunWithElevation(operation));
            if (ok)
            {
                var message = $"The '{operation}' operation completed.";
                if (operation.Equals("stash", StringComparison.OrdinalIgnoreCase))
                {
                    message += $" Stock CCC is fully blocked from opening while stashed "
                        + $"({Services.OemCenterService.StockBlockedExeNames.Length} launchers blocked via IFEO + helper watchdog). "
                        + "Restore removes every block and re-enables the stock stack.";
                }
                if (operation.Equals("restore", StringComparison.OrdinalIgnoreCase))
                {
                    // The restore path itself (--oem-op restore, UI or CLI) waits
                    // for FnKey's delayed startup EC writes and re-applies the
                    // user's live fan/backlight state from state.ini. Report the
                    // readback instead of the stale in-memory state.
                    var (reapplied, detail) = Services.HardwareActions.DescribePostRestoreState();
                    message += reapplied
                        ? $" Post-restore state verified ({detail})."
                        : $" Post-restore state not verified ({detail}); check gui.log.";
                    message += " Stock blocking removed; services, tasks and autostart entries restored.";
                }

                ShowInfo(InfoBarSeverity.Success, "Done", message);
            }
            else
            {
                ShowInfo(InfoBarSeverity.Error, "Operation failed",
                    $"The '{operation}' operation did not complete. See gui.log (%LocalAppData%\\ClevoKb) for details.");
            }
        }
        finally
        {
            button.IsEnabled = true;
            button.Content = original;
            await RenderOemStatusAsync();
        }
    }

    private async void OemStash_Click(object sender, RoutedEventArgs e)
    {
        var blockedLaunchers = Services.OemCenterService.StockBlockedExeNames.Length;
        var dialog = new ContentDialog
        {
            Title = "Stash and fully block the stock OEM software?",
            Content = "This STOPS and DISABLES the stock Clevo Control Center stack AND blocks it from opening until Restore:\n\n"
                + "\u2022 Services: CCDCHUService, HKClipSvc, AcerORDService, AcerDeviceEnablingServiceV2, UEIPSvc\n"
                + "\u2022 Scheduled tasks: UEIPInvitation, UbtFrameworkService (+ any other task pointing at the stock folders)\n"
                + "\u2022 FnKey.exe and every other running stock process are closed\n"
                + $"\u2022 {blockedLaunchers} stock launchers get an Image File Execution Options block, so FnKey.exe, CC40.exe, LaunchFnkey.exe, the Start-menu app and the clevofnkey: protocol all fail to open\n"
                + "\u2022 A helper watchdog (KBInsydeColours.exe, active only while stashed) kills anything that still starts from the stock folders\n"
                + "\u2022 Other autostart entries pointing at the stock folders are backed up and disabled\n\n"
                + "PackagedCocoa's standalone Fn engine takes over the Fn keys (OSD pills, backlight, profile, Fn-lock), and the AcpiBridge driver is left untouched. The stock packages stay installed.\n\n"
                + "Fully reversible via Restore, which removes every block and re-enables the stock stack exactly as recorded.",
            PrimaryButtonText = "Stash",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RunOemOperationAsync("stash", OemStashButton);
        }
    }

    private async void OemStop_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Stop the stock OEM software?",
            Content = "Stops the running stock services and FnKey.exe WITHOUT touching startup configuration. "
                + "They return at the next reboot (or via Restore).",
            PrimaryButtonText = "Stop",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RunOemOperationAsync("stop", OemStopButton);
        }
    }

    private async void OemRestore_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(Services.OemCenterService.StashRecordPath))
        {
            var none = new ContentDialog
            {
                Title = "Nothing to restore",
                Content = "No stash record exists. Use Stash first \u2014 Restore replays exactly what Stash disabled.",
                CloseButtonText = "OK",
                XamlRoot = XamlRoot,
            };
            await none.ShowAsync();
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Restore the stock OEM software?",
            Content = "Removes every Stash block (IFEO executable blockers, the helper watchdog and the backed-up autostart entries) "
                + "and re-enables and restarts everything Stash disabled, with the original start modes "
                + "(restores services, scheduled tasks, autostart entries and the FnKey daemon).",
            PrimaryButtonText = "Restore",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RunOemOperationAsync("restore", OemRestoreButton);
        }
    }

    private async void OemUninstall_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = "Uninstall the stock OEM software?",
            Content = "DESTRUCTIVE \u2014 this REMOVES, by name:\n\n"
                + "\u2022 CLEVOCO.FnhotkeysandOSD 7.101 (Fn hotkeys / OSD / Control Center)\n"
                + "\u2022 AcerIncorporated.UserExperienceImprovementProgramV 5.0.3030.0 (telemetry)\n"
                + "\u2022 Acer Configuration Manager 2.9.25180 (MSI)\n"
                + "\u2022 Control Center Package 6.093 (InstallShield)\n\n"
                + "This is NOT easily reversible \u2014 you would have to reinstall from Acer/Clevo. "
                + "The Fn-key on-screen OSD disappears and Fn-key ACTIONS may stop working entirely "
                + "(the FnKey daemon drives them). Consider Stash first \u2014 it is fully reversible.",
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RunOemOperationAsync("uninstall", OemUninstallButton);
        }
    }

        private async void TrayControls_Click(object sender, RoutedEventArgs e)
        {
            if (_shell is null)
            {
                return;
            }

            await TrayLayoutDialog.ShowAsync(XamlRoot, _shell);
            RenderState();
        }

        /// <summary>Shows one Settings-wide action result.</summary>
        private void ShowInfo(InfoBarSeverity severity, string title, string message)
        {
            SettingsInfoBar.Severity = severity;
            SettingsInfoBar.Title = title;
            SettingsInfoBar.Message = message;
            SettingsInfoBar.IsOpen = true;
        }

        private void Backdrop_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            if (BackdropCombo.SelectedItem is ComboBoxItem item && item.Tag is string backdrop)
            {
                State.Backdrop = backdrop;
                _shell.ApplyBackdrop();
                _shell.SaveState(applyLighting: false);
            }
        }

        // ---------------------------------------------------------------- native OSD

        private void Osd_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            State.OsdEnabled = OsdToggle.IsOn;
            _shell.SaveState(applyLighting: false);
            // The switch answers with its own pill ("OSD On" / "OSD Off").
            _shell.OsdMasterToggled(State.OsdEnabled);
        }

        private void OsdAnimation_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            if (OsdAnimationCombo.SelectedItem is ComboBoxItem item && item.Tag is string animation)
            {
                State.OsdAnimation = animation;
                _shell.SaveState(applyLighting: false);
            }
        }

        private void OsdPauseGames_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            State.OsdPauseInGames = OsdPauseGamesToggle.IsOn;
            _shell.SaveState(applyLighting: false);
        }

        /// <summary>One handler for the four lock-key switches (Tag = caps / num / scroll / insert).</summary>
        private void OsdLock_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi || _shell is null || sender is not ToggleSwitch toggle || toggle.Tag is not string key)
            {
                return;
            }

            var on = toggle.IsOn;
            switch (key)
            {
                case "caps": State.OsdLockCaps = on; break;
                case "num": State.OsdLockNum = on; break;
                case "scroll": State.OsdLockScroll = on; break;
                case "insert": State.OsdLockInsert = on; break;
                default: return;
            }

            _shell.SaveState(applyLighting: false);
        }

        private void OsdStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            if (OsdStyleCombo.SelectedItem is ComboBoxItem item && item.Tag is string style)
            {
                State.OsdStyle = style;
                _shell.SaveState(applyLighting: false);
            }
        }

        private void OsdPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            if (OsdPositionCombo.SelectedItem is ComboBoxItem item && item.Tag is string position)
            {
                State.OsdPosition = position;
                _shell.SaveState(applyLighting: false);
            }
        }

        private void OsdBackdrop_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingUi || _shell is null)
            {
                return;
            }

            if (OsdBackdropCombo.SelectedItem is ComboBoxItem item && item.Tag is string backdrop)
            {
                State.OsdBackdrop = backdrop;
                _shell.SaveState(applyLighting: false);
            }
        }

        private void OsdPreview_Click(object sender, RoutedEventArgs e)
        {
            // Sample stack: one "on" pill, one "off" pill - shows the accent
            // underline contrast and the currently selected style/position.
            _shell?.OsdPreviewSample();
        }

        private void Boot_Toggled(object sender, RoutedEventArgs e)
        {
            if (_updatingUi)
            {
                return;
            }

            State.RestoreOnBoot = BootToggle.IsOn;

            if (State.RestoreOnBoot)
            {
                BootTaskService.Create();
            }
            else
            {
                BootTaskService.Delete();
            }

            _shell?.SaveState(applyLighting: false);
        }

        /// <summary>
        /// The Status child card of "Helper actions" shows the minimal helper
        /// fact only: running state + pid (batch 4 item 10 — no effect name,
        /// no sync status, no colour).
        /// </summary>
        private void RefreshHelperStatus()
        {
            HelperStatusText.Text = HelperProcess.IsRunning(out var pid)
                ? $"Running (pid {pid})"
                : "Not running";
        }

        private async void StartHelper_Click(object sender, RoutedEventArgs e)
        {
            StartHelperButton.IsEnabled = false;
            StartHelperButton.Content = "Starting\u2026";

            await Task.Run(HelperProcess.EnsureRunning);

            StartHelperButton.Content = "Start";
            StartHelperButton.IsEnabled = true;
            RefreshHelperStatus();
            _shell?.UpdateStatusText();
        }

        private async void RestartHelper_Click(object sender, RoutedEventArgs e)
        {
            RestartButton.IsEnabled = false;
            RestartButton.Content = "Restarting\u2026";

            await Task.Run(HelperProcess.Restart);

            RestartButton.Content = "Restart";
            RestartButton.IsEnabled = true;
            RefreshHelperStatus();
            _shell?.UpdateStatusText();
        }

        private async void StopHelper_Click(object sender, RoutedEventArgs e)
        {
            StopButton.IsEnabled = false;
            StopButton.Content = "Stopping\u2026";

            await Task.Run(HelperProcess.Stop);

            StopButton.Content = "Stop";
            StopButton.IsEnabled = true;
            RefreshHelperStatus();
            _shell?.UpdateStatusText();
        }

        // ---------------------------------------------------------------- presets

        private static string DefaultPresetFolder =>
            Path.Combine(StateStore.Directory, "presets");

        private ContentDialog BuildSelectionDialog(string title, string confirmText,
            IReadOnlyList<(string Label, string Key)> options, HashSet<string> preChecked,
            out List<CheckBox> checks, out TextBox pathBox, bool forExport)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                PrimaryButtonText = confirmText,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            var panel = new StackPanel { Spacing = 12 };

            // Path row: editable + Browse (native dialog) for convenience.
            pathBox = new TextBox
            {
                Header = "File path",
                Text = forExport
                    ? Path.Combine(DefaultPresetFolder,
                        $"preset-{DateTime.Now:yyyyMMdd-HHmmss}.json")
                    : Path.Combine(DefaultPresetFolder, "preset.json"),
            };

            var pathRow = new Grid { ColumnSpacing = 8 };
            pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(pathBox, 0);
            pathRow.Children.Add(pathBox);

            var browseButton = new Button { Content = "Browse\u2026" };
            Grid.SetColumn(browseButton, 1);
            var pathBoxLocal = pathBox;
            browseButton.Click += async (_, _) =>
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.Window);
                var path = forExport
                    ? FileDialogService.SaveFile(hwnd, Path.GetFileName(pathBoxLocal.Text))
                    : FileDialogService.OpenFile(hwnd);
                if (path is not null)
                {
                    pathBoxLocal.Text = path;
                }
            };
            pathRow.Children.Add(browseButton);

            panel.Children.Add(pathRow);

            var label = new TextBlock
            {
                Text = forExport ? "Include sections:" : "Apply sections:",
            };
            panel.Children.Add(label);

            checks = new List<CheckBox>();
            foreach (var (label2, key) in options)
            {
                var check = new CheckBox
                {
                    Content = label2,
                    IsChecked = preChecked.Contains(key),
                    Tag = key,
                };
                checks.Add(check);
                panel.Children.Add(check);
            }

            dialog.Content = panel;
            return dialog;
        }

        private static HashSet<string> SelectedKeys(IEnumerable<CheckBox> checks)
        {
            return checks.Where(c => c.IsChecked == true && c.Tag is string)
                         .Select(c => (string)c.Tag!)
                         .ToHashSet();
        }

        private static PresetService.Sections ToSections(HashSet<string> keys)
        {
            var sections = new PresetService.Sections();
            foreach (var key in keys)
            {
                switch (key)
                {
                    case "mode": sections.Mode = true; break;
                    case "staticColor": sections.StaticColor = true; break;
                    case "speed": sections.Speed = true; break;
                    case "brightness": sections.Brightness = true; break;
                    case "audio": sections.Audio = true; break;
                    case "schedule": sections.Schedule = true; break;
                    case var p when p.StartsWith("palette:"): sections.Palettes.Add(p["palette:".Length..]); break;
                }
            }
            return sections;
        }

        private async void ExportPreset_Click(object sender, RoutedEventArgs e)
        {
            var dialog = BuildSelectionDialog("Export preset", "Save",
                SectionOptions, new HashSet<string>(), out var checks, out var pathBox, forExport: true);

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary)
            {
                return;
            }

            var selected = SelectedKeys(checks);
            if (selected.Count == 0 || string.IsNullOrWhiteSpace(pathBox.Text))
            {
                return;
            }

            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(pathBox.Text)!);
                File.WriteAllText(pathBox.Text, PresetService.Build(State, ToSections(selected)));
            }
            catch
            {
                // Saving is best-effort.
            }
        }

        private async void LoadPreset_Click(object sender, RoutedEventArgs e)
        {
            var dialog = BuildSelectionDialog("Load preset", "Apply",
                SectionOptions, new HashSet<string>(), out var checks, out var pathBox, forExport: false);

            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(pathBox.Text))
            {
                return;
            }

            string json;
            try
            {
                json = File.ReadAllText(pathBox.Text);
            }
            catch
            {
                return;
            }

            KbState preset;
            HashSet<string> present;
            try
            {
                (preset, present) = PresetService.Parse(json);
            }
            catch
            {
                var badDialog = new ContentDialog
                {
                    Title = "Not a valid preset",
                    Content = "That file could not be read as a Clevo Keyboard Control preset.",
                    CloseButtonText = "OK",
                    XamlRoot = XamlRoot,
                };
                await badDialog.ShowAsync();
                return;
            }

            if (present.Count == 0)
            {
                return;
            }

            var options = SectionOptions.Where(o => present.Contains(o.Key)).ToList();

            var applyDialog = BuildSelectionDialog("Load preset", "Apply", options, present,
                out var applyChecks, out var _, forExport: false);
            var applyResult = await applyDialog.ShowAsync();
            if (applyResult != ContentDialogResult.Primary)
            {
                return;
            }

            var selected = SelectedKeys(applyChecks);
            if (selected.Count == 0)
            {
                return;
            }

            PresetService.Apply(State, preset, ToSections(selected));
            _shell?.SaveStateNow();
            _shell?.UpdateStatusText();
            RenderState();
        }
    }
}
