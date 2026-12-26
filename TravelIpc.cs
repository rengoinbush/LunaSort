using System;
using System.Linq;
using System.Numerics;

namespace LunaSort;

/// <summary>
/// Calls into Lifestream (world travel, market board shortcut) and vnavmesh (walking). Both are optional:
/// when one isn't loaded, its calls answer "not available" and LunaSort falls back to doing it by hand.
/// Lifestream registers its IPC with ECommons EzIPC under "Lifestream.&lt;Method&gt;" (IPC/IPCProvider.cs);
/// vnavmesh under "vnavmesh.&lt;Name&gt;" (IPCProvider.cs). Only calls are made; no code from either is used.
/// </summary>
public static class Lifestream
{
    private const string P = "Lifestream.";

    public static bool IsAvailable() => Loaded("Lifestream") && Try(() => { IsBusy(); return true; });

    public static bool IsBusy() =>
        Plugin.PluginInterface.GetIpcSubscriber<bool>(P + "IsBusy").InvokeFunc();

    /// <summary>Same as typing "/li &lt;arguments&gt;" (for example "Twintania mb").</summary>
    public static void Command(string arguments) =>
        Plugin.PluginInterface.GetIpcSubscriber<string, object>(P + "ExecuteCommand").InvokeAction(arguments);

    public static bool ChangeWorld(uint worldId) =>
        Plugin.PluginInterface.GetIpcSubscriber<uint, bool>(P + "ChangeWorldById").InvokeFunc(worldId);

    public static void Abort()
    {
        try { Plugin.PluginInterface.GetIpcSubscriber<object>(P + "Abort").InvokeAction(); }
        catch { /* not loaded */ }
    }

    internal static bool Loaded(string internalName) =>
        Plugin.PluginInterface.InstalledPlugins.Any(p => p.InternalName == internalName && p.IsLoaded);

    internal static bool Try(Func<bool> f)
    {
        try { return f(); }
        catch { return false; }
    }
}

public static class Vnavmesh
{
    private const string P = "vnavmesh.";

    public static bool IsAvailable() => Lifestream.Loaded("vnavmesh") && Lifestream.Try(() => { IsReady(); return true; });

    public static bool IsReady() => Plugin.PluginInterface.GetIpcSubscriber<bool>(P + "Nav.IsReady").InvokeFunc();

    /// <summary>Map build progress: below 0 when nothing is building.</summary>
    public static float BuildProgress() =>
        Plugin.PluginInterface.GetIpcSubscriber<float>(P + "Nav.BuildProgress").InvokeFunc();

    /// <summary>Ready means: a map is loaded and nothing is being built.</summary>
    public static bool IsFullyReady()
    {
        try { return IsReady() && BuildProgress() < 0; }
        catch { return false; }
    }

    public static bool PathfindBusy() =>
        Lifestream.Try(() => Plugin.PluginInterface.GetIpcSubscriber<bool>(P + "SimpleMove.PathfindInProgress").InvokeFunc());

    public static int Waypoints()
    {
        try { return Plugin.PluginInterface.GetIpcSubscriber<int>(P + "Path.NumWaypoints").InvokeFunc(); }
        catch { return -1; }
    }

    public static bool MoveCloseTo(Vector3 dest, float range) =>
        Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>(P + "SimpleMove.PathfindAndMoveCloseTo").InvokeFunc(dest, false, range);

    public static bool IsMoving() =>
        Lifestream.Try(() => Plugin.PluginInterface.GetIpcSubscriber<bool>(P + "Path.IsRunning").InvokeFunc()
                             || Plugin.PluginInterface.GetIpcSubscriber<bool>(P + "SimpleMove.PathfindInProgress").InvokeFunc());

    public static void Stop()
    {
        try { Plugin.PluginInterface.GetIpcSubscriber<object>(P + "Path.Stop").InvokeAction(); }
        catch { /* not loaded */ }
    }
}
