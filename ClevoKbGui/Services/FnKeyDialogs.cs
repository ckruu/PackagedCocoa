using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClevoKbGui.Services;

/// <summary>
/// WinUI ContentDialog equivalents of the stock FnKey.exe modal dialogs
/// (spec-fnkey.md §1.4), keeping the stock texts from mtlanguage.ini [en-us]
/// and the FnKey.exe literals. Reusable by the Fn-event engine thread:
///
///   UserDiag (GPU switch):      ShowGpuSwitchRestartAsync → OK returns true;
///                               RestartComputer() runs `shutdown.exe -f -r -t 0`
///                               ONLY when the caller has an explicit OK.
///   WarningForm_TurnOff_NV:     ShowTurnOffNvAsync (Quiet+ dGPU confirmation)
///   WarningForm _powersaving:   ShowPowerSavingConfirmAsync (Power Saving dGPU
///                               confirmation — the CLEV-15 open question)
///   WarningForm FlexiCharger:   ShowFlexiChargerReminderAsync (Enable / No, Thanks.)
///   WarningForm _ReminderPermanently: ShowReminderPermanentlyAsync (Yes / No)
///   WarningForm battery temp:   ShowBatteryTempWarningAsync (Arg001 47)
/// </summary>
public static class FnKeyDialogs
{
    // Stock dialog title (UserDiag / WarningForm_TurnOff_NV / WarningForm Text).
    public const string DialogTitle = "Control Center";

    // mtlanguage.ini [en-us] + FnKey.exe literals.
    public const string MsgRestart = "You must restart your computer to apply the system changes. Do you want to restart the computer right now?";
    public const string PowerSavingMessage = "Applications using the Nvidia GPU will be shut down in Power Saving Mode. Switch to power saving mode?";
    public const string QuietPlusMessage = "Applications using the Nvidia GPU will be shut down in Quiet Mode. Switch to quiet mode?";
    public const string TurnOffNvNote1 = "Apps and external displays using the NVIDIA GPU will now run in Quiet mode.";
    public const string TurnOffNvNote2 = "You can choose the GPU settings below.";
    public const string TurnOffNvQuestion = "Are you sure you want to switch to Quiet mode?";
    // Stock literal reads "Run the NVIDA GPU" (typo); corrected to NVIDIA.
    public const string RunGpuLabel = "Run the NVIDIA GPU";
    public const string CloseGpuLabel = "Close the NVIDIA GPU";
    public const string FlexiChargerReminder = "It is recommended that you enable the FlexiCharger function to protect the battery.";
    public const string FlexiChargerNote = "FlexiCharger : To maintain your battery health, when the AC adapter is not unplugged, it will stop charging until the battery level drops to the specified level.";
    public const string FlexiChargerMessage = "We detect your AC adapter has not been unplugged for a while, will you enable the FlexiCharger function?";
    public const string ReminderPermanently = "Do you want to turn off this reminder permanently?";
    public const string DontRemindAgain = "Don't remind me again";
    // Stock FnKey.exe hard-codes the battery-temperature warning in Japanese
    // (WarningForm mode 4, Arg001 47: battery temp < 11 °C and AC < 81 %).
    public const string BatteryTempWarning = "\u30D0\u30C3\u30C6\u30EA\u30FC\u6E29\u5EA6\u4F4E\u4E0B\u3002 \u96FB\u6E90\u3092\u63A5\u7D9A\u3057\u3066\u304F\u3060\u3055\u3044\u3002";
    public const string BatteryTempWarningEnglish = "Battery temperature is low. Please connect the power adapter.";

    /// <summary>
    /// Stock UserDiag dialog: "You must restart your computer to apply the
    /// system changes. Do you want to restart the computer right now?" OK /
    /// Cancel. Returns true only on an explicit OK click; the caller decides
    /// whether to call <see cref="RestartComputer"/>.
    /// </summary>
    public static async Task<bool> ShowGpuSwitchRestartAsync(XamlRoot root, string? message = null)
    {
        if (root is null)
        {
            return false;
        }

        var body = new TextBlock
        {
            Text = message ?? MsgRestart,
            TextWrapping = TextWrapping.Wrap,
        };
        var dialog = new ContentDialog
        {
            Title = DialogTitle,
            Content = body,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var result = await dialog.ShowAsync();
        var confirmed = result == ContentDialogResult.Primary;
        App.Log($"fnkey dialog: UserDiag restart confirm -> {(confirmed ? "OK" : "Cancel")}");
        return confirmed;
    }

    /// <summary>
    /// Stock UserDiag OK action: `shutdown.exe -f -r -t 0`. Never call this
    /// without an explicit confirm click from <see cref="ShowGpuSwitchRestartAsync"/>.
    /// </summary>
    public static void RestartComputer()
    {
        App.Log("fnkey dialog: restart confirmed -> shutdown.exe -f -r -t 0");
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", "-f -r -t 0")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            App.Log("fnkey dialog: restart FAILED: " + ex.Message);
        }
    }

    /// <summary>
    /// Stock WarningForm `_powersaving_message` prompt with the
    /// WarningForm_TurnOff_NV NVIDIA-GPU choice (Run / Close, Close default
    /// like stock) used when entering Power Saving.
    /// </summary>
    public static Task<FnKeyDgpuDialogResult> ShowPowerSavingConfirmAsync(XamlRoot root, bool allowDontAsk = true) =>
        ShowDgpuConfirmCoreAsync(
            root,
            "power-saving",
            new[] { PowerSavingMessage },
            null,
            allowDontAsk);

    /// <summary>
    /// Stock WarningForm_TurnOff_NV dialog (`_QuitePlus_NVOFF1/2/3` + Run /
    /// Close NVIDIA GPU radios, Close checked by default) used when entering
    /// Quiet+ and available to the Fn-event engine.
    /// </summary>
    public static Task<FnKeyDgpuDialogResult> ShowTurnOffNvAsync(XamlRoot root, bool allowDontAsk = true) =>
        ShowDgpuConfirmCoreAsync(
            root,
            "quiet-plus",
            new[] { TurnOffNvNote1, TurnOffNvNote2 },
            TurnOffNvQuestion,
            allowDontAsk);

    private static async Task<FnKeyDgpuDialogResult> ShowDgpuConfirmCoreAsync(
        XamlRoot root,
        string variant,
        IReadOnlyList<string> lines,
        string? question,
        bool allowDontAsk)
    {
        if (root is null)
        {
            return new FnKeyDgpuDialogResult(false, true, false);
        }

        var panel = new StackPanel { Spacing = 10 };
        foreach (var line in lines)
        {
            panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
        }

        var runGpu = new RadioButton
        {
            Content = RunGpuLabel,
            GroupName = "FnKeyDgpuChoice",
        };
        var closeGpu = new RadioButton
        {
            Content = CloseGpuLabel,
            GroupName = "FnKeyDgpuChoice",
            IsChecked = true, // stock: BTN_CLOSE.Checked = true
        };
        panel.Children.Add(new StackPanel
        {
            Spacing = 2,
            Children = { runGpu, closeGpu },
        });

        if (!string.IsNullOrEmpty(question))
        {
            panel.Children.Add(new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap });
        }

        CheckBox? dontAsk = null;
        if (allowDontAsk)
        {
            dontAsk = new CheckBox
            {
                Content = DontRemindAgain,
                Margin = new Thickness(0, 4, 0, 0),
            };
            panel.Children.Add(dontAsk);
        }

        var dialog = new ContentDialog
        {
            Title = DialogTitle,
            Content = panel,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var result = await dialog.ShowAsync();
        var confirmed = result == ContentDialogResult.Primary;
        var close = closeGpu.IsChecked == true;
        var dont = dontAsk?.IsChecked == true;
        App.Log($"fnkey dialog: dGPU confirm ({variant}) -> {(confirmed ? "OK" : "Cancel")} choice={(close ? "close" : "run")} dontAsk={dont}");
        return new FnKeyDgpuDialogResult(confirmed, close, dont);
    }

    /// <summary>
    /// Stock WarningForm FlexiCharger reminder: "It is recommended that you
    /// enable the FlexiCharger function to protect the battery." + the
    /// FlexiCharger note; Enable / No, Thanks. Returns true for Enable.
    /// </summary>
    public static async Task<bool> ShowFlexiChargerReminderAsync(XamlRoot root)
    {
        if (root is null)
        {
            return false;
        }

        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = FlexiChargerReminder, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = FlexiChargerNote,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        });

        var dialog = new ContentDialog
        {
            Title = DialogTitle,
            Content = panel,
            PrimaryButtonText = "Enable",
            CloseButtonText = "No, Thanks.",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var result = await dialog.ShowAsync();
        var enable = result == ContentDialogResult.Primary;
        App.Log($"fnkey dialog: FlexiCharger reminder -> {(enable ? "Enable" : "No, Thanks.")}");
        return enable;
    }

    /// <summary>
    /// Stock WarningForm `_ReminderPermanently` follow-up: "Do you want to
    /// turn off this reminder permanently?" Yes / No. Returns true for Yes.
    /// </summary>
    public static async Task<bool> ShowReminderPermanentlyAsync(XamlRoot root)
    {
        if (root is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = DialogTitle,
            Content = new TextBlock { Text = ReminderPermanently, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = "Yes",
            CloseButtonText = "No",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = root,
        };
        var result = await dialog.ShowAsync();
        var yes = result == ContentDialogResult.Primary;
        App.Log($"fnkey dialog: reminder permanently -> {(yes ? "Yes" : "No")}");
        return yes;
    }

    /// <summary>
    /// Stock WarningForm battery-temperature alert (Arg001 47: battery temp
    /// below 11 °C while AC charge is under 81 %). The stock literal is
    /// Japanese; the English translation is shown beneath it.
    /// </summary>
    public static async Task ShowBatteryTempWarningAsync(XamlRoot root)
    {
        if (root is null)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = BatteryTempWarning, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock
        {
            Text = BatteryTempWarningEnglish,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        });

        var dialog = new ContentDialog
        {
            Title = DialogTitle,
            Content = panel,
            PrimaryButtonText = "OK",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = root,
        };
        await dialog.ShowAsync();
        App.Log("fnkey dialog: battery temperature warning shown");
    }
}
