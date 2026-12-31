using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace LunaShot;

/// <summary>
/// Reads keys from Windows, not from the game's list: that list is cleared to keep a key from the game,
/// and key repeat would then look like new presses.
/// </summary>
public sealed unsafe class Hotkeys(IKeyState gameKeys)
{
    public static readonly int[] Choices =
    [
        .. Enumerable.Range((int)VirtualKey.F1, 12), (int)VirtualKey.BACK, (int)VirtualKey.INSERT, (int)VirtualKey.DELETE, (int)VirtualKey.HOME,
        (int)VirtualKey.END, (int)VirtualKey.PRIOR, (int)VirtualKey.NEXT, .. Enumerable.Range((int)VirtualKey.NUMPAD0, 10),
    ];

    private readonly HashSet<int> held = [];

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vk);

    private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>True on the frame the key goes down. Must be called every frame for each key in use.</summary>
    public bool Pressed(int id, int vk, bool ctrl, bool shift, bool keepFromGame)
    {
        var down = vk != 0 && !Framework.Instance()->WindowInactive && Down(vk) && Down((int)VirtualKey.CONTROL) == ctrl && Down((int)VirtualKey.SHIFT) == shift;
        var typing = ImGui.GetIO().WantTextInput || RaptureAtkModule.Instance()->IsTextInputActive();
        if (down && keepFromGame && !typing && gameKeys.IsVirtualKeyValid(vk)) gameKeys[vk] = false;
        if (!down) { this.held.Remove(id); return false; }
        return this.held.Add(id) && !typing;
    }

    public static string Name(int vk) => vk switch
    {
        0 => "None", 0x08 => "Backspace", 0x21 => "Page Up", 0x22 => "Page Down", >= 0x60 and <= 0x69 => $"Numpad {vk - 0x60}",
        _ => ((VirtualKey)vk).ToString() is var n && n.Length > 3 ? n[..1] + n[1..].ToLowerInvariant() : n,
    };
}
