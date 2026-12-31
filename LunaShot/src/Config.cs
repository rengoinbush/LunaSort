using Dalamud.Configuration;

namespace LunaShot;

public sealed class Config : IPluginConfiguration
{
    public int Version { get; set; } = 2;
    public int ShortSide { get; set; } = 2160;
    public bool HideUi { get; set; } = true;
    public int SettleFrames { get; set; } = 60;
    public bool AllowOverLimit { get; set; }

    /// <summary>Takes a shot: at once while the upscale is on, otherwise the full automatic run.</summary>
    public int HotkeyVk { get; set; }
    public bool HotkeyCtrl { get; set; }
    public bool HotkeyShift { get; set; }

    /// <summary>Switches the upscale on and off.</summary>
    public int ToggleVk { get; set; }
    public bool ToggleCtrl { get; set; }
    public bool ToggleShift { get; set; }

    /// <summary>Only does something while the upscale is on.</summary>
    public int ReturnVk { get; set; } = 0x08; // Backspace
}
