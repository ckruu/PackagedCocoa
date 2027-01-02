using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ClevoKbGui.Services;

/// <summary>Action type a Flexikey profile can assign to a key (CC40 Flexikey
/// Action tabs: Express Key | Express Text | Disable).</summary>
public enum FlexikeyActionType
{
    None,
    ExpressKey,
    ExpressText,
    Disable,
}

/// <summary>One key assignment inside a Flexikey profile.</summary>
public sealed class FlexikeyAssignment
{
    public string KeyId { get; set; } = "";
    public string KeyLabel { get; set; } = "";
    public FlexikeyActionType ActionType { get; set; } = FlexikeyActionType.ExpressKey;

    /// <summary>Express Key target (KeyId + label of the key it should send).</summary>
    public string TargetKeyId { get; set; } = "";
    public string TargetKeyLabel { get; set; } = "";

    /// <summary>Express Text payload.</summary>
    public string Text { get; set; } = "";

    public FlexikeyAssignment Clone() => new()
    {
        KeyId = KeyId,
        KeyLabel = KeyLabel,
        ActionType = ActionType,
        TargetKeyId = TargetKeyId,
        TargetKeyLabel = TargetKeyLabel,
        Text = Text,
    };

    public string TypeLabel => ActionType switch
    {
        FlexikeyActionType.ExpressKey => "Express Key",
        FlexikeyActionType.ExpressText => "Express Text",
        FlexikeyActionType.Disable => "Disable",
        _ => "Unassigned",
    };

    public string ValueLabel => ActionType switch
    {
        FlexikeyActionType.ExpressKey => "\u2192 " + (string.IsNullOrEmpty(TargetKeyLabel) ? "\u2014" : TargetKeyLabel),
        FlexikeyActionType.ExpressText => "\u201C" + Text + "\u201D",
        FlexikeyActionType.Disable => "Key press ignored",
        _ => "Unassigned",
    };
}

/// <summary>One Flexikey keyboard profile (CC40: Profile0, Profile1, ...).</summary>
public sealed class FlexikeyProfile
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<FlexikeyAssignment> Assignments { get; } = new();

    public FlexikeyAssignment? Find(string keyId) =>
        Assignments.FirstOrDefault(a => a.KeyId == keyId);

    public void Upsert(FlexikeyAssignment assignment)
    {
        var index = Assignments.FindIndex(a => a.KeyId == assignment.KeyId);
        if (index >= 0)
        {
            Assignments[index] = assignment;
        }
        else
        {
            Assignments.Add(assignment);
        }
    }

    public bool Remove(string keyId)
    {
        var index = Assignments.FindIndex(a => a.KeyId == keyId);
        if (index < 0)
        {
            return false;
        }

        Assignments.RemoveAt(index);
        return true;
    }
}

/// <summary>Per-key press counter shown by the Statistics view.</summary>
public sealed class FlexikeyKeyStat
{
    public string KeyId { get; set; } = "";
    public string KeyLabel { get; set; } = "";
    public int PressCount { get; set; }
}

/// <summary>One recorded mouse macro (Mouse Macro view).</summary>
public sealed class FlexikeyMouseMacro
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Duration { get; set; } = "";
}

/// <summary>Complete Flexikey state rendered by the page.</summary>
public sealed class FlexikeyState
{
    public bool Enabled { get; set; }
    public string ActiveProfileId { get; set; } = "";
    public List<FlexikeyProfile> Profiles { get; } = new();
    public List<FlexikeyKeyStat> KeyStats { get; } = new();
    public List<FlexikeyMouseMacro> MouseMacros { get; } = new();

    public FlexikeyProfile? ActiveProfile =>
        Profiles.FirstOrDefault(p => p.Id == ActiveProfileId) ?? Profiles.FirstOrDefault();
}

/// <summary>
/// Wave 1 placeholder data source for the Flexikey page shell. Every member is
/// an in-memory stub backed by <see cref="CreatePlaceholderState"/>; Wave 2
/// replaces the bodies with the real Flexikey engine (CC40 profile storage +
/// perkeyhook / perkey_api / Windowshook integration, the EC/FnKey enable flag,
/// per-key statistics and mouse-macro capture) without touching the page
/// layout, because the page only talks to this class and re-renders from
/// <see cref="State"/>.
/// </summary>
public sealed class FlexikeyService
{
    public FlexikeyState State { get; }

    public FlexikeyService()
    {
        State = CreatePlaceholderState();
    }

    // TODO(Wave 2): load the real profiles / statistics / mouse macros (CC40
    // Flexikey store + engine readback) instead of the sample data below.
    public static FlexikeyState CreatePlaceholderState()
    {
        var state = new FlexikeyState
        {
            Enabled = true,
            ActiveProfileId = "profile0",
        };

        var profile1 = new FlexikeyProfile { Id = "profile1", Name = "Profile1" };
        profile1.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k44", KeyLabel = "Y", ActionType = FlexikeyActionType.ExpressKey,
            TargetKeyId = "k73", TargetKeyLabel = "Z",
        });
        profile1.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k14", KeyLabel = "Ins", ActionType = FlexikeyActionType.ExpressKey,
            TargetKeyId = "k15", TargetKeyLabel = "Del",
        });

        var profile0 = new FlexikeyProfile { Id = "profile0", Name = "Profile0" };
        profile0.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k56", KeyLabel = "Caps Lock", ActionType = FlexikeyActionType.Disable,
        });
        profile0.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k20", KeyLabel = "`", ActionType = FlexikeyActionType.ExpressText,
            Text = "hello@packagedcocoa.dev",
        });
        profile0.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k73", KeyLabel = "Z", ActionType = FlexikeyActionType.ExpressKey,
            TargetKeyId = "k44", TargetKeyLabel = "Y",
        });
        profile0.Assignments.Add(new FlexikeyAssignment
        {
            KeyId = "k1", KeyLabel = "F1", ActionType = FlexikeyActionType.ExpressText,
            Text = "Thanks for using PackagedCocoa!",
        });

        state.Profiles.Add(profile1);
        state.Profiles.Add(profile0);

        state.KeyStats.AddRange(new[]
        {
            new FlexikeyKeyStat { KeyId = "k92", KeyLabel = "Space", PressCount = 1842 },
            new FlexikeyKeyStat { KeyId = "k41", KeyLabel = "E", PressCount = 1104 },
            new FlexikeyKeyStat { KeyId = "k57", KeyLabel = "A", PressCount = 986 },
            new FlexikeyKeyStat { KeyId = "k33", KeyLabel = "Backspace", PressCount = 742 },
            new FlexikeyKeyStat { KeyId = "k43", KeyLabel = "T", PressCount = 655 },
            new FlexikeyKeyStat { KeyId = "k68", KeyLabel = "Enter", PressCount = 521 },
            new FlexikeyKeyStat { KeyId = "k58", KeyLabel = "S", PressCount = 498 },
            new FlexikeyKeyStat { KeyId = "k47", KeyLabel = "O", PressCount = 471 },
            new FlexikeyKeyStat { KeyId = "k78", KeyLabel = "N", PressCount = 452 },
            new FlexikeyKeyStat { KeyId = "k42", KeyLabel = "R", PressCount = 440 },
            new FlexikeyKeyStat { KeyId = "k46", KeyLabel = "I", PressCount = 438 },
            new FlexikeyKeyStat { KeyId = "k65", KeyLabel = "L", PressCount = 390 },
        });

        state.MouseMacros.AddRange(new[]
        {
            new FlexikeyMouseMacro
            {
                Id = "m1", Name = "Copy & paste", Summary = "Right click \u00B7 Copy \u00B7 Paste", Duration = "0:04",
            },
            new FlexikeyMouseMacro
            {
                Id = "m2", Name = "Navigate back", Summary = "Side button 4", Duration = "0:01",
            },
        });

        return state;
    }

    // TODO(Wave 2): send the enable/disable command to the Flexikey engine
    // (EC + hook process) and verify the readback; also mirror the Fn+Backspace
    // toggle state.
    public void SetEnabled(bool enabled)
    {
        State.Enabled = enabled;
    }

    // TODO(Wave 2): persist the assignment to the active profile store and push
    // it to the key-hook engine.
    public void SaveAssignment(string profileId, FlexikeyAssignment assignment)
    {
        var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
        profile?.Upsert(assignment);
    }

    // TODO(Wave 2): remove the assignment from the profile store and the hook engine.
    public bool RemoveAssignment(string profileId, string keyId)
    {
        var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
        return profile?.Remove(keyId) ?? false;
    }

    // TODO(Wave 2): create the profile in the real Flexikey store.
    public FlexikeyProfile AddProfile(string name)
    {
        var profile = new FlexikeyProfile
        {
            Id = "profile" + Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = name,
        };
        State.Profiles.Add(profile);
        State.ActiveProfileId = profile.Id;
        return profile;
    }

    // TODO(Wave 2): rename in the real Flexikey store.
    public void RenameProfile(string profileId, string name)
    {
        var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is not null)
        {
            profile.Name = name;
        }
    }

    // TODO(Wave 2): delete from the real Flexikey store.
    public bool RemoveProfile(string profileId)
    {
        if (State.Profiles.Count <= 1)
        {
            return false;
        }

        var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is null)
        {
            return false;
        }

        State.Profiles.Remove(profile);
        if (State.ActiveProfileId == profileId)
        {
            State.ActiveProfileId = State.Profiles[0].Id;
        }
        return true;
    }

    // TODO(Wave 2): read/reset the real per-key counters from the hook engine.
    public void ResetStatistics()
    {
        foreach (var stat in State.KeyStats)
        {
            stat.PressCount = 0;
        }
    }

    // TODO(Wave 2): start real mouse capture/recording and playback.
    public FlexikeyMouseMacro AddPlaceholderMouseMacro()
    {
        var macro = new FlexikeyMouseMacro
        {
            Id = "m" + Guid.NewGuid().ToString("N").Substring(0, 8),
            Name = "New macro " + (State.MouseMacros.Count + 1),
            Summary = "Left click \u00B7 Recorded sequence",
            Duration = "0:02",
        };
        State.MouseMacros.Add(macro);
        return macro;
    }

    // TODO(Wave 2): delete from the real mouse-macro store.
    public bool DeleteMouseMacro(string id)
    {
        var macro = State.MouseMacros.FirstOrDefault(m => m.Id == id);
        return macro is not null && State.MouseMacros.Remove(macro);
    }

    // TODO(Wave 2): export/import the real profile store through FileDialogService.
    public string ExportProfileJson(string profileId)
    {
        var profile = State.Profiles.FirstOrDefault(p => p.Id == profileId);
        return JsonSerializer.Serialize(profile ?? new FlexikeyProfile(), new JsonSerializerOptions { WriteIndented = true });
    }
}
