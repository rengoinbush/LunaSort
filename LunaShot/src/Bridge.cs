using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LunaShot;

public enum ReShadeState { NotFound, Connected, TooOldOrDisabled, Error }

/// <summary>Loads LunaShotBridge.dll, which counts ReShade events for us. Call from the framework thread.</summary>
public sealed unsafe class Bridge : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Native
    {
        public int Presents, Inits, ReloadsSinceInit, PresentsSinceReload, ShotRequest, ShotsTaken, ShotsSaved, GameShotsDone, GameShotResult, PathSeq;
        public fixed byte LastPath[1024];
    }

    private nint lib;
    private Native* s;
    private bool attached;

    public ReShadeState State { get; private set; } = ReShadeState.NotFound;
    public string ReShadeVersion { get; private set; } = "";

    /// <summary>
    /// Writes the built-in DLL to the settings folder and returns its path. Windows locks a loaded DLL, so it must not sit
    /// next to the plugin, where it would block updates. The name depends on the content, so a new build never meets an old lock.
    /// </summary>
    public static string Unpack(string dir)
    {
        using var res = typeof(Bridge).Assembly.GetManifestResourceStream("LunaShotBridge.dll") ?? throw new InvalidOperationException("LunaShotBridge.dll is missing from the plugin.");
        var data = new byte[res.Length];
        res.ReadExactly(data);
        var path = Path.Combine(dir, $"bridge-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))[..12]}.dll");
        foreach (var old in Directory.GetFiles(dir, "bridge-*.dll"))
        {
            if (old.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // still loaded, next start gets it
        }

        if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) File.WriteAllBytes(path, data);
        return path;
    }

    public Bridge(string dllPath, nint window)
    {
        this.lib = NativeLibrary.Load(dllPath);
        this.s = ((delegate* unmanaged<Native*>)NativeLibrary.GetExport(this.lib, "LsState"))();
        foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
        {
            if (!NativeLibrary.TryGetExport(m.BaseAddress, "ReShadeRegisterAddon", out _)) continue;
            this.ReShadeVersion = m.FileVersionInfo.ProductVersion ?? m.FileVersionInfo.FileVersion ?? "?";
            var r = ((delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport(this.lib, "LsAttach"))(m.BaseAddress, window);
            this.attached = r == 1;
            this.State = r switch { 1 => ReShadeState.Connected, 0 => ReShadeState.TooOldOrDisabled, _ => ReShadeState.Error };
            break;
        }
    }

    public int Presents => Volatile.Read(ref this.s->Presents);
    public int Inits => Volatile.Read(ref this.s->Inits);
    public int ReloadsSinceInit => Volatile.Read(ref this.s->ReloadsSinceInit);
    public int PresentsSinceReload => Volatile.Read(ref this.s->PresentsSinceReload);
    public int ShotsSaved => Volatile.Read(ref this.s->ShotsSaved);
    public int GameShotsDone => Volatile.Read(ref this.s->GameShotsDone);
    public int GameShotResult => Volatile.Read(ref this.s->GameShotResult);
    public nint GameShotCallback => NativeLibrary.GetExport(this.lib, "LsGameShotCallback");

    public int ShotsTaken => Volatile.Read(ref this.s->ShotsTaken);
    public bool ShotWaiting => Volatile.Read(ref this.s->ShotRequest) != 0;

    /// <summary>Saves the next frame. A number is added to the file name, so shots within one second don't overwrite each other.</summary>
    public void RequestShot(int number = -1) => Volatile.Write(ref this.s->ShotRequest, number);
    public void CancelShot() => Volatile.Write(ref this.s->ShotRequest, 0);

    public string LastPath => Encoding.UTF8.GetString(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(this.s->LastPath));

    /// <summary>Set when a save is still running: the DLL then stays loaded, so the running code is not pulled away.</summary>
    public bool KeepLoaded { get; set; }

    public void Dispose()
    {
        if (this.lib == 0) return;
        this.CancelShot();
        if (this.attached) ((delegate* unmanaged<void>)NativeLibrary.GetExport(this.lib, "LsDetach"))();
        if (!this.KeepLoaded) NativeLibrary.Free(this.lib);
        this.lib = 0;
    }
}
