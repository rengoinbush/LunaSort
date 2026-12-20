using System;
using System.IO;
using System.Linq;

namespace LunaSort;

/// <summary>
/// One text file per run in the plugin's config folder
/// (%AppData%\XIVLauncher\pluginConfigs\LunaSort\runs\), mirrored to the Dalamud log (/xllog).
/// Only written while a run is active.
/// </summary>
public sealed class RunLog : IDisposable
{
    private const int KeepFiles = 30;
    private readonly StreamWriter? writer;

    public string? FilePath { get; }

    public RunLog()
    {
        try
        {
            var dir = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName, "runs");
            Directory.CreateDirectory(dir);
            FilePath = Path.Combine(dir, $"run-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            writer = new StreamWriter(FilePath, append: false) { AutoFlush = true };
            Prune(dir);
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, "[LunaSort] Could not create the run log file; logging to /xllog only.");
        }
    }

    public void Info(string message) => Write("INF", message);
    public void Warn(string message) => Write("WRN", message);
    public void Error(string message) => Write("ERR", message);

    private void Write(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} | {level} | {message}";
        try { writer?.WriteLine(line); } catch { /* never let logging break a run */ }
        switch (level)
        {
            case "ERR": Plugin.Log.Error($"[LunaSort] {message}"); break;
            case "WRN": Plugin.Log.Warning($"[LunaSort] {message}"); break;
            default: Plugin.Log.Information($"[LunaSort] {message}"); break;
        }
    }

    private static void Prune(string dir)
    {
        foreach (var old in new DirectoryInfo(dir).GetFiles("run-*.log")
                     .OrderByDescending(f => f.Name).Skip(KeepFiles))
        {
            try { old.Delete(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        try { writer?.Dispose(); } catch { /* ignore */ }
    }
}
