using System.Text;
using System.Xml;
using ClevoKbGui.Controls;

namespace ClevoKbGui.Services;

/// <summary>
/// CC40-compatible Flexikey XML reader/writer (spec-managed.md §4.1).
/// PackagedCocoa keeps its own store at %LOCALAPPDATA%\ClevoKb\flexikey.xml and
/// never reads or writes CC40's C:\ComboKey\profile.xml; the file format is
/// identical (<c>&lt;root Active&gt;</c> → <c>&lt;Profile_n&gt;</c> →
/// <c>&lt;Set_n&gt;</c> → <c>&lt;Index_n&gt;</c> / <c>&lt;StartKey&gt;</c> /
/// <c>&lt;Text&gt;</c> / <c>&lt;SendKey&gt;</c>) so profiles import/export
/// with CC40 unchanged. Recorded mouse macros (a PackagedCocoa extension) live
/// in a sidecar flexikey-macros.xml; a mouse button bound to a recorded macro
/// carries an extra RecordedMacro attribute on its Set element, which CC40
/// ignores.
/// </summary>
internal static class FlexikeyXml
{
    public const int MaxProfiles = 12;
    public const string LoadFailMessage = "The format is not correct in this profile!";
    public const string MaxProfilesMessage = "The maximum number of profiles is 12.";

    public static bool TryLoadProfiles(string path, out List<FlexikeyProfile> profiles, out string error)
    {
        profiles = new List<FlexikeyProfile>();
        if (!File.Exists(path))
        {
            error = "Flexikey XML not found.";
            return false;
        }

        try
        {
            return TryParseProfiles(File.ReadAllText(path, Encoding.UTF8), out profiles, out error);
        }
        catch (Exception ex)
        {
            error = "Flexikey load XML file error: " + ex.Message;
            return false;
        }
    }

    public static bool TryParseProfiles(string xml, out List<FlexikeyProfile> profiles, out string error)
    {
        profiles = new List<FlexikeyProfile>();
        error = "";
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);
            var roots = doc.SelectNodes("root");
            if (roots is null || roots.Count == 0)
            {
                error = LoadFailMessage;
                return false;
            }

            var index = 0;
            foreach (XmlNode node in roots[0]!.ChildNodes)
            {
                if (node is not XmlElement profileElement)
                {
                    continue;
                }

                var profile = new FlexikeyProfile
                {
                    Id = "profile" + index,
                    Name = Attr(profileElement, "Name") ?? "",
                    IsSelected = ParseBool(Attr(profileElement, "IsSelected")),
                    CurrentDevice = ParseInt(Attr(profileElement, "CurrentDevice"), 0),
                    IsKbEnable = ParseBool(Attr(profileElement, "IsKbEnable")),
                    IsMouseEnable = ParseBool(Attr(profileElement, "IsMouseEnable")),
                    IconPath = Attr(profileElement, "Icon") ?? "",
                };
                if (profile.Name.Length == 0)
                {
                    profile.Name = "Profile" + index;
                }

                foreach (XmlNode setNode in profileElement.ChildNodes)
                {
                    if (setNode is not XmlElement set || !set.Name.Contains("Set_", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var action = (FlexikeyActionType)ParseInt(Attr(set, "Action"), 0);
                    if (action == FlexikeyActionType.None)
                    {
                        continue;
                    }

                    var assignment = new FlexikeyAssignment
                    {
                        ActionType = action,
                        Device = ParseInt(Attr(set, "Device"), 1) == 2 ? FlexikeyDeviceType.Mouse : FlexikeyDeviceType.Keyboard,
                        KeyCode = ParseInt(Attr(set, "KeyCode"), 0),
                        KeyDisplay = Attr(set, "KeyDisplay") ?? "",
                        Tip = Attr(set, "Tip") ?? "",
                        CheckBoxName = Attr(set, "CheckBoxName") ?? "",
                        IsKeypressDelay = ParseBool(Attr(set, "IsKeypressDelay")),
                        RecordedMacroId = Attr(set, "RecordedMacro") ?? "",
                    };
                    var uiName = Attr(set, "UiName") ?? "";

                    if (assignment.Device == FlexikeyDeviceType.Mouse)
                    {
                        if (!IsMouseButtonCode(assignment.KeyCode))
                        {
                            assignment.KeyCode = FlexikeyMouse.CodeForCheckBox(assignment.CheckBoxName);
                        }
                        if (assignment.KeyCode == 0)
                        {
                            continue;
                        }
                        assignment.KeyId = FlexikeyMouse.KeyIdFor(assignment.KeyCode);
                        assignment.KeyLabel = uiName.Length > 0 ? uiName : FlexikeyMouse.NameFor(assignment.KeyCode);
                        assignment.KeyDisplay = assignment.KeyDisplay.Length > 0 ? assignment.KeyDisplay : assignment.KeyLabel;
                        assignment.CheckBoxName = assignment.CheckBoxName.Length > 0 ? assignment.CheckBoxName : FlexikeyMouse.CheckBoxFor(assignment.KeyCode);
                    }
                    else
                    {
                        if (assignment.KeyCode == 0)
                        {
                            continue;
                        }
                        var info = FlexikeyKeyCatalog.FindByScanCode(assignment.KeyCode);
                        assignment.KeyId = info?.Id ?? "s" + assignment.KeyCode;
                        assignment.KeyLabel = uiName.Length > 0 ? uiName : FlexikeyKeyCatalog.LabelForScanCode(assignment.KeyCode);
                        assignment.KeyDisplay = assignment.KeyDisplay.Length > 0 ? assignment.KeyDisplay : assignment.KeyLabel;
                        assignment.CheckBoxName = assignment.CheckBoxName.Length > 0 ? assignment.CheckBoxName : "CB_keyCode_" + assignment.KeyCode;
                    }

                    foreach (XmlNode childNode in set.ChildNodes)
                    {
                        if (childNode is not XmlElement child)
                        {
                            continue;
                        }

                        switch (action)
                        {
                            case FlexikeyActionType.ExpressKey:
                                if (child.Name.Contains("Index", StringComparison.Ordinal))
                                {
                                    assignment.MacroKey.Add(ReadMacroStep(child, withGroup: true));
                                }
                                break;
                            case FlexikeyActionType.LaunchApp:
                                if (child.Name.Contains("Index", StringComparison.Ordinal))
                                {
                                    assignment.AppPath = Attr(child, "AppPath") ?? "";
                                    assignment.AppEventId = ParseInt(Attr(child, "AppEventId"), 0);
                                }
                                break;
                            case FlexikeyActionType.ExpressText:
                                if (child.Name.Contains("StartKey", StringComparison.Ordinal))
                                {
                                    assignment.StartKey.Add(ReadMacroStep(child, withGroup: false));
                                }
                                else if (child.Name.Contains("SendKey", StringComparison.Ordinal))
                                {
                                    assignment.SendKey.Add(ReadMacroStep(child, withGroup: false));
                                }
                                else if (child.Name.Contains("Text", StringComparison.Ordinal))
                                {
                                    assignment.Text = Attr(child, "TextContent") ?? "";
                                }
                                break;
                        }
                    }

                    if (action == FlexikeyActionType.ExpressKey)
                    {
                        // Trim CC40's two default zero entries that Express Text writes for empty start/send lists.
                        RemoveZeroSteps(assignment.StartKey);
                        RemoveZeroSteps(assignment.SendKey);
                        DeriveTargetKey(assignment);
                    }
                    else if (action == FlexikeyActionType.ExpressText)
                    {
                        RemoveZeroSteps(assignment.StartKey);
                        RemoveZeroSteps(assignment.SendKey);
                    }

                    profile.Assignments.Add(assignment);
                }

                profiles.Add(profile);
                index++;
            }

            if (profiles.Count == 0)
            {
                error = LoadFailMessage;
                return false;
            }

            return true;
        }
        catch
        {
            error = LoadFailMessage;
            return false;
        }
    }

    private static void RemoveZeroSteps(List<FlexikeyMacroStep> steps)
    {
        steps.RemoveAll(s => s.ScanCode == 0);
    }

    /// <summary>Reconstructs the single-target-key convenience fields from a
    /// 2-step make/break macro (so a target key imported from CC40 shows its
    /// key name in the editor; multi-key macros keep their steps).</summary>
    private static void DeriveTargetKey(FlexikeyAssignment assignment)
    {
        assignment.TargetKeyId = "";
        assignment.TargetKeyLabel = "";
        if (assignment.MacroKey.Count == 0)
        {
            return;
        }

        var first = assignment.MacroKey[0];
        var info = FlexikeyKeyCatalog.FindByScanCode(first.ScanCode);
        if (info is null)
        {
            return;
        }

        var simple = assignment.MacroKey.Count == 2
            && assignment.MacroKey[1].ScanCode == first.ScanCode
            && first.MakeBreak == FlexikeyMakeBreak.KeyMake
            && assignment.MacroKey[1].MakeBreak == FlexikeyMakeBreak.KeyBreak;
        if (simple)
        {
            assignment.TargetKeyId = info.Id;
            assignment.TargetKeyLabel = info.Name;
        }
        else
        {
            assignment.TargetKeyLabel = info.Name + " \u2026";
        }
    }

    private static FlexikeyMacroStep ReadMacroStep(XmlElement element, bool withGroup)
    {
        var step = new FlexikeyMacroStep
        {
            ScanCode = ParseInt(Attr(element, "KeyCode"), 0),
            MakeBreak = Attr(element, "KeyMakeBreak") == "KeyBreak" ? FlexikeyMakeBreak.KeyBreak : FlexikeyMakeBreak.KeyMake,
            DelayMs = ParseInt(Attr(element, "KeyDelay"), 0),
            KeyDisplay = Attr(element, "KeyDisplay") ?? "",
        };
        if (withGroup)
        {
            step.Group = ParseInt(Attr(element, "KeysGroup"), 0);
        }
        return step;
    }

    public static void SaveProfiles(string path, IReadOnlyList<FlexikeyProfile> profiles)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, BuildXml(profiles), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    public static string BuildXml(IReadOnlyList<FlexikeyProfile> profiles)
    {
        var doc = new XmlDocument();
        doc.AppendChild(doc.CreateXmlDeclaration("1.0", "UTF-8", "yes"));
        var root = doc.CreateElement("root");
        doc.AppendChild(root);

        var activeIndex = 0;
        for (var i = 0; i < profiles.Count; i++)
        {
            if (profiles[i].IsSelected)
            {
                activeIndex = i;
                break;
            }
        }
        root.SetAttribute("Active", activeIndex.ToString());

        for (var i = 0; i < profiles.Count; i++)
        {
            var profile = profiles[i];
            var profileElement = doc.CreateElement("Profile_" + i);
            profileElement.SetAttribute("Name", profile.Name);
            profileElement.SetAttribute("IsSelected", (i == activeIndex ? 1 : 0).ToString());
            profileElement.SetAttribute("CurrentDevice", profile.CurrentDevice.ToString());
            profileElement.SetAttribute("IsKbEnable", profile.IsKbEnable ? "1" : "0");
            profileElement.SetAttribute("IsMouseEnable", profile.IsMouseEnable ? "1" : "0");
            profileElement.SetAttribute("Icon", profile.IconPath ?? "");
            root.AppendChild(profileElement);

            var setIndex = 0;
            foreach (var assignment in profile.Assignments)
            {
                if (assignment.ActionType == FlexikeyActionType.None)
                {
                    continue;
                }

                setIndex++;
                var set = doc.CreateElement("Set_" + setIndex);
                set.SetAttribute("Device", ((int)assignment.Device).ToString());
                set.SetAttribute("KeyCode", assignment.KeyCode.ToString());
                set.SetAttribute("UiName", assignment.KeyLabel ?? "");
                set.SetAttribute("KeyDisplay", assignment.KeyDisplay ?? assignment.KeyLabel ?? "");
                set.SetAttribute("Action", ((int)assignment.ActionType).ToString());
                set.SetAttribute("IsKeypressDelay", assignment.IsKeypressDelay ? "1" : "0");
                set.SetAttribute("Tip", assignment.Tip ?? "");
                set.SetAttribute("CheckBoxName", assignment.CheckBoxName ?? "");
                if (assignment.ActionType == FlexikeyActionType.ExpressKey && !string.IsNullOrEmpty(assignment.RecordedMacroId))
                {
                    set.SetAttribute("RecordedMacro", assignment.RecordedMacroId);
                }
                profileElement.AppendChild(set);

                switch (assignment.ActionType)
                {
                    case FlexikeyActionType.ExpressKey:
                        if (string.IsNullOrEmpty(assignment.RecordedMacroId))
                        {
                            var k = 0;
                            foreach (var step in assignment.MacroKey)
                            {
                                var index = doc.CreateElement("Index_" + k);
                                index.SetAttribute("KeyCode", step.ScanCode.ToString());
                                index.SetAttribute("KeysGroup", step.Group.ToString());
                                index.SetAttribute("KeyMakeBreak", step.MakeBreak == FlexikeyMakeBreak.KeyBreak ? "KeyBreak" : "KeyMake");
                                index.SetAttribute("KeyDelay", step.DelayMs.ToString());
                                index.SetAttribute("KeyDisplay", step.KeyDisplay ?? "");
                                set.AppendChild(index);
                                k++;
                            }
                        }
                        break;

                    case FlexikeyActionType.LaunchApp:
                    {
                        var index = doc.CreateElement("Index_0");
                        index.SetAttribute("AppPath", assignment.AppPath ?? "");
                        index.SetAttribute("AppEventId", assignment.AppEventId.ToString());
                        set.AppendChild(index);
                        break;
                    }

                    case FlexikeyActionType.ExpressText:
                        WriteTextKeys(doc, set, "StartKey", assignment.StartKey);
                        var text = doc.CreateElement("Text");
                        text.SetAttribute("TextContent", assignment.Text ?? "");
                        set.AppendChild(text);
                        WriteTextKeys(doc, set, "SendKey", assignment.SendKey);
                        break;
                }
            }
        }

        return doc.OuterXml;
    }

    private static void WriteTextKeys(XmlDocument doc, XmlElement set, string elementName, List<FlexikeyMacroStep> steps)
    {
        if (steps.Count == 0)
        {
            // CC40 always writes the two default entries (KeyCode 0, make then break).
            var make = doc.CreateElement(elementName);
            make.SetAttribute("KeyCode", "0");
            make.SetAttribute("KeyMakeBreak", "KeyMake");
            make.SetAttribute("KeyDelay", "0");
            make.SetAttribute("KeyDisplay", "");
            set.AppendChild(make);
            var brk = doc.CreateElement(elementName);
            brk.SetAttribute("KeyCode", "0");
            brk.SetAttribute("KeyMakeBreak", "KeyBreak");
            brk.SetAttribute("KeyDelay", "0");
            brk.SetAttribute("KeyDisplay", "");
            set.AppendChild(brk);
            return;
        }

        foreach (var step in steps)
        {
            var element = doc.CreateElement(elementName);
            element.SetAttribute("KeyCode", step.ScanCode.ToString());
            element.SetAttribute("KeyMakeBreak", step.MakeBreak == FlexikeyMakeBreak.KeyBreak ? "KeyBreak" : "KeyMake");
            element.SetAttribute("KeyDelay", step.DelayMs.ToString());
            element.SetAttribute("KeyDisplay", step.KeyDisplay ?? "");
            set.AppendChild(element);
        }
    }

    public static List<FlexikeyMouseMacro> LoadMacros(string path)
    {
        var list = new List<FlexikeyMouseMacro>();
        try
        {
            if (!File.Exists(path))
            {
                return list;
            }

            var doc = new XmlDocument();
            doc.Load(path);
            var macros = doc.SelectNodes("/FlexikeyMouseMacros/Macro");
            if (macros is null)
            {
                return list;
            }

            foreach (XmlNode node in macros)
            {
                if (node is not XmlElement element)
                {
                    continue;
                }

                var macro = new FlexikeyMouseMacro
                {
                    Id = Attr(element, "Id") ?? "",
                    Name = Attr(element, "Name") ?? "Mouse macro",
                    DurationMs = ParseInt(Attr(element, "DurationMs"), 0),
                };
                foreach (XmlNode stepNode in element.ChildNodes)
                {
                    if (stepNode is not XmlElement step)
                    {
                        continue;
                    }
                    var button = ParseInt(Attr(step, "Button"), 0);
                    if (!IsMouseButtonCode(button))
                    {
                        continue;
                    }
                    macro.Steps.Add(new FlexikeyMouseStep
                    {
                        Button = button,
                        IsMake = ParseBool(Attr(step, "Make")),
                        DelayMs = ParseInt(Attr(step, "Delay"), 0),
                    });
                }
                if (macro.Id.Length > 0 && macro.Steps.Count > 0)
                {
                    list.Add(macro);
                }
            }
        }
        catch
        {
            // A damaged sidecar must never block the profiles; recorded macros are local.
        }
        return list;
    }

    public static void SaveMacros(string path, IReadOnlyList<FlexikeyMouseMacro> macros)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var doc = new XmlDocument();
        doc.AppendChild(doc.CreateXmlDeclaration("1.0", "UTF-8", "yes"));
        var root = doc.CreateElement("FlexikeyMouseMacros");
        root.SetAttribute("Version", "1");
        doc.AppendChild(root);
        foreach (var macro in macros)
        {
            var element = doc.CreateElement("Macro");
            element.SetAttribute("Id", macro.Id);
            element.SetAttribute("Name", macro.Name);
            element.SetAttribute("DurationMs", macro.DurationMs.ToString());
            foreach (var step in macro.Steps)
            {
                var stepElement = doc.CreateElement("Step");
                stepElement.SetAttribute("Button", step.Button.ToString());
                stepElement.SetAttribute("Make", step.IsMake ? "1" : "0");
                stepElement.SetAttribute("Delay", step.DelayMs.ToString());
                element.AppendChild(stepElement);
            }
            root.AppendChild(element);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, doc.OuterXml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    private static bool IsMouseButtonCode(int code) =>
        code == FlexikeyMouse.Left || code == FlexikeyMouse.Right || code == FlexikeyMouse.Middle
        || code == FlexikeyMouse.Backward || code == FlexikeyMouse.Forward;

    private static string? Attr(XmlElement element, string name) => element.GetAttribute(name) is { Length: > 0 } value ? value : (element.HasAttribute(name) ? "" : null);

    private static bool ParseBool(string? value) => value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static int ParseInt(string? value, int fallback) => int.TryParse(value, out var parsed) ? parsed : fallback;
}
