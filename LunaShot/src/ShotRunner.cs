using System.Diagnostics;
using System.Globalization;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.System.Photo;
using FFXIVClientStructs.FFXIV.Client.UI;

namespace LunaShot;

public enum Step { Idle, HideUi, Measure, Grow, Settle, Shoot, Save, Hold, Restore }

/// <summary>One screenshot from start to finish. Ticks once per frame on the framework thread and never blocks.</summary>
public sealed unsafe class ShotRunner(Config cfg, Bridge bridge, VideoMemory vram, IPluginLog log, Action<string, bool> say, string dir)
{
    // Below this the measured number is treated as noise. Assumption, replaced by real measurements per run.
    private const double MinMbPerMp = 30;
    private const double LimitShare = 0.92; // keep 8% of the budget free

    private readonly Stopwatch stepTime = new();
    private readonly Stopwatch total = new();
    private uint baseW, baseH, goalW, goalH, askW, askH;
    private double usedBase, mbPerMp, measuredMp, usedPeak;
    private int initsAt, savedAt, frames, holdShots, holdSavedAt;
    private double fullSince, memoryCheckedAt;
    private bool uiHidden, resized, failed, savePending;
    private string note = "";

    public Step Step { get; private set; } = Step.Idle;
    public bool Busy => this.Step != Step.Idle;
    public bool SavePending => this.savePending || (this.holdShots > 0 && this.HoldSaved < this.holdShots);

    /// <summary>The upscale stays on until the user goes back, instead of taking one shot.</summary>
    public bool HoldMode { get; private set; }
    public int HoldShots => this.holdShots;
    public int HoldSaved => (bridge.State == ReShadeState.Connected ? bridge.ShotsSaved : bridge.GameShotsDone) - this.holdSavedAt;
    public (uint W, uint H) Goal => (this.goalW, this.goalH);
    public float WindowScale => this.Busy && this.baseH > 0 ? Math.Clamp((float)Dev->Height / this.baseH, 1f, 4f) : 1f;

    /// <summary>True until the frame of a requested shot has been captured, so our own window stays out of it.</summary>
    public bool KeepClear => this.Step == Step.Hold && (bridge.State == ReShadeState.Connected ? bridge.ShotWaiting : this.HoldSaved < this.holdShots);
    public string LastResult { get; private set; } = "";
    public double MeasuredMbPerMp => this.mbPerMp;
    private string RunFile => Path.Combine(dir, "last-run.txt");
    private static Device* Dev => Device.Instance();

    // A request that is still waiting counts as not back: it would change the size later.
    private bool IsBack => Dev->Width == this.baseW && Dev->Height == this.baseH && Dev->RequestResolutionChange == 0;

    public void ForgetMeasurement() => this.mbPerMp = this.measuredMp = 0;

    /// <summary>Warning for a size, or null when it should fit. Based on measurements when there are any.</summary>
    public string? SizeWarning(int shortSide)
    {
        var (w, h) = Core.Target(Dev->Width, Dev->Height, shortSide);
        if (w == Dev->Width && h == Dev->Height) return null;
        if (this.mbPerMp <= 0)
            // Measured from a 1440p game with a normal preset: about 10.3 GB in use at 8K. That is too tight for a 12 GB card.
            return shortSide >= 4320 && vram.TotalMb is > 0 and < 15000 ? $"probably needs a 16 GB card, this one has {vram.TotalMb / 1024:F0} GB" : null;
        if (!vram.TryGet(out var used, out var budget)) return null;
        var need = Core.Predict(used, this.mbPerMp, Core.Mp(Dev->Width, Dev->Height), Core.Mp(w, h));
        return need > budget * LimitShare ? $"needs about {need / 1024:F1} GB of video memory, {budget * LimitShare / 1024:F1} GB is safe" : null;
    }

    /// <summary>Text about a run that never finished, or null. That means the game closed during that step.</summary>
    public string? UnfinishedRun()
    {
        try
        {
            if (!File.Exists(this.RunFile)) return null;
            var last = File.ReadAllLines(this.RunFile).LastOrDefault(l => l.Length > 0) ?? "";
            return last.Contains("|done|") ? null : last;
        }
        catch (IOException) { return null; }
    }

    public void Start(int shortSide, bool hold = false)
    {
        if (this.Busy) { say("A screenshot is already running.", true); return; }
        if (bridge.State is ReShadeState.TooOldOrDisabled or ReShadeState.Error)
        {
            say($"ReShade {bridge.ReShadeVersion} was found but did not accept LunaShot. It needs ReShade 6.6 or newer, with the LunaShot add-on switched on.", true);
            return;
        }

        if (bridge.State == ReShadeState.Connected && bridge.Presents == 0) { say("ReShade is connected but has not drawn a frame on the game window yet. Try again in a moment.", true); return; }

        this.baseW = Dev->Width;
        this.baseH = Dev->Height;
        if (this.baseW < 640 || this.baseH < 360 || Dev->RequestResolutionChange != 0) { say("The game window is minimised or still changing size.", true); return; }
        (this.goalW, this.goalH) = Core.Target(this.baseW, this.baseH, shortSide);
        if (hold && this.goalW == this.baseW && this.goalH == this.baseH) { say("The game already runs at this size, so there is nothing to upscale.", true); return; }
        this.HoldMode = hold;
        this.holdShots = 0;
        this.failed = this.resized = false;
        this.note = "";
        this.usedPeak = 0;
        this.total.Restart();
        try { File.WriteAllText(this.RunFile, ""); } catch (IOException e) { log.Warning(e, "Could not reset the run file"); }

        if ((cfg.HideUi || hold) && RaptureAtkModule.Instance()->IsUiVisible)
        {
            RaptureAtkModule.Instance()->SetUiVisibility(false);
            this.uiHidden = true;
        }

        this.Go(Step.HideUi);
    }

    /// <summary>One shot during the upscale. It captures the frame that is being drawn now.</summary>
    public void HoldShot()
    {
        if (this.Step != Step.Hold || this.KeepClear) return;
        this.holdShots++;
        if (bridge.State == ReShadeState.Connected) bridge.RequestShot(this.holdShots);
        else if (!ScreenShot.Instance()->ScheduleScreenShot((delegate* unmanaged<void*, int, void>)bridge.GameShotCallback, null)) this.holdShots--;
    }

    /// <summary>Ends the upscale, or stops a run that is still busy.</summary>
    public void GoBack()
    {
        if (this.Step == Step.Hold) this.Go(Step.Restore);
        else if (this.Step != Step.Restore) this.Abort("Stopped by you.");
    }

    public void Abort(string why)
    {
        if (!this.Busy) return;
        this.Fail(why);
        this.FinishNow();
    }

    public void Tick()
    {
        if (!this.Busy) return;
        this.frames++;
        var t = this.stepTime.Elapsed.TotalSeconds;
        switch (this.Step)
        {
            case Step.HideUi:
                if (this.frames < 5) return;
                if (this.goalW == this.baseW && this.goalH == this.baseH) { this.Go(Step.Settle); return; }
                if (!vram.TryGet(out this.usedBase, out _)) { this.Fail("Video memory could not be read, so the size was not changed."); return; }
                this.GrowIfItFits();
                return;

            case Step.Measure:
            case Step.Grow:
                if (Dev->Width == this.askW && Dev->Height == this.askH && Dev->RequestResolutionChange == 0) { this.Go(Step.Settle); return; }
                if (t > 20) this.Fail($"The game did not reach {this.askW}x{this.askH} (it stayed at {Dev->Width}x{Dev->Height}).");
                return;

            case Step.Settle:
                if (!this.Settled(t)) return;
                vram.TryGet(out var used, out var budget);
                this.usedPeak = Math.Max(this.usedPeak, used);
                if (this.resized)
                {
                    var cost = (used - this.usedBase) / (Core.Mp(this.askW, this.askH) - Core.Mp(this.baseW, this.baseH));
                    this.mbPerMp = Math.Max(MinMbPerMp, cost);
                    this.measuredMp = Core.Mp(this.askW, this.askH);
                    this.Mark($"measured {cost:F0} MB per megapixel, used {used:F0} of {budget:F0} MB");
                }

                if (this.resized && (this.askW != this.goalW || this.askH != this.goalH)) { this.GrowIfItFits(); return; }
                if (this.HoldMode)
                {
                    this.holdSavedAt = bridge.State == ReShadeState.Connected ? bridge.ShotsSaved : bridge.GameShotsDone;
                    this.fullSince = -1;
                    this.memoryCheckedAt = 0;
                    this.Go(Step.Hold);
                    if (this.note != "") { say(this.note.Trim(), true); this.note = ""; }
                    return;
                }

                this.Go(Step.Shoot);
                return;

            case Step.Shoot:
                this.savePending = true;
                if (bridge.State == ReShadeState.Connected)
                {
                    this.savedAt = bridge.ShotsSaved;
                    bridge.RequestShot();
                }
                else
                {
                    this.savedAt = bridge.GameShotsDone;
                    if (!ScreenShot.Instance()->ScheduleScreenShot((delegate* unmanaged<void*, int, void>)bridge.GameShotCallback, null))
                    {
                        this.savePending = false;
                        this.Fail("The game refused to take a screenshot.");
                        return;
                    }
                }

                this.Go(Step.Save);
                return;

            case Step.Save:
                var done = bridge.State == ReShadeState.Connected ? bridge.ShotsSaved : bridge.GameShotsDone;
                if (done != this.savedAt)
                {
                    this.savePending = false;
                    if (bridge.State != ReShadeState.Connected && bridge.GameShotResult != 0) this.Fail($"The game reported screenshot error {bridge.GameShotResult}.");
                    else this.Go(Step.Restore);
                }
                else if (t > 60)
                {
                    bridge.CancelShot();
                    this.Fail("No saved file was reported within 60 seconds.");
                }

                return;

            case Step.Hold:
                if (t - this.memoryCheckedAt < 0.5) return;
                this.memoryCheckedAt = t;
                if (!vram.TryGet(out var holdUsed, out var holdBudget)) return;
                this.usedPeak = Math.Max(this.usedPeak, holdUsed);
                if (cfg.AllowOverLimit || holdUsed < holdBudget * 0.97) { this.fullSince = -1; return; }
                if (this.fullSince < 0) this.fullSince = t;
                if (t - this.fullSince < 2) return;
                this.Fail($"Video memory was nearly full ({holdUsed:F0} of {holdBudget:F0} MB), so the size went back.");
                return;

            case Step.Restore:
                bridge.CancelShot();
                if (this.resized && !this.IsBack)
                {
                    if (this.frames == 1) this.Ask(this.baseW, this.baseH);
                    if (t < 20) return;
                    this.note += " The original size did not come back; change the resolution once in the game settings.";
                    this.failed = true;
                }

                this.FinishNow();
                return;
        }
    }

    private bool Settled(double t)
    {
        if (this.frames < cfg.SettleFrames) return false;
        if (bridge.State != ReShadeState.Connected || !this.resized) return t > 0.5;
        // ReShade reports once when loading starts and again when the effects exist.
        if (bridge.Inits != this.initsAt && bridge.ReloadsSinceInit >= 2 && bridge.PresentsSinceReload >= cfg.SettleFrames) return true;
        if (t < 90) return false;
        this.note += " ReShade did not report that its effects were ready, so check the look of this shot.";
        return true;
    }

    private void GrowIfItFits()
    {
        if (!vram.TryGet(out var used, out var budget)) { this.Fail("Video memory could not be read."); return; }
        var (w, h) = Core.NextStep(this.baseW, this.baseH, this.goalW, this.goalH, this.measuredMp);
        var slope = Math.Max(MinMbPerMp, this.mbPerMp);
        var now = Core.Mp(Dev->Width, Dev->Height);
        var need = Core.Predict(used, slope, now, Core.Mp(w, h));
        var limit = budget * LimitShare;
        this.Mark($"next {w}x{h} should need {need:F0} MB, limit {limit:F0} MB");
        if (need > limit && !cfg.AllowOverLimit)
        {
            var (fw, fh) = Core.Target(this.baseW, this.baseH, Core.LargestFit(Dev->Width, Dev->Height, used, slope, limit));
            this.Fail($"{w}x{h} needs about {need:F0} MB of video memory and {limit:F0} MB is safe to use. The largest size that fits now is about {fw}x{fh}.");
            return;
        }

        this.Resize(w, h, w == this.goalW && h == this.goalH ? Step.Grow : Step.Measure);
    }

    private void Resize(uint w, uint h, Step next)
    {
        this.initsAt = bridge.Inits;
        this.resized = true;
        this.askW = w;
        this.askH = h;
        this.Go(next); // written to disk before the size changes, so a crash can be traced to it
        this.Ask(w, h);
    }

    private void Ask(uint w, uint h)
    {
        Dev->NewWidth = w;
        Dev->NewHeight = h;
        Dev->RequestResolutionChange = 1;
    }

    private void Fail(string why)
    {
        this.failed = true;
        this.note = why;
        this.Go(Step.Restore);
    }

    private void FinishNow()
    {
        // Also reached through Abort, where Restore has not run yet.
        if (this.resized && !this.IsBack) this.Ask(this.baseW, this.baseH);
        if (this.uiHidden) RaptureAtkModule.Instance()->SetUiVisibility(true);
        this.uiHidden = false;
        var size = $"{this.goalW}x{this.goalH}";
        this.LastResult = this.HoldMode && !this.failed ? $"Upscale to {size} is off, {this.holdShots} shots taken.{this.note}" : this.failed ? $"Failed: {this.note}" : $"{size} saved in {this.total.Elapsed.TotalSeconds:F1} s.{this.note}";
        this.Mark($"|done| {this.LastResult}");
        try
        {
            var csv = Path.Combine(dir, "runs.csv");
            if (!File.Exists(csv)) File.WriteAllText(csv, "time;from;to;gpu;used_before_mb;used_peak_mb;mb_per_megapixel;seconds;reshade;result\n");
            var c = CultureInfo.InvariantCulture;
            File.AppendAllText(csv, string.Create(c, $"{DateTime.Now:s};{this.baseW}x{this.baseH};{size};{vram.Gpu};{this.usedBase:F0};{this.usedPeak:F0};{this.mbPerMp:F1};{this.total.Elapsed.TotalSeconds:F1};{bridge.ReShadeVersion};{this.LastResult.Replace(';', ',')}\n"));
        }
        catch (IOException e) { log.Warning(e, "Could not write runs.csv"); }

        this.Step = Step.Idle;
        this.HoldMode = false;
        say(this.LastResult, this.failed);
    }

    private void Go(Step s)
    {
        this.Step = s;
        this.frames = 0;
        this.stepTime.Restart();
        vram.TryGet(out var used, out var budget);
        this.Mark($"step {s}, game {Dev->Width}x{Dev->Height}, asked {this.askW}x{this.askH}, video memory {used:F0} of {budget:F0} MB");
    }

    private void Mark(string text)
    {
        log.Information("[shot] {Text}", text);
        try
        {
            using var f = new FileStream(this.RunFile, FileMode.Append, FileAccess.Write, FileShare.Read);
            f.Write(System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}\n"));
            f.Flush(true);
        }
        catch (IOException e) { log.Warning(e, "Could not write the run file"); }
    }
}
