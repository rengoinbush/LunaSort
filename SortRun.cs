using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace LunaSort;

/// <summary>
/// One sorting run. It hooks Framework.Update only while it runs, and unhooks when it ends,
/// so LunaSort does nothing per frame while idle.
/// The flow is written as an iterator of waits; every wait has a timeout.
/// </summary>
public sealed class SortRun : IDisposable
{
    private sealed class Wait
    {
        public Func<bool>? Until;
        public long DeadlineMs;
        public long DelayUntilMs;
        public bool Soft;          // a soft timeout lets the flow continue; a hard one ends the run
        public string Label = "";
        public bool Succeeded;
        public bool IsMove;        // stop/abort requests wait until a move has been confirmed or timed out
    }

    private readonly Configuration cfg;
    private readonly CharacterConfig ch;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Random rng = new();
    private readonly Dictionary<string, long> throttles = new();
    private IEnumerator<Wait>? flow;
    private Wait? current;
    private bool stopRequested;
    /// <summary>Moves made since the current retainer was opened (0 = its earlier reading is still valid).</summary>
    private int movesThisVisit;

    // Run state
    private readonly List<RetainerSnap> snaps = new();
    private Plan plan = new();
    /// <summary>A stack LunaSort is carrying in the bags: where it goes, and where it came from.</summary>
    private sealed class Carried
    {
        public required ItemKey Key;
        public required ulong Target;
        public required ulong Source;
        /// <summary>No retainer in its list has room: it goes back to where it came from.</summary>
        public bool Returning;
    }

    private readonly Dictionary<SlotRef, Carried> carried = new();
    private readonly Dictionary<ulong, int> remaining = new();
    private ulong lastRetainerId;
    private int skips;
    private int stacksMoved;
    private int merges;
    private readonly List<string> skipped = new();
    private readonly List<string> leftInBags = new();

    // Run log and item-total audit
    private RunLog? log;
    private Dictionary<ItemKey, long> bagsBefore = new();
    private readonly Dictionary<ulong, Dictionary<ItemKey, long>> firstSeen = new();
    private readonly Dictionary<ulong, Dictionary<ItemKey, long>> lastSeen = new();
    private ulong openRetainerId;

    /// <summary>Whether merges that go over the stack limit may be used (setting, and not disproven this run).</summary>
    private bool overflowMergeWorks = true;
    private bool CombineFully => cfg.CombineStacksFully && overflowMergeWorks;

    public bool IsRunning { get; private set; }

    /// <summary>Scan only: open every retainer and record what is there; no merges, no moves.</summary>
    private readonly bool scanOnly;

    public SortRun(Configuration cfg, CharacterConfig ch, bool scanOnly = false)
    {
        this.cfg = cfg;
        this.ch = ch;
        this.scanOnly = scanOnly;
    }

    private long Now => clock.ElapsedMilliseconds;

    private void Say(string msg)
    {
        Plugin.Chat.Print($"[LunaSort] {msg}");
        log?.Info(msg);
    }

    private void SayError(string msg)
    {
        Plugin.Chat.PrintError($"[LunaSort] {msg}");
        log?.Error(msg);
    }

    /// <summary>Total quantity per sortable item in the given containers.</summary>
    private static Dictionary<ItemKey, long> Totals(InventoryType[] types)
    {
        var d = new Dictionary<ItemKey, long>();
        foreach (var st in Inventory.SortableStacks(types))
            d[st.Key] = d.GetValueOrDefault(st.Key) + st.Quantity;
        return d;
    }

    private static string Where(SlotRef s) =>
        s.Container.ToString().Replace("RetainerPage", "R").Replace("Inventory", "Bag") + ":" + s.Slot;

    private static string Desc((ItemKey Key, int Qty)? r) => r == null ? "empty" : $"{Name(r.Value.Key)} x{r.Value.Qty}";

    // ---------- start / stop ----------

    /// <summary>Checks everything that must be true before anything moves. Returns an error or null.</summary>
    public static string? CheckCanStart(Configuration cfg, bool scanOnly = false)
    {
        if (!Plugin.ClientState.IsLoggedIn) return "You are not logged in.";
        if (Plugin.Condition[ConditionFlag.InCombat]) return "You are in combat.";
        if (!GameUi.IsReady(GameUi.RetainerList)) return "Open the retainer list at a summoning bell first.";
        if (GameUi.RetainerCount() == 0) return "No retainers found.";
        if (Plugin.IsAutoRetainerBusy()) return "AutoRetainer is busy. Wait until it is done.";
        if (scanOnly) return null; // a scan moves nothing, so it needs no bag space
        var free = Inventory.FreeSlots(Inventory.PlayerBags);
        const int minWorking = 6;
        if (free < cfg.KeepFreeBagSlots + minWorking)
            return $"Your bags have {free} free slots; LunaSort needs at least {cfg.KeepFreeBagSlots + minWorking} " +
                   $"({cfg.KeepFreeBagSlots} kept free + {minWorking} to work with).";
        return null;
    }

    public void Start()
    {
        AutoRetainerIpc.ResetCache();
        Inventory.Excluded = new HashSet<uint>(ch.ExcludedItems);
        log = new RunLog();
        bagsBefore = Totals(Inventory.PlayerBags);
        var ver = typeof(SortRun).Assembly.GetName().Version?.ToString(3) ?? "?";
        log.Info($"LunaSort v{ver} ({(Plugin.PluginInterface.IsTesting ? "testing" : "stable")} channel).");
        if (scanOnly) log.Info("Scan only: no merges, no moves.");
        log.Info($"Run started. Settings: keep {cfg.KeepFreeBagSlots} bag slots free, {cfg.MoveRetries} tries x {cfg.MoveTimeoutMs} ms, " +
                 $"stop after {cfg.MaxSkipsPerRun} skips, delay {cfg.BaseDelayMs} ms, combine fully {cfg.CombineStacksFully}, sort gear {cfg.SortGear}, sort non-stacking {cfg.SortSingles}. Free bag slots: {Inventory.FreeSlots(Inventory.PlayerBags)}.");
        IsRunning = true;
        flow = Flow().GetEnumerator();
        Plugin.Framework.Update += Tick;
        Say(scanOnly ? "Scanning your retainers (nothing will be moved). Use /lsort stop to stop." : "Started. Use /lsort stop to stop.");
        if (log?.FilePath != null) log.Info($"Log file: {log.FilePath}");
        log?.Info($"Exclude list: {ch.ExcludedItems.Count} item(s)" +
                  (ch.ExcludedItems.Count > 0 ? ": " + string.Join(", ", ch.ExcludedItems.Select(id => Inventory.Meta(id).Name)) : "."));
        log?.Info(AutoRetainerIpc.IsAvailable()
            ? "AutoRetainer found: its busy state is watched and its protected items are never moved."
            : "AutoRetainer not found over IPC: busy check and protected items are not available this run.");
    }

    public void RequestStop()
    {
        stopRequested = true;
        Say("Stopping after the current step…");
    }

    public void Dispose() => End(null);

    private void End(string? error)
    {
        if (!IsRunning) return;
        IsRunning = false;
        Plugin.Framework.Update -= Tick;
        flow?.Dispose();
        flow = null;
        Report(error);
        log?.Dispose();
        log = null;
    }

    // ---------- frame tick ----------

    private void Tick(IFramework _)
    {
        try
        {
            var midMove = current is { IsMove: true, Succeeded: false } && Now < current.DeadlineMs;
            if (!midMove)
            {
                if (stopRequested) { End("Stopped by you."); return; }
                if (Plugin.Condition[ConditionFlag.InCombat]) { End("Combat started."); return; }
                if (Plugin.IsAutoRetainerBusy()) { End("AutoRetainer started working."); return; }
            }

            if (current != null)
            {
                if (Now < current.DelayUntilMs) return;
                if (current.Until != null)
                {
                    if (current.Until())
                    {
                        current.Succeeded = true;
                    }
                    else if (Now < current.DeadlineMs)
                    {
                        return;
                    }
                    else if (!current.Soft)
                    {
                        End($"Timed out while: {current.Label}.");
                        return;
                    }
                }
                else
                {
                    current.Succeeded = true;
                }
            }

            if (flow == null) return;
            if (!flow.MoveNext()) { End(null); return; }
            current = flow.Current;
        }
        catch (Exception e)
        {
            log?.Error($"Exception: {e}");
            End($"Error: {e.Message}");
        }
    }

    // ---------- wait helpers ----------

    private Wait Until(Func<bool> cond, string label, int? timeoutMs = null, bool soft = false) => new()
    {
        Until = cond,
        Label = label,
        Soft = soft,
        DeadlineMs = Now + (timeoutMs ?? cfg.WindowTimeoutMs),
    };

    private Wait Delay(int ms) => new() { DelayUntilMs = Now + ms, Label = "delay" };

    private Wait HumanDelay()
    {
        var b = Math.Max(100, cfg.BaseDelayMs);
        return Delay(b + rng.Next(-b / 4, b / 4 + 1));
    }

    /// <summary>Pick a menu entry; logs what the menu actually shows if it can't be found.</summary>
    private Wait MenuChoice(string text, string label)
    {
        var startedAt = Now;
        var loggedAt = 0L;
        return Until(() =>
        {
            if (Throttle("menu", 1000) && GameUi.SelectStringEntry(text)) return true;
            // Only report after the step has really been waiting, not on a throttled first try.
            if (GameUi.IsReady(GameUi.SelectString) && Now - startedAt > 4000 && Now - loggedAt > 4000)
            {
                loggedAt = Now;
                log?.Warn($"Menu entry not found yet. Looking for \"{text}\"; menu shows: " +
                          string.Join(" | ", GameUi.SelectStringEntries().Select(e => $"\"{e}\"")));
            }
            return false;
        }, label);
    }

    private bool Throttle(string key, int ms)
    {
        if (throttles.TryGetValue(key, out var t) && Now < t) return false;
        throttles[key] = Now + ms;
        return true;
    }

    // ---------- main flow ----------

    private IEnumerable<Wait> Flow()
    {
        var count = GameUi.RetainerCount();
        var lastIndex = count - 1;
        lastRetainerId = GameUi.RetainerInfo(lastIndex)?.Id ?? throw new InvalidOperationException("Last retainer not found.");

        // 1. Scan every retainer; tidy up duplicate stacks inside each one while it is open.
        for (var i = 0; i < count; i++)
        {
            foreach (var w in OpenRetainer(i)) yield return w;
            var id = GameUi.RetainerInfo(i)?.Id ?? 0;
            var before = Totals(Inventory.RetainerPages);
            firstSeen[id] = before;
            lastSeen[id] = before;
            if (!scanOnly) foreach (var w in MergeInside(id)) yield return w;
            snaps.Add(Snapshot(i));
            RecordOverview(id);
            foreach (var w in CloseRetainer()) yield return w;
        }

        RecordCategoryNeed();
        if (scanOnly)
        {
            Say($"Scanned {snaps.Count} retainers: {snaps.Sum(sn => sn.Stacks.Count)} sortable stacks. Nothing was moved. " +
                "See the Overview tab, or Setup > Suggest a layout.");
            yield break;
        }

        // 2. Plan.
        var inBags = Inventory.SortableStacks(Inventory.PlayerBags).Select(st => st.Key.ItemId).ToHashSet();
        plan = Planner.Build(snaps, ch, inBags);
        if (plan.UniqueLeft.Count > 0)
            log?.Info($"Left alone (unique item: you can hold only one per inventory, and there is already one in your bags or on another retainer): " +
                      string.Join(", ", plan.UniqueLeft.Select(Name).Distinct()));
        Say($"Scanned {snaps.Count} retainers; {plan.TotalStacksToMove} stacks to move.");
        foreach (var snap in snaps)
            log?.Info($"Retainer {snap.SortedIndex + 1} {snap.Name}: {snap.TotalSlots} slots, {snap.FixedSlots} not sortable, {snap.Stacks.Count} sortable stacks, {plan.StacksToMove.GetValueOrDefault(snap.Id)} to move out.");
        foreach (var (k, t) in plan.Target)
        {
            var holders = snaps.Where(sn => sn.Stacks.Any(st => st.Key == k)).Select(sn => sn.Name).ToList();
            if (holders.Count == 1 && holders[0] == snaps.First(sn => sn.Id == t).Name) continue;
            log?.Info($"Plan: {Name(k)} [{Inventory.Meta(k.ItemId).Category.Name}] on {string.Join("+", holders)} -> {snaps.First(sn => sn.Id == t).Name}");
        }
        if (plan.Unassigned.Count > 0)
            log?.Info($"Gear / non-stacking items left where they are (no retainer list for their category): {plan.Unassigned.Count} item(s).");
        if (plan.NoRoom.Count > 0)
        {
            Say($"{plan.NoRoom.Count} item(s) don't fit on the retainers of their category and stay where they are " +
                "(see the run log, or the Overview tab's room check).");
            foreach (var grp in plan.NoRoom.GroupBy(k => Inventory.Meta(k.ItemId).Category.Name).OrderByDescending(g => g.Count()))
            {
                var names = grp.Select(Name).ToList();
                log?.Info($"No room [{grp.Key}]: {names.Count} item(s): {string.Join(", ", names.Take(6))}{(names.Count > 6 ? $" and {names.Count - 6} more" : "")}");
            }
        }

        // 3. Rounds. Each visit to a retainer both puts in what it should get and takes out what has to
        //    leave, one stack at a time, so a full retainer can swap through a single reserved bag slot.
        foreach (var (id, n) in plan.StacksToMove) remaining[id] = n;
        if (BagRoom() < 20 && plan.TotalStacksToMove > 60)
            Say($"Only {BagRoom()} bag slots to work with for {plan.TotalStacksToMove} stacks: this will take many trips. Free up bag slots to speed it up.");
        for (var round = 1; round <= 500 && (remaining.Values.Sum() > 0 || carried.Count > 0); round++)
        {
            var movedBefore = stacksMoved;
            var mergedBefore = merges;
            var returnedBefore = returned;
            var pickedBefore = pickedUp;

            foreach (var snap in snaps.OrderBy(s => s.SortedIndex))
            {
                var hasIncoming = carried.Values.Any(c => c.Target == snap.Id);
                var hasOutgoing = remaining.GetValueOrDefault(snap.Id) > 0 && BagRoom() > 0;
                if (!hasIncoming && !hasOutgoing) continue;
                foreach (var w in OpenRetainer(snap.SortedIndex)) yield return w;
                foreach (var w in Visit(snap.Id)) yield return w;
                remaining[snap.Id] = LiveStacksToMove(snap.Id);
                foreach (var w in MergeInside(snap.Id)) yield return w;
                foreach (var w in CloseRetainer()) yield return w;
            }

            if (stacksMoved == movedBefore && merges == mergedBefore && returned == returnedBefore && pickedUp == pickedBefore)
            {
                // Nothing moved, not even picked up: anything still carried can't be placed; send it home, once.
                var stuck = carried.Values.Where(c => !c.Returning).ToList();
                if (stuck.Count > 0)
                {
                    foreach (var c in stuck) { c.Returning = true; c.Target = c.Source; }
                    log?.Warn($"{stuck.Count} carried stack(s) could not be placed; sending them back to where they came from.");
                    continue;
                }
                Say("A full round moved nothing; stopping to avoid a loop.");
                break;
            }
        }
    }

    // ---------- retainer windows ----------

    private IEnumerable<Wait> OpenRetainer(int index)
    {
        var info = GameUi.RetainerInfo(index) ?? throw new InvalidOperationException($"Retainer {index + 1} not found.");
        var expectedId = info.Id;
        var name = info.Name;
        var entrust = GameUi.AddonText(2378, onlyFirst: true); // "Entrust or withdraw items." (read like AutoRetainer)

        yield return Until(() => GameUi.IsReady(GameUi.RetainerList), "waiting for the retainer list");
        yield return HumanDelay();
        yield return Until(() => Throttle("select", 1000) && GameUi.SelectRetainer(index), $"selecting {name}");
        yield return Until(() =>
        {
            if (GameUi.IsReady(GameUi.SelectString)) return true;
            if (Throttle("talk", 500)) GameUi.ClickTalk();
            return false;
        }, $"opening {name}");

        if (GameUi.LastSelectedRetainerId() != expectedId)
            throw new InvalidOperationException($"Opened the wrong retainer (expected {name}).");

        yield return HumanDelay();
        yield return MenuChoice(entrust, "choosing 'Entrust or withdraw items'");
        yield return Until(() => GameUi.IsRetainerInventoryOpen() && Inventory.ContainersLoaded(Inventory.RetainerPages),
            $"loading {name}'s inventory");
        openRetainerId = expectedId;
        movesThisVisit = 0;
        log?.Info($"Opened retainer {index + 1} {name}.");
        yield return HumanDelay();
    }

    private IEnumerable<Wait> CloseRetainer()
    {
        var quit = GameUi.AddonText(2383, onlyFirst: false); // "Quit." (read like AutoRetainer)
        RecordOpenRetainer();
        yield return Until(() =>
        {
            if (!GameUi.IsRetainerInventoryOpen()) return GameUi.IsReady(GameUi.SelectString);
            if (Throttle("closeinv", 1000)) GameUi.CloseRetainerInventory();
            return false;
        }, "closing the item window");
        yield return HumanDelay();
        yield return MenuChoice(quit, "choosing 'Quit'");
        yield return Until(() =>
        {
            if (GameUi.IsReady(GameUi.RetainerList)) return true;
            if (Throttle("leave", 500))
            {
                GameUi.ClickTalk();
                // AutoRetainer confirms this dialog too: "you will be unable to process buyback".
                GameUi.ClickYes();
            }
            return false;
        }, "returning to the retainer list");
        openRetainerId = 0;
        yield return HumanDelay();
    }

    /// <returns>False when a retainer is marked open but its items can no longer be read.</returns>
    private bool RecordOpenRetainer()
    {
        if (openRetainerId == 0) return true;
        if (!GameUi.IsRetainerInventoryOpen() || !Inventory.ContainersLoaded(Inventory.RetainerPages))
            return movesThisVisit == 0 && lastSeen.ContainsKey(openRetainerId); // nothing changed since it was last read
        lastSeen[openRetainerId] = Totals(Inventory.RetainerPages);
        RecordOverview(openRetainerId);
        return true;
    }

    /// <summary>Store slots per category of the open retainer for the overview tab (read-only data).</summary>
    private void RecordOverview(ulong retainerId)
    {
        var o = new RetainerOverview
        {
            Name = ch.KnownRetainers.GetValueOrDefault(retainerId, "?"),
            TotalSlots = Inventory.TotalSlots(Inventory.RetainerPages),
            Updated = DateTime.Now,
        };
        foreach (var slot in Inventory.AllSlots(Inventory.RetainerPages))
        {
            var r = Inventory.Read(slot);
            if (r == null) continue;
            o.UsedSlots++;
            var meta = Inventory.Meta(r.Value.Key.ItemId);
            var cat = meta.Kind == ItemKind.None ? "(not sorted)" : meta.Category.Name;
            o.SlotsByCategory[cat] = o.SlotsByCategory.GetValueOrDefault(cat) + 1;
            o.ItemCounts[r.Value.Key.ItemId] = o.ItemCounts.GetValueOrDefault(r.Value.Key.ItemId) + r.Value.Qty;
        }
        ch.Overview[retainerId] = o;
    }

    // ---------- reading ----------

    private RetainerSnap Snapshot(int index)
    {
        var info = GameUi.RetainerInfo(index) ?? throw new InvalidOperationException($"Retainer {index + 1} not found.");
        var used = Inventory.AllSlots(Inventory.RetainerPages).Count(s => Inventory.Read(s) != null);
        var stacks = Inventory.SortableStacks(Inventory.RetainerPages);
        foreach (var grp in Inventory.LeftAloneStacks(Inventory.RetainerPages).GroupBy(x => x.Reason))
            log?.Info($"{info.Name}: left alone ({grp.Key}): " +
                      string.Join(", ", grp.Select(g => $"{Name(g.Stack.Key)} x{g.Stack.Quantity}")));
        var snap = new RetainerSnap
        {
            Id = info.Id,
            Name = info.Name,
            SortedIndex = index,
            TotalSlots = Inventory.TotalSlots(Inventory.RetainerPages),
            FixedSlots = used - stacks.Count,
            Stacks = stacks,
        };
        ch.KnownRetainers[snap.Id] = snap.Name;
        return snap;
    }

    private int LiveStacksToMove(ulong retainerId) =>
        Inventory.SortableStacks(Inventory.RetainerPages)
            .Count(st => plan.Target.TryGetValue(st.Key, out var t) && t != retainerId);

    private int BagRoom() => Inventory.FreeSlots(Inventory.PlayerBags) - cfg.KeepFreeBagSlots;

    private static string Name(ItemKey k) => Inventory.Meta(k.ItemId).Name + (k.Hq ? " (HQ)" : "");

    // ---------- moving ----------

    /// <summary>
    /// One move with retries. Success = the source slot changed (item left or quantity dropped).
    /// After the configured tries the item is skipped; too many skips end the run.
    /// </summary>
    private IEnumerable<Wait> MoveWithRetry(SlotRef from, SlotRef to, string what, Action<bool> result)
    {
        for (var attempt = 1; attempt <= cfg.MoveRetries; attempt++)
        {
            var before = Inventory.Read(from);
            var beforeTo = Inventory.Read(to);
            if (before == null) { result(true); yield break; }
            log?.Info($"Move {what}: {Where(from)} ({Desc(before)}) -> {Where(to)} ({Desc(beforeTo)}), try {attempt}");
            Inventory.Move(from, to);
            var w = Until(() => !Equals(Inventory.Read(from), before) || !Equals(Inventory.Read(to), beforeTo),
                $"moving {what}", cfg.MoveTimeoutMs, soft: true);
            w.IsMove = true;
            yield return w;
            if (w.Succeeded)
            {
                if (beforeTo != null && beforeTo.Value.Key == before.Value.Key)
                {
                    // A merge onto a stack of the same item: both slots together must still hold the same amount.
                    var key = before.Value.Key;
                    var max = Inventory.Meta(key.ItemId).StackSize;
                    var sum = before.Value.Qty + beforeTo.Value.Qty;
                    int Qty(SlotRef r) => Inventory.Read(r) is { } x && x.Key == key ? x.Qty : 0;
                    var settle = Until(() => Qty(from) + Qty(to) == sum && Qty(to) <= max,
                        $"checking merge of {what}", 2000, soft: true);
                    yield return settle;
                    if (!settle.Succeeded)
                        throw new InvalidOperationException(
                            $"Merge check failed for {what}: expected {sum} in total, now {Qty(from)} + {Qty(to)}. Stopped to protect your items.");
                    if (sum > max && (Qty(to) != max || Qty(from) != sum - max))
                    {
                        overflowMergeWorks = false;
                        SayError($"Combining over the stack limit did not work as expected for {what} " +
                                 $"({Qty(from)} + {Qty(to)}); totals are fine. Falling back to safe merges for the rest of this run.");
                    }
                }
                // No delay here: the caller books the move first, then waits.
                log?.Info($"  ok: {Where(from)} now {Desc(Inventory.Read(from))}, {Where(to)} now {Desc(Inventory.Read(to))}");
                movesThisVisit++;
                result(true);
                yield break;
            }
            log?.Warn($"Move of {what} did not register (try {attempt}/{cfg.MoveRetries}).");
        }

        skips++;
        skipped.Add(what);
        SayError($"Skipped {what} after {cfg.MoveRetries} tries.");
        result(false);
        if (skips >= cfg.MaxSkipsPerRun)
            throw new InvalidOperationException($"{skips} items skipped in this run; stopping.");
    }

    /// <summary>
    /// Merge partial stacks of the same item inside the open retainer.
    /// With "combine fully" on, the smallest partial goes onto the largest even past the stack limit
    /// (the game fills the target to the limit and leaves the rest), so at most one partial stack remains.
    /// Otherwise only merges whose result fits in one stack.
    /// </summary>
    private IEnumerable<Wait> MergeInside(ulong retainerId)
    {
        var failed = new HashSet<SlotRef>();
        for (var guard = 0; guard < 400; guard++)
        {
            (StackInfo Src, StackInfo Dst)? pick = null;
            foreach (var g in Inventory.SortableStacks(Inventory.RetainerPages).GroupBy(st => st.Key))
            {
                var max = Inventory.Meta(g.Key.ItemId).StackSize;
                var partials = g.Where(st => st.Quantity < max && !failed.Contains(st.Where))
                                .OrderBy(st => st.Quantity).ToList();
                if (partials.Count < 2) continue;
                var src = partials[0];
                var dst = partials.Skip(1).Where(st => CombineFully || st.Quantity + src.Quantity <= max)
                                  .OrderByDescending(st => st.Quantity).FirstOrDefault();
                if (dst != null) { pick = (src, dst); break; }
            }
            if (pick == null) yield break;

            var (s, d) = pick.Value;
            var ok = false;
            foreach (var w in MoveWithRetry(s.Where, d.Where, $"{Name(s.Key)} (merge)", r => ok = r)) yield return w;
            if (ok) merges++;
            else failed.Add(s.Where);
            yield return HumanDelay();
        }
    }

    private int returned;
    /// <summary>Stacks taken out of a retainer into the bags. Counts as progress: their target may come later in the order.</summary>
    private int pickedUp;

    /// <summary>
    /// One visit to the open retainer, step by step:
    /// 1. put in a carried stack that belongs here and fits;
    /// 2. otherwise take out a stack that belongs elsewhere. Normally one bag slot stays free as a swap slot;
    ///    it may be used when stacks are waiting to come in here, so a full retainer can swap.
    /// Repeats until neither is possible. Carried stacks that can't come in and won't get room
    /// (nothing left to take out here) move on to the next retainer in their list, or go home.
    /// </summary>
    private IEnumerable<Wait> Visit(ulong retainerId)
    {
        var failedOut = new HashSet<SlotRef>();
        var failedIn = new HashSet<SlotRef>();
        for (var guard = 0; guard < 800; guard++)
        {
            // 1. Deposit one.
            var inc = carried.Where(c => c.Value.Target == retainerId && !failedIn.Contains(c.Key)).ToList();
            var depositedOne = false;
            foreach (var (bagSlot, c) in inc)
            {
                var have = Inventory.Read(bagSlot);
                if (have == null || have.Value.Key != c.Key) { carried.Remove(bagSlot); continue; }
                var dest = DepositSlot(c.Key, have.Value.Qty);
                if (dest == null) continue;
                var ok = false;
                foreach (var w in MoveWithRetry(bagSlot, dest.Value, Name(c.Key), r => ok = r)) yield return w;
                if (!ok) { failedIn.Add(bagSlot); depositedOne = true; break; }
                var after = Inventory.Read(bagSlot);
                if (after == null || after.Value.Key != c.Key)
                {
                    carried.Remove(bagSlot);
                    if (c.Returning) returned++; else stacksMoved++;
                }
                depositedOne = true;
                yield return HumanDelay();
                break;
            }
            if (depositedOne) continue;

            // 2. Collect one (the swap slot may be used only when stacks are waiting to come in here).
            var waitingHere = carried.Values.Any(c => c.Target == retainerId);
            var room = BagRoom();
            if (room > 1 || (room > 0 && (waitingHere || carried.Count == 0)))
            {
                var stack = Inventory.SortableStacks(Inventory.RetainerPages)
                    .FirstOrDefault(st => !failedOut.Contains(st.Where)
                                          && plan.Target.TryGetValue(st.Key, out var t) && t != retainerId
                                          && !(Inventory.Meta(st.Key.ItemId).IsUnique && Inventory.Contains(Inventory.PlayerBags, st.Key.ItemId)));
                if (stack != null)
                {
                    var bag = Inventory.FirstEmpty(Inventory.PlayerBags);
                    if (bag != null)
                    {
                        var ok = false;
                        foreach (var w in MoveWithRetry(stack.Where, bag.Value, Name(stack.Key), r => ok = r)) yield return w;
                        if (!ok) { failedOut.Add(stack.Where); continue; }
                        var landed = Inventory.Read(bag.Value);
                        if (landed != null && landed.Value.Key == stack.Key)
                        {
                            carried[bag.Value] = new Carried { Key = stack.Key, Target = plan.Target[stack.Key], Source = retainerId };
                            pickedUp++;
                        }
                        else
                        {
                            SayError($"{Name(stack.Key)} left the retainer but did not land in the expected bag slot. It is in your inventory; check your bags.");
                            leftInBags.Add(Name(stack.Key));
                            failedOut.Add(stack.Where);
                        }
                        yield return HumanDelay();
                        continue;
                    }
                }
            }

            // 3. Nothing more to do here. Stacks waiting for this retainer that still don't fit, while nothing is
            //    left to take out, move on to the next retainer in their list, or go home.
            var stillOutgoing = Inventory.SortableStacks(Inventory.RetainerPages)
                .Any(st => plan.Target.TryGetValue(st.Key, out var t) && t != retainerId);
            if (!stillOutgoing)
            {
                foreach (var (slot, c) in carried.Where(x => x.Value.Target == retainerId).ToList())
                {
                    if (Inventory.Read(slot) is not { } h) continue;
                    if (DepositSlot(c.Key, h.Qty) != null) continue;
                    Redirect(c, retainerId);
                }
            }
            yield break;
        }
    }

    /// <summary>Where a carried stack can go in the open retainer: a stack of the same item with room, else an empty slot.</summary>
    private SlotRef? DepositSlot(ItemKey key, int adding)
    {
        var max = Inventory.Meta(key.ItemId).StackSize;
        return Inventory.SortableStacks(Inventory.RetainerPages)
                   .Where(st => st.Key == key && st.Quantity < max && (CombineFully || st.Quantity + adding <= max))
                   .OrderByDescending(st => st.Quantity)
                   .Select(st => (SlotRef?)st.Where).FirstOrDefault()
               ?? Inventory.FirstEmpty(Inventory.RetainerPages);
    }

    /// <summary>A full target: try the next retainer in the item's own list; if none, send it home.</summary>
    private void Redirect(Carried c, ulong fullRetainer)
    {
        if (c.Returning)
        {
            c.Target = 0; // home is full too: it stays in the bags (reported at the end)
            log?.Warn($"No room to return {Name(c.Key)} to where it came from; it stays in your bags.");
            return;
        }
        var km = Inventory.Meta(c.Key.ItemId);
        var list = Planner.TargetList(ch, km.Category, snaps, km.Kind);
        var next = list.SkipWhile(id => id != fullRetainer).Skip(1).FirstOrDefault();
        if (next != 0 && next != c.Source)
        {
            c.Target = next;
            log?.Info($"{snaps.First(sn => sn.Id == fullRetainer).Name} is full; {Name(c.Key)} goes to {snaps.First(sn => sn.Id == next).Name} instead.");
        }
        else
        {
            c.Returning = true;
            c.Target = c.Source;
            log?.Info($"No room for {Name(c.Key)} on its retainers; it goes back to {snaps.First(sn => sn.Id == c.Source).Name}.");
        }
    }

    // ---------- report ----------

    /// <summary>Slots each category needs once fully stacked, over all retainers (for the layout suggestion).</summary>
    private void RecordCategoryNeed()
    {
        var qty = new Dictionary<ItemKey, int>();
        foreach (var sn in snaps)
        foreach (var st in sn.Stacks)
            qty[st.Key] = qty.GetValueOrDefault(st.Key) + st.Quantity;
        ch.CategoryNeed = qty
            .GroupBy(kv => Inventory.Meta(kv.Key.ItemId).Category.Name)
            .ToDictionary(g => g.Key, g => g.Sum(kv => Planner.SlotsNeeded(kv.Value, Inventory.Meta(kv.Key.ItemId).StackSize)));
        ch.CategoryNeedUpdated = DateTime.Now;
        Plugin.SaveConfig();
    }

    private void Report(string? error)
    {
        if (scanOnly)
        {
            if (error != null) SayError($"Scan stopped: {error}");
            return;
        }
        if (RecordOpenRetainer()) Audit();
        else SayError("Item check skipped: a retainer window closed before LunaSort could re-read it. " +
                      "Open that retainer and check it; the run log shows every move that was made.");

        foreach (var (slot, c) in carried)
            if (Inventory.Read(slot) is { } r && r.Key == c.Key)
                leftInBags.Add($"{Name(c.Key)} ×{r.Qty}");
        if (returned > 0)
            Say($"{returned} stack(s) had no room on their retainers and went back to where they came from.");

        var msg = $"Done: {stacksMoved} stacks moved, {merges} merges.";
        if (error != null) msg = $"Stopped: {error} {stacksMoved} stacks moved, {merges} merges so far.";
        if (error != null) SayError(msg); else Say(msg);
        if (skipped.Count > 0) Say($"Skipped: {string.Join(", ", skipped)}");
        if (leftInBags.Count > 0) Say($"In your bags now: {string.Join(", ", leftInBags.Distinct())}");
        if (log?.FilePath != null) Plugin.Chat.Print($"[LunaSort] Run log: {log.FilePath}");
        Plugin.SaveConfig();
    }

    /// <summary>
    /// Item check: per item, the total over every scanned retainer plus your bags must be the same
    /// before and after the run. Retainers keep their last-read contents, so no extra visits are needed.
    /// </summary>
    private void Audit()
    {
        if (firstSeen.Count == 0) return;
        var before = new Dictionary<ItemKey, long>(bagsBefore);
        var after = Totals(Inventory.PlayerBags);
        foreach (var id in firstSeen.Keys)
        {
            foreach (var (k, q) in firstSeen[id]) before[k] = before.GetValueOrDefault(k) + q;
            foreach (var (k, q) in lastSeen[id]) after[k] = after.GetValueOrDefault(k) + q;
        }

        var diffs = before.Keys.Union(after.Keys)
            .Select(k => (k, b: before.GetValueOrDefault(k), a: after.GetValueOrDefault(k)))
            .Where(x => x.b != x.a).ToList();

        if (diffs.Count == 0)
        {
            Say($"Item check OK: {before.Count} different items, every total unchanged ({firstSeen.Count} retainers + bags).");
            return;
        }
        SayError($"ITEM CHECK FAILED for {diffs.Count} item(s). Please send me the run log.");
        foreach (var (k, b, a) in diffs)
            SayError($"  {Name(k)}: before {b}, after {a} ({(a - b):+#;-#;0})");
    }
}
