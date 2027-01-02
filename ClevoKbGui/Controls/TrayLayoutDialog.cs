using ClevoKbGui.Controls;
using ClevoKbGui.Services;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace ClevoKbGui;

/// <summary>
/// Settings > Customization > Tray flyout controls. One dialog owns the page
/// enablement, the reorderable section lists and the shared keyboard-control
/// visibility. Every change is applied to <see cref="KbState"/> immediately
/// and the live flyout is asked to re-layout; "Reset defaults" restores the
/// layout shipped by this build without closing the dialog.
/// </summary>
internal static class TrayLayoutDialog
{
    private const string DefaultLaptopOrder = "profile;fanmode;builtinkb;flexicharge;osd";
    private const string DefaultKeyboardOrder = "builtinkb;external";

    private static readonly (string Key, string Label)[] LaptopAll =
    {
        ("profile", "Profile"),
        ("fanmode", "Fan mode"),
        ("builtinkb", "Built-in keyboard"),
        ("flexicharge", "FlexiCharge"),
        ("osd", "OSD"),
    };

    private static readonly (string Key, string Label)[] KeyboardAll =
    {
        ("builtinkb", "Built-in keyboard"),
        ("external", "External keyboard"),
    };

    public static async Task ShowAsync(XamlRoot xamlRoot, MainWindow shell)
    {
        var stack = new StackPanel { MinWidth = 440, MaxWidth = 520 };
        var scroll = new ScrollViewer
        {
            Content = stack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 560,
        };

        var dialog = new ContentDialog
        {
            Title = "Tray flyout controls",
            Content = scroll,
            PrimaryButtonText = "Done",
            SecondaryButtonText = "Reset defaults",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
        };

        var state = shell.State;

        void Save()
        {
            shell.SaveState(applyLighting: false);
            shell.RefreshTrayLayout();
        }

        void Build()
        {
            stack.Children.Clear();

            stack.Children.Add(Header("Pages", first: true));
            var warning = new TextBlock
            {
                Text = "All pages are off — the flyout will show an empty state.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(12, 2, 12, 10),
                Style = (Style)Application.Current.Resources["TrayCautionTextStyle"],
                Visibility = state.TrayShowLaptopPage || state.TrayShowKeyboardPage || state.TrayShowMonitorsPage
                    ? Visibility.Collapsed
                    : Visibility.Visible,
            };

            void UpdateWarning() => warning.Visibility =
                state.TrayShowLaptopPage || state.TrayShowKeyboardPage || state.TrayShowMonitorsPage
                    ? Visibility.Collapsed
                    : Visibility.Visible;

            AddToggle(stack, "Show System page", state.TrayShowLaptopPage, v =>
            {
                state.TrayShowLaptopPage = v;
                UpdateWarning();
                Save();
            });
            AddToggle(stack, "Show Keyboards page", state.TrayShowKeyboardPage, v =>
            {
                state.TrayShowKeyboardPage = v;
                UpdateWarning();
                Save();
            });
            AddToggle(stack, "Show Monitors page", state.TrayShowMonitorsPage, v =>
            {
                state.TrayShowMonitorsPage = v;
                UpdateWarning();
                Save();
            });
            stack.Children.Add(warning);

            stack.Children.Add(Header("System sections"));
            var laptop = new DragReorderPanel
            {
                Margin = new Thickness(0, 4, 0, 6),
            };
            laptop.SetItems(BuildItems(
                state.TrayLaptopOrder, state.TrayLaptopHidden, LaptopAll));
            laptop.Changed += (_, _) =>
            {
                state.TrayLaptopOrder = StateStore.JoinKeys(laptop.Items.Select(i => i.Key));
                state.TrayLaptopHidden = StateStore.JoinKeys(laptop.Items.Where(i => !i.Visible).Select(i => i.Key));
                Save();
            };
            stack.Children.Add(laptop);

            stack.Children.Add(Header("Keyboard sections"));
            var keyboard = new DragReorderPanel
            {
                Margin = new Thickness(0, 4, 0, 6),
            };
            keyboard.SetItems(BuildItems(
                state.TrayKeyboardOrder, state.TrayKeyboardHidden, KeyboardAll));
            keyboard.Changed += (_, _) =>
            {
                state.TrayKeyboardOrder = StateStore.JoinKeys(keyboard.Items.Select(i => i.Key));
                state.TrayKeyboardHidden = StateStore.JoinKeys(keyboard.Items.Where(i => !i.Visible).Select(i => i.Key));
                Save();
            };
            stack.Children.Add(keyboard);

            stack.Children.Add(Header("Keyboard control"));
            AddToggle(stack, "Backlight switch", state.TrayShowBacklightSwitch, v =>
            {
                state.TrayShowBacklightSwitch = v;
                Save();
            });
            AddToggle(stack, "Brightness", state.TrayShowBrightness, v =>
            {
                state.TrayShowBrightness = v;
                Save();
            });
            AddToggle(stack, "Effect speed", state.TrayShowSpeed, v =>
            {
                state.TrayShowSpeed = v;
                Save();
            });
            AddToggle(stack, "Recent effects", state.TrayShowRecent, v =>
            {
                state.TrayShowRecent = v;
                Save();
            });
            AddToggle(stack, "Favorite effects", state.TrayShowFavorite, v =>
            {
                state.TrayShowFavorite = v;
                Save();
            });
        }

        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            state.TrayShowLaptopPage = true;
            state.TrayShowKeyboardPage = true;
            state.TrayShowMonitorsPage = true;
            state.TrayLaptopOrder = DefaultLaptopOrder;
            state.TrayLaptopHidden = "";
            state.TrayKeyboardOrder = DefaultKeyboardOrder;
            state.TrayKeyboardHidden = "";
            state.TrayShowBacklightSwitch = true;
            state.TrayShowBrightness = true;
            state.TrayShowSpeed = true;
            state.TrayShowRecent = true;
            state.TrayShowFavorite = true;
            Save();
            Build();
        };

        Build();
        await dialog.ShowAsync();
    }

    private static TextBlock Header(string text, bool first = false) => new()
    {
        Text = text,
        FontSize = 14,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(12, first ? 0 : 16, 12, 4),
    };

    private static ToggleSwitch AddToggle(
        StackPanel host, string label, bool value, Action<bool> changed)
    {
        var grid = new Grid
        {
            ColumnSpacing = 12,
            Padding = new Thickness(12, 6, 12, 6),
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto) });

        var text = new TextBlock
        {
            Text = label,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var toggle = new ToggleSwitch
        {
            IsOn = value,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        toggle.Toggled += (_, _) => changed(toggle.IsOn);

        Grid.SetColumn(text, 0);
        Grid.SetColumn(toggle, 1);
        grid.Children.Add(text);
        grid.Children.Add(toggle);
        host.Children.Add(grid);
        return toggle;
    }

    private static List<TrayLayoutItem> BuildItems(
        string orderCsv, string hiddenCsv, (string Key, string Label)[] all)
    {
        var hidden = new HashSet<string>(
            StateStore.ParseKeys(hiddenCsv), StringComparer.OrdinalIgnoreCase);

        // Persisted order first (known keys only), then any new key appended so
        // a build that adds a section shows it without losing the user order.
        var keys = StateStore.ParseKeys(orderCsv)
            .Where(k => all.Any(a => a.Key.Equals(k, StringComparison.OrdinalIgnoreCase)))
            .Select(k => all.First(a => a.Key.Equals(k, StringComparison.OrdinalIgnoreCase)).Key)
            .ToList();
        foreach (var (key, _) in all)
        {
            if (!keys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                keys.Add(key);
            }
        }

        return keys
            .Select(k => new TrayLayoutItem(
                k,
                all.First(a => a.Key == k).Label,
                !hidden.Contains(k)))
            .ToList();
    }
}
