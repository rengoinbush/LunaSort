using System;
using System.Collections.Generic;

namespace LunaSort;

/// <summary>
/// Read-only calls into AutoRetainer. AutoRetainer registers these with ECommons EzIPC under the
/// prefix "AutoRetainer.PluginState" (IPC_PluginState.cs), so the names are "AutoRetainer.PluginState.&lt;Method&gt;".
/// When AutoRetainer isn't loaded every call answers "not busy" / "not protected".
/// </summary>
public static class AutoRetainerIpc
{
    private const string Prefix = "AutoRetainer.PluginState.";

    // Protected-item answers are cached for one run, so the list is asked once per item.
    private static readonly Dictionary<uint, bool> ProtectedCache = new();

    public static void ResetCache() => ProtectedCache.Clear();

    /// <summary>True when AutoRetainer answers over IPC.</summary>
    public static bool IsAvailable()
    {
        try
        {
            Plugin.PluginInterface.GetIpcSubscriber<bool>(Prefix + "IsBusy").InvokeFunc();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsBusy()
    {
        try
        {
            return Plugin.PluginInterface.GetIpcSubscriber<bool>(Prefix + "IsBusy").InvokeFunc();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether the item is on AutoRetainer's protect list (inventory management settings).</summary>
    public static bool IsItemProtected(uint itemId)
    {
        if (ProtectedCache.TryGetValue(itemId, out var p)) return p;
        try
        {
            p = Plugin.PluginInterface.GetIpcSubscriber<uint, bool>(Prefix + "IsItemProtected").InvokeFunc(itemId);
        }
        catch (Exception)
        {
            p = false;
        }
        ProtectedCache[itemId] = p;
        return p;
    }
}
