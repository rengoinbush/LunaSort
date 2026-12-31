using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;
using GameDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace LunaShot;

/// <summary>Video memory used by the game and the amount Windows allows it, in MB.</summary>
public sealed unsafe class VideoMemory : IDisposable
{
    private IDXGIAdapter3* adapter;

    public string Gpu { get; private set; } = "unknown";
    public double TotalMb { get; private set; }

    public VideoMemory()
    {
        var sc = (IDXGISwapChain*)GameDevice.Instance()->SwapChain->DXGISwapChain;
        IDXGIDevice* dev = null;
        IDXGIAdapter* a = null;
        IDXGIAdapter3* a3 = null;
        try
        {
            if (FAILED(sc->GetDevice(__uuidof<IDXGIDevice>(), (void**)&dev)) || FAILED(dev->GetAdapter(&a))) return;
            DXGI_ADAPTER_DESC d;
            if (SUCCEEDED(a->GetDesc(&d)))
            {
                this.Gpu = new string((char*)&d.Description).TrimEnd('\0');
                this.TotalMb = d.DedicatedVideoMemory / 1048576.0;
            }

            if (SUCCEEDED(a->QueryInterface(__uuidof<IDXGIAdapter3>(), (void**)&a3))) this.adapter = a3;
        }
        finally
        {
            if (dev != null) dev->Release();
            if (a != null) a->Release();
        }
    }

    public bool TryGet(out double usedMb, out double budgetMb)
    {
        usedMb = budgetMb = 0;
        if (this.adapter == null) return false;
        DXGI_QUERY_VIDEO_MEMORY_INFO i;
        if (FAILED(this.adapter->QueryVideoMemoryInfo(0, DXGI_MEMORY_SEGMENT_GROUP.DXGI_MEMORY_SEGMENT_GROUP_LOCAL, &i))) return false;
        usedMb = i.CurrentUsage / 1048576.0;
        budgetMb = i.Budget / 1048576.0;
        return budgetMb > 0;
    }

    public void Dispose()
    {
        if (this.adapter != null) this.adapter->Release();
        this.adapter = null;
    }
}
