using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace LunaShot;

public sealed unsafe class Plugin : IDalamudPlugin
{
    private const string Cmd = "/lunashot";
    private static readonly string Version = typeof(Plugin).Assembly.GetName().Version!.ToString(3);

    [PluginService] private static IDalamudPluginInterface Pi { get; set; } = null!;
    [PluginService] private static ICommandManager Commands { get; set; } = null!;
    [PluginService] private static IFramework Framework { get; set; } = null!;
    [PluginService] private static IChatGui Chat { get; set; } = null!;
    [PluginService] private static IKeyState Keys { get; set; } = null!;
    [PluginService] private static IClientState Client { get; set; } = null!;
    [PluginService] private static IPluginLog Log { get; set; } = null!;

    private readonly WindowSystem windows = new("LunaShot");
    private readonly MainWindow window;
    private readonly HoldBar bar;
    private readonly Hotkeys hotkeys;
    private readonly Config cfg;
    private Bridge? bridge;
    private VideoMemory? vram;
    private ShotRunner? runner;
    private bool ready, wasGpose, disposed;

    public Plugin()
    {
        this.cfg = Pi.GetPluginConfig() as Config ?? new Config();
        this.window = new MainWindow(this);
        this.bar = new HoldBar(this);
        this.hotkeys = new Hotkeys(Keys);
        this.windows.AddWindow(this.window);
        this.windows.AddWindow(this.bar);
        Pi.UiBuilder.DisableGposeUiHide = true;
        Pi.UiBuilder.Draw += this.windows.Draw;
        Pi.UiBuilder.OpenMainUi += this.Open;
        Pi.UiBuilder.OpenConfigUi += this.Open;
        Commands.AddHandler(Cmd, new CommandInfo(this.OnCommand) { HelpMessage = "Open LunaShot. /lunashot shot = chosen size, /lunashot 2k, 4k or 8k, /lunashot hold = upscale on or off, /lunashot stop" });
        Framework.Update += this.OnUpdate;
    }

    internal Config Cfg => this.cfg;
    internal Bridge? Bridge => this.bridge;
    internal VideoMemory? Vram => this.vram;
    internal ShotRunner? Runner => this.runner;
    internal string? SetupError { get; private set; }
    internal string? CrashNote { get; set; }
    internal void Save() => Pi.SavePluginConfig(this.cfg);
    private void Open() => this.window.IsOpen = true;

    private void OnUpdate(IFramework fw)
    {
        if (this.disposed) return;
        if (!this.ready) { this.ready = true; this.Setup(); }
        if (this.runner == null) return;

        var gpose = Client.IsGPosing;
        if (this.runner.Busy && this.wasGpose && !gpose) this.runner.Abort("Group pose was closed during the screenshot.");
        this.wasGpose = gpose;

        var hold = this.runner.HoldMode;
        var shot = this.hotkeys.Pressed(1, this.cfg.HotkeyVk, this.cfg.HotkeyCtrl, this.cfg.HotkeyShift, hold);
        var toggle = this.hotkeys.Pressed(2, this.cfg.ToggleVk, this.cfg.ToggleCtrl, this.cfg.ToggleShift, gpose);
        var back = this.hotkeys.Pressed(3, this.cfg.ReturnVk, false, false, hold);
        if (hold && (back || toggle)) this.runner.GoBack();
        else if (hold && shot) this.runner.HoldShot();
        else if (!this.runner.Busy && toggle) this.StartHold();
        else if (!this.runner.Busy && shot) this.runner.Start(this.cfg.ShortSide);

        try { this.runner.Tick(); }
        catch (Exception e)
        {
            Log.Error(e, "LunaShot stopped on an error");
            this.runner.Abort("Internal error, see /xllog.");
        }

        // While the upscale is on, only our own small window may show although the UI is hidden.
        Pi.UiBuilder.DisableUserUiHide = this.runner.HoldMode;
        this.bar.IsOpen = this.runner.HoldMode;
    }

    internal void StartHold()
    {
        if (this.runner == null) return;
        if (!Client.IsGPosing) { Say("Keeping the upscale on only works in group pose.", true); return; }
        if (this.cfg.HotkeyVk == 0) { Say("Choose a screenshot hotkey in /lunashot first. You need it to take shots while the upscale is on.", true); return; }
        this.runner.Start(this.cfg.ShortSide, true);
    }

    // Runs on the framework thread: ReShade's add-on list must not change while it is drawing.
    private void Setup()
    {
        try
        {
            var dir = Pi.ConfigDirectory;
            if (!dir.Exists) dir.Create();
            this.vram = new VideoMemory();
            this.bridge = new Bridge(Bridge.Unpack(dir.FullName), (nint)Device.Instance()->hWnd);
            this.runner = new ShotRunner(this.cfg, this.bridge, this.vram, Log, Say, dir.FullName);
            Log.Information("LunaShot {Version}: GPU {Gpu} {Mb:F0} MB, ReShade {State} {Version}", Version, this.vram.Gpu, this.vram.TotalMb, this.bridge.State, this.bridge.ReShadeVersion);
            this.CrashNote = this.runner.UnfinishedRun();
            if (this.CrashNote != null) Say("The game closed during the last screenshot. Open /lunashot to see where.", true);
        }
        catch (Exception e)
        {
            this.SetupError = e.Message;
            Log.Error(e, "LunaShot could not start");
        }
    }

    private static void Say(string text, bool error)
    {
        if (error) Chat.PrintError(text, "LunaShot");
        else Chat.Print(text, "LunaShot");
    }

    private void OnCommand(string command, string args)
    {
        var a = args.Trim().ToLowerInvariant();
        if (a == "") { this.window.Toggle(); return; }
        if (this.runner == null) { Say("LunaShot did not start, see /xllog.", true); return; }
        switch (a)
        {
            case "shot": this.runner.Start(this.cfg.ShortSide); break;
            case "2k": this.runner.Start(1440); break;
            case "4k": this.runner.Start(2160); break;
            case "8k": this.runner.Start(4320); break;
            case "hold": if (this.runner.HoldMode) this.runner.GoBack(); else this.StartHold(); break;
            case "stop": this.runner.GoBack(); break;
            default: Say("Use /lunashot, /lunashot shot, 2k, 4k, 8k, hold or stop.", true); break;
        }
    }

    public void Dispose()
    {
        Commands.RemoveHandler(Cmd);
        Pi.UiBuilder.Draw -= this.windows.Draw;
        Pi.UiBuilder.OpenMainUi -= this.Open;
        Pi.UiBuilder.OpenConfigUi -= this.Open;
        this.windows.RemoveAllWindows();
        Framework.Update -= this.OnUpdate;
        if (Framework.IsFrameworkUnloading) return; // the game is closing, nothing to put back
        Framework.RunOnFrameworkThread(() =>
        {
            this.disposed = true;
            this.runner?.Abort("The plugin was switched off.");
            if (this.bridge != null)
            {
                this.bridge.KeepLoaded = this.runner?.SavePending == true;
                this.bridge.Dispose();
            }

            this.vram?.Dispose();
        }).Wait(2000);
    }

    private sealed class MainWindow : Window
    {
        private static readonly (string Name, int Side)[] Sizes = [("2K", 1440), ("4K", 2160), ("8K", 4320)];
        private readonly Plugin p;

        public MainWindow(Plugin p) : base($"LunaShot {Version}###LunaShot")
        {
            this.p = p;
            this.SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 300), MaximumSize = new Vector2(900, 1200) };
        }

        public override bool DrawConditions() => this.p.runner?.HoldMode != true;

        public override void Draw()
        {
            var red = new Vector4(1f, 0.45f, 0.4f, 1f);
            if (this.p.SetupError != null) { ImGui.TextColored(red, "Could not start: " + this.p.SetupError); return; }
            if (this.p.runner is not { } run || this.p.bridge is not { } br || this.p.vram is not { } vm) { ImGui.Text("Starting..."); return; }
            var cfg = this.p.cfg;
            var dev = Device.Instance();

            if (this.p.CrashNote is { } crash)
            {
                ImGui.TextColored(red, "The game closed during the last screenshot. Last step:");
                ImGui.TextWrapped(crash);
                if (ImGui.Button("OK")) this.p.CrashNote = null;
                ImGui.Separator();
            }

            ImGui.Text($"Game: {dev->Width}x{dev->Height}   {vm.Gpu}");
            if (vm.TryGet(out var used, out var budget)) ImGui.ProgressBar((float)(used / budget), new Vector2(-1, 0), $"Video memory {used:F0} of {budget:F0} MB");
            switch (br.State)
            {
                case ReShadeState.Connected: ImGui.Text($"ReShade {br.ReShadeVersion}: connected"); break;
                case ReShadeState.NotFound: ImGui.Text("ReShade not found: the game's own screenshot is used"); break;
                default: ImGui.TextColored(red, $"ReShade {br.ReShadeVersion}: not connected (needs 6.6 or newer)"); break;
            }

            var gc = GraphicsConfig.Instance();
            if (gc->DynamicRezoEnable != 0 || gc->GraphicsRezoScale < 0.99f)
                ImGui.TextColored(new Vector4(1f, 0.8f, 0.3f, 1f), "3D resolution scaling is on in the game settings, so shots will be less sharp.");

            ImGui.Separator();
            foreach (var (name, side) in Sizes)
            {
                var (w, h) = run.Busy ? (0u, 0u) : Core.Target(dev->Width, dev->Height, side);
                var same = w == dev->Width && h == dev->Height;
                if (ImGui.RadioButton(run.Busy ? name : $"{name}  ({w}x{h}{(same ? ", current size" : "")})###size{side}", cfg.ShortSide == side)) { cfg.ShortSide = side; this.p.Save(); }
                if (!run.Busy && run.SizeWarning(side) is { } warning) ImGui.TextColored(red, "      Warning: " + warning);
            }

            var hide = cfg.HideUi;
            if (ImGui.Checkbox("Hide the game UI and plugin windows", ref hide)) { cfg.HideUi = hide; this.p.Save(); }
            var settle = cfg.SettleFrames;
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderInt("Frames to wait before the shot", ref settle, 10, 300)) cfg.SettleFrames = Math.Clamp(settle, 10, 300);
            if (ImGui.IsItemDeactivatedAfterEdit()) this.p.Save();
            var over = cfg.AllowOverLimit;
            if (ImGui.Checkbox("Go on when video memory looks too low (can crash the game)", ref over)) { cfg.AllowOverLimit = over; this.p.Save(); }

            ImGui.Separator();
            ImGui.Text("Hotkeys");
            var (vk, ctrl, shift) = (cfg.HotkeyVk, cfg.HotkeyCtrl, cfg.HotkeyShift);
            if (KeyRow("Take a shot", ref vk, ref ctrl, ref shift, true)) { (cfg.HotkeyVk, cfg.HotkeyCtrl, cfg.HotkeyShift) = (vk, ctrl, shift); this.p.Save(); }
            (vk, ctrl, shift) = (cfg.ToggleVk, cfg.ToggleCtrl, cfg.ToggleShift);
            if (KeyRow("Upscale on / off", ref vk, ref ctrl, ref shift, true)) { (cfg.ToggleVk, cfg.ToggleCtrl, cfg.ToggleShift) = (vk, ctrl, shift); this.p.Save(); }
            vk = cfg.ReturnVk;
            if (KeyRow("Back to normal", ref vk, ref ctrl, ref shift, false)) { cfg.ReturnVk = vk; this.p.Save(); }
            if (cfg.HotkeyVk != 0 && ((cfg.HotkeyVk == cfg.ToggleVk && cfg.HotkeyCtrl == cfg.ToggleCtrl && cfg.HotkeyShift == cfg.ToggleShift) || (cfg.HotkeyVk == cfg.ReturnVk && !cfg.HotkeyCtrl && !cfg.HotkeyShift)))
                ImGui.TextColored(red, "The shot hotkey is the same as another one.");

            ImGui.Separator();
            if (run.Busy) ImGui.Text($"Busy: {run.Step}");
            else if (ImGui.Button("Take screenshot", new Vector2(160, 32))) Framework.RunOnTick(() => run.Start(cfg.ShortSide));
            if (!run.Busy)
            {
                ImGui.SameLine();
                if (ImGui.Button("Keep upscale on", new Vector2(160, 32))) Framework.RunOnTick(this.p.StartHold);
            }

            if (run.MeasuredMbPerMp > 0)
            {
                ImGui.Text($"Measured: {run.MeasuredMbPerMp:F0} MB per extra megapixel");
                ImGui.SameLine();
                if (!run.Busy && ImGui.SmallButton("Measure again")) run.ForgetMeasurement();
            }

            if (run.LastResult != "") ImGui.TextWrapped(run.LastResult);
        }

        private static bool KeyRow(string label, ref int vk, ref bool ctrl, ref bool shift, bool modifiers)
        {
            var changed = false;
            ImGui.PushID(label);
            ImGui.SetNextItemWidth(110);
            if (ImGui.BeginCombo("##key", Hotkeys.Name(vk)))
            {
                if (ImGui.Selectable("None", vk == 0)) { vk = 0; changed = true; }
                foreach (var k in Hotkeys.Choices)
                    if (ImGui.Selectable(Hotkeys.Name(k), vk == k)) { vk = k; changed = true; }
                ImGui.EndCombo();
            }

            if (modifiers)
            {
                ImGui.SameLine();
                changed |= ImGui.Checkbox("Ctrl", ref ctrl);
                ImGui.SameLine();
                changed |= ImGui.Checkbox("Shift", ref shift);
            }

            ImGui.SameLine();
            ImGui.Text(label);
            ImGui.PopID();
            return changed;
        }
    }

    /// <summary>The only thing on screen while the upscale is on. Leaves the picture for the frame of a shot.</summary>
    private sealed class HoldBar : Window
    {
        private readonly Plugin p;

        public HoldBar(Plugin p) : base("LunaShot###LunaShotBar", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoFocusOnAppearing)
        {
            this.p = p;
            this.RespectCloseHotkey = false;
            this.Position = new Vector2(20, 20);
            this.PositionCondition = ImGuiCond.FirstUseEver;
        }

        public override bool DrawConditions() => this.p.runner is { HoldMode: true, KeepClear: false };

        public override void Draw()
        {
            if (this.p.runner is not { } run || this.p.vram is not { } vm) return;
            ImGui.SetWindowFontScale(run.WindowScale); // the picture is shown smaller than it is, so text grows with it
            var (w, h) = run.Goal;
            var back = Hotkeys.Name(this.p.cfg.ReturnVk);
            if (run.Step == Step.Hold)
            {
                ImGui.Text($"LunaShot {w}x{h}   shots: {run.HoldShots}{(run.HoldSaved < run.HoldShots ? " (saving)" : "")}");
                if (vm.TryGet(out var used, out var budget)) ImGui.Text($"Video memory {used / 1024:F1} of {budget / 1024:F1} GB   {ImGui.GetIO().Framerate:F0} fps");
                ImGui.Text($"{Hotkeys.Name(this.p.cfg.HotkeyVk)} = shot   {back} = back to normal");
            }
            else ImGui.Text(run.Step == Step.Restore ? "LunaShot: going back" : $"LunaShot: getting {w}x{h} ready   {back} = stop");

            if (run.Step != Step.Restore && ImGui.Button("Back to normal")) Framework.RunOnTick(run.GoBack);
        }
    }
}
