using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Interface.ImGuiNotification;
using FFXIVClientStructs.FFXIV.Client.UI;
using Lumina.Excel.Sheets;

namespace LunaSort;

public enum MarketScope { World, DataCenter, Region }

/// <summary>Order matters (saved as numbers); add new ones at the end.</summary>
public enum WatchCondition { BelowPrice, BelowPercentOfAverage, AbovePrice, WatchOnly }

/// <summary>One watched item. Shared by all characters on this PC.</summary>
[Serializable]
public class PriceWatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public uint ItemId { get; set; }
    public string ItemName { get; set; } = "";
    public bool Hq { get; set; }
    public MarketScope Scope { get; set; } = MarketScope.Region;
    public WatchCondition Condition { get; set; } = WatchCondition.BelowPrice;
    /// <summary>Gil for the price conditions; percent for BelowPercentOfAverage.</summary>
    public long Value { get; set; }
    public bool Enabled { get; set; } = true;

    // State (filled by the checker)
    public long LastPrice { get; set; }
    public long LastAverage { get; set; }
    /// <summary>Units sold per day (Universalis estimate, same scope).</summary>
    public double LastVelocity { get; set; }
    public string LastWhere { get; set; } = "";
    /// <summary>World with the cheapest listing (for data center / region watches).</summary>
    public string LastWorld { get; set; } = "";
    public DateTime? LastChecked { get; set; }
    public DateTime? LastPing { get; set; }
    public long LastPingPrice { get; set; }
}

/// <summary>
/// Lightweight market price watcher using the public Universalis API (aggregated endpoint, cached data,
/// up to 100 items per call). Written from scratch for LunaSort; the approach follows AetherLove's alert
/// service, whose code (AGPL) is not copied.
/// Runs on a timer only while logged in and with at least one enabled watch; reads no game memory
/// except the player's current world, and writes nothing to the game.
/// </summary>
public sealed class MarketWatch : IDisposable
{
    private const string BaseUrl = "https://universalis.app/api/v2/aggregated/";
    private const int MaxIdsPerCall = 100;

    internal static readonly HttpClient Http = CreateClient();
    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim checking = new(1, 1);
    private int consecutiveFailures;
    private DateTime pausedUntil = DateTime.MinValue;
    private DateTime nextCheck = DateTime.UtcNow.AddSeconds(30);

    public string Status { get; private set; } = "Waiting for the first check.";

    public MarketWatch()
    {
        _ = Task.Run(() => LoopAsync(cts.Token));
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        }) { Timeout = TimeSpan.FromSeconds(15) };
        var v = typeof(MarketWatch).Assembly.GetName().Version?.ToString(3) ?? "0";
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", $"LunaSort/{v} (Dalamud plugin; github.com/rengoinbush/LunaSort)");
        return c;
    }

    public void Dispose()
    {
        cts.Cancel();
        cts.Dispose();
    }

    /// <summary>Ask for a check as soon as possible (button / command).</summary>
    public void CheckSoon() => nextCheck = DateTime.UtcNow;

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                if (DateTime.UtcNow < nextCheck) continue;
                var minutes = Math.Max(2, Plugin.Config.MarketIntervalMinutes);
                nextCheck = DateTime.UtcNow.AddMinutes(minutes);
                await CheckAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Plugin.Log.Warning(e, "[LunaSort] Market check failed.");
                Status = $"Last check failed: {e.Message}";
            }
        }
    }

    private sealed record Location(string World, string DataCenter, string Region);

    private async Task CheckAsync(CancellationToken ct)
    {
        // Snapshot on the framework thread, where the settings window edits the list.
        var watches = await Plugin.Framework.RunOnFrameworkThread(
            () => Plugin.Config.Watches.Where(w => w.Enabled && w.ItemId != 0).ToList()).ConfigureAwait(false);
        if (watches.Count == 0)
        {
            Status = "No active watches.";
            return;
        }
        if (DateTime.UtcNow < pausedUntil)
        {
            Status = $"Paused after errors until {pausedUntil.ToLocalTime():t}.";
            return;
        }
        if (!await checking.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var loc = await Plugin.Framework.RunOnFrameworkThread(CurrentLocation).ConfigureAwait(false);
            if (loc == null)
            {
                Status = "Not logged in; prices are checked once you are.";
                return;
            }

            var pings = new List<(PriceWatch W, long Price)>();
            var worldNames = new DefaultNameMap();
            foreach (var group in watches.GroupBy(w => w.Scope))
            {
                var scopeName = group.Key switch
                {
                    MarketScope.World => loc.World,
                    MarketScope.DataCenter => loc.DataCenter,
                    _ => loc.Region,
                };
                foreach (var chunk in group.Select(w => w.ItemId).Distinct().Chunk(MaxIdsPerCall))
                {
                    var data = await FetchAsync(scopeName, chunk, ct).ConfigureAwait(false);
                    if (data == null) return; // error already recorded
                    foreach (var w in group.Where(w => chunk.Contains(w.ItemId)))
                    {
                        if (!data.TryGetValue((w.ItemId, w.Hq), out var p)) continue;
                        var key = group.Key switch
                        {
                            MarketScope.World => "world",
                            MarketScope.DataCenter => "dc",
                            _ => "region",
                        };
                        var price = p.Min.GetValueOrDefault(key);
                        var avg = p.Avg.GetValueOrDefault(key);
                        w.LastVelocity = p.Velocity.GetValueOrDefault(key);
                        w.LastChecked = DateTime.Now;
                        w.LastPrice = price;
                        w.LastAverage = avg;
                        w.LastWhere = scopeName;
                        w.LastWorld = group.Key == MarketScope.World ? scopeName : worldNames.GetValueOrDefault(p.MinWorld.GetValueOrDefault(key), "");
                        if (price <= 0 || w.Condition == WatchCondition.WatchOnly) continue; // no data, or no alerts wanted

                        if (!Meets(w, price, avg))
                        {
                            w.LastPingPrice = 0; // back outside the line: next crossing pings right away
                            continue;
                        }
                        var cooldown = TimeSpan.FromMinutes(Math.Max(0, Plugin.Config.MarketCooldownMinutes));
                        var first = w.LastPingPrice == 0;
                        var cooledDown = w.LastPing == null || DateTime.Now - w.LastPing.Value >= cooldown;
                        if (first || (cooledDown && price != w.LastPingPrice))
                        {
                            w.LastPing = DateTime.Now;
                            w.LastPingPrice = price;
                            pings.Add((w, price));
                        }
                    }
                }
            }

            Status = $"Last check {DateTime.Now:t}: {watches.Count} watch(es), {pings.Count} alert(s).";
            await Plugin.Framework.RunOnFrameworkThread(() =>
            {
                foreach (var (w, price) in pings) Deliver(w, price);
                Plugin.SaveConfig();
            }).ConfigureAwait(false);
        }
        finally
        {
            checking.Release();
        }
    }

    /// <summary>Lazy world-id → name cache for one check.</summary>
    private sealed class DefaultNameMap
    {
        private readonly Dictionary<uint, string> cache = new();
        public string GetValueOrDefault(uint id, string fallback)
        {
            if (id == 0) return fallback;
            if (!cache.TryGetValue(id, out var n)) cache[id] = n = WorldName(id);
            return n.Length > 0 ? n : fallback;
        }
    }

    public static bool Meets(PriceWatch w, long price, long average) => w.Condition switch
    {
        WatchCondition.BelowPrice => price <= w.Value,
        WatchCondition.AbovePrice => price >= w.Value,
        WatchCondition.BelowPercentOfAverage => average > 0 && price <= average * w.Value / 100.0,
        _ => false, // WatchOnly never alerts
    };

    public static string Describe(PriceWatch w) => w.Condition switch
    {
        WatchCondition.BelowPrice => $"at or below {w.Value:N0} gil",
        WatchCondition.AbovePrice => $"at or above {w.Value:N0} gil",
        WatchCondition.WatchOnly => "watch only (no alert)",
        _ => $"at or below {w.Value}% of average",
    };

    /// <summary>Current world, data center and Universalis region name (framework thread).</summary>
    private static Location? CurrentLocation()
    {
        if (!Plugin.ClientState.IsLoggedIn) return null;
        var world = Plugin.PlayerState.CurrentWorld;
        if (!world.IsValid) return null;
        var w = world.Value;
        var dc = w.DataCenter.Value;
        var region = dc.Region.RowId switch
        {
            1 => "Japan",
            2 => "North-America",
            3 => "Europe",
            4 => "Oceania",
            5 => "China",
            _ => "Europe",
        };
        return new Location(w.Name.ExtractText(), dc.Name.ExtractText(), region);
    }

    private sealed class Prices
    {
        public Dictionary<string, long> Min { get; } = new();
        public Dictionary<string, uint> MinWorld { get; } = new();
        public Dictionary<string, long> Avg { get; } = new();
        public Dictionary<string, double> Velocity { get; } = new();
    }

    /// <summary>GET /api/v2/aggregated/{scope}/{ids}. Returns null on failure (and backs off).</summary>
    private async Task<Dictionary<(uint, bool), Prices>?> FetchAsync(string scope, uint[] ids, CancellationToken ct)
    {
        var url = BaseUrl + Uri.EscapeDataString(scope) + "/" + string.Join(',', ids);
        try
        {
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode == (HttpStatusCode)429)
            {
                pausedUntil = DateTime.UtcNow.AddMinutes(2);
                Status = "Universalis asked us to slow down; pausing 2 minutes.";
                return null;
            }
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            consecutiveFailures = 0;
            return Parse(doc.RootElement);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            consecutiveFailures++;
            if (consecutiveFailures >= 3)
            {
                pausedUntil = DateTime.UtcNow.AddMinutes(5);
                consecutiveFailures = 0;
            }
            Plugin.Log.Warning($"[LunaSort] Universalis request failed ({scope}): {e.Message}");
            Status = $"Universalis didn't answer ({e.Message}). Will retry.";
            return null;
        }
    }

    /// <summary>Universalis aggregated format: results[].itemId, .nq/.hq.minListing/.averageSalePrice.{world,dc,region}.price</summary>
    private static Dictionary<(uint, bool), Prices> Parse(JsonElement root)
    {
        var d = new Dictionary<(uint, bool), Prices>();
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return d;
        foreach (var r in results.EnumerateArray())
        {
            if (!r.TryGetProperty("itemId", out var idEl) || !idEl.TryGetUInt32(out var id)) continue;
            foreach (var (prop, hq) in new[] { ("nq", false), ("hq", true) })
            {
                if (!r.TryGetProperty(prop, out var q)) continue;
                var p = new Prices();
                ReadTier(q, "minListing", p.Min, p.MinWorld);
                ReadTier(q, "averageSalePrice", p.Avg, null);
                ReadVelocity(q, p.Velocity);
                d[(id, hq)] = p;
            }
        }
        return d;
    }

    private static void ReadTier(JsonElement quality, string name, Dictionary<string, long> into, Dictionary<string, uint>? worlds)
    {
        if (!quality.TryGetProperty(name, out var tier) || tier.ValueKind != JsonValueKind.Object) return;
        foreach (var key in new[] { "world", "dc", "region" })
        {
            if (tier.TryGetProperty(key, out var e) && e.ValueKind == JsonValueKind.Object
                && e.TryGetProperty("price", out var pr) && pr.TryGetDouble(out var v))
            {
                into[key] = (long)Math.Round(v);
                if (worlds != null && e.TryGetProperty("worldId", out var wid) && wid.TryGetUInt32(out var w))
                    worlds[key] = w;
            }
        }
    }

    /// <summary>dailySaleVelocity.{world,dc,region}.quantity (units per day).</summary>
    private static void ReadVelocity(JsonElement quality, Dictionary<string, double> into)
    {
        if (!quality.TryGetProperty("dailySaleVelocity", out var tier) || tier.ValueKind != JsonValueKind.Object) return;
        foreach (var key in new[] { "world", "dc", "region" })
            if (tier.TryGetProperty(key, out var e) && e.ValueKind == JsonValueKind.Object
                && e.TryGetProperty("quantity", out var q) && q.TryGetDouble(out var v))
                into[key] = v;
    }

    /// <summary>World name from a world id (Lumina World sheet); empty when unknown.</summary>
    private static string WorldName(uint id)
    {
        if (id == 0) return "";
        var row = Plugin.Data.GetExcelSheet<World>().GetRowOrDefault(id);
        return row?.Name.ExtractText() ?? "";
    }

    /// <summary>"Lich (Europe)" for DC/region watches, or just the world for world watches.</summary>
    public static string Where(PriceWatch w) =>
        w.LastWorld.Length > 0 && w.LastWorld != w.LastWhere ? $"{w.LastWorld} ({w.LastWhere})" : w.LastWhere;

    /// <summary>Play a chat sound effect 1-16 (used for alerts and the preview button).</summary>
    public static void PlaySound(int se)
    {
        if (se is < 1 or > 16) return;
        try { UIGlobals.PlayChatSoundEffect((uint)se); }
        catch (Exception e) { Plugin.Log.Warning(e, "[LunaSort] Could not play the alert sound."); }
    }

    /// <summary>Chat line with an item link, a toast, and the chosen chat sound.</summary>
    private static unsafe void Deliver(PriceWatch w, long price)
    {
        var text = $"{w.ItemName}{(w.Hq ? " (HQ)" : "")} is {price:N0} gil on {Where(w)} " +
                   $"({Describe(w)}{(w.Condition == WatchCondition.BelowPercentOfAverage && w.LastAverage > 0 ? $"; average {w.LastAverage:N0}" : "")}).";
        try
        {
            var sb = new SeStringBuilder()
                .AddText("[LunaSort] Market: ")
                .AddItemLink(w.ItemId, w.Hq)
                .AddText($" is {price:N0} gil on {Where(w)} ({Describe(w)}).");
            Plugin.Chat.Print(sb.BuiltString);
        }
        catch
        {
            Plugin.Chat.Print($"[LunaSort] Market: {text}");
        }

        Plugin.Notifications.AddNotification(new Notification
        {
            Title = "LunaSort market alert",
            Content = text,
            Type = w.Condition == WatchCondition.AbovePrice ? NotificationType.Info : NotificationType.Success,
            InitialDuration = TimeSpan.FromSeconds(12),
        });

        PlaySound(Plugin.Config.MarketSound);
    }

    /// <summary>Items that can be sold on the market board, whose name contains the text (max 30).</summary>
    public static List<(uint Id, string Name, bool CanBeHq)> Search(string text)
    {
        var hits = new List<(uint, string, bool)>();
        foreach (var row in Plugin.Data.GetExcelSheet<Item>())
        {
            if (row.ItemSearchCategory.RowId == 0) continue; // not on the market board
            var name = row.Name.ExtractText();
            if (name.Length == 0 || !name.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            hits.Add((row.RowId, name, row.CanBeHq));
            if (hits.Count >= 30) break;
        }
        return hits;
    }
}
