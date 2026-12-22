using System.Text.Json;

namespace Fulfillment.Lab;

/// <summary>
/// The lab as string-in, JSON-out calls: what the control room page calls, in the browser through
/// WebAssembly exports (Fulfillment.Browser) or, while developing, over HTTP.
/// </summary>
public static class LabApi
{
    static LabSession? _lab;
    static LabSession Current => _lab ?? throw new InvalidOperationException("Call Reset first.");

    public static async Task<string> Reset(bool versionChecks, bool idempotency, bool outbox, int latencyMs)
    {
        _lab = await LabSession.Create(new LabSettings(versionChecks, idempotency, outbox, latencyMs));
        return JsonSerializer.Serialize(await _lab.Snapshot(), LabJson.Default.Snapshot);
    }

    public static async Task<string> Snapshot() => JsonSerializer.Serialize(await Current.Snapshot(), LabJson.Default.Snapshot);
    public static async Task<string> Burst(string sku, int clients) => JsonSerializer.Serialize(await Current.Burst(sku, clients), LabJson.Default.BurstResult);
    public static async Task<string> LostResponse(string sku, int qty) => JsonSerializer.Serialize(await Current.LostResponse(sku, qty), LabJson.Default.RetryResult);
    public static async Task<string> ReuseKey() => JsonSerializer.Serialize(await Current.ReuseKey(), LabJson.Default.ActionResult);
    public static async Task<string> Place(string sku, int qty) => JsonSerializer.Serialize(await Current.Place(sku, qty), LabJson.Default.ActionResult);
    public static async Task<string> Act(string orderId, string action, int ifMatch) => JsonSerializer.Serialize(await Current.Act(orderId, action, ifMatch), LabJson.Default.ActionResult);
    public static async Task<string> Restock(string sku, int qty) => JsonSerializer.Serialize(await Current.Restock(sku, qty), LabJson.Default.ActionResult);
    public static async Task<string> CrashAfter(string orderId, string action) => JsonSerializer.Serialize(await Current.CrashAfter(orderId, action), LabJson.Default.CrashResult);
    public static async Task<string> Restart() => JsonSerializer.Serialize(await Current.Restart(), LabJson.Default.TickResult);
    public static async Task<string> SetReceiver(bool up, int failNext) => JsonSerializer.Serialize(await Current.SetReceiver(up, failNext), LabJson.Default.Snapshot);
    public static async Task<string> Tick(int seconds) => JsonSerializer.Serialize(await Current.Tick(seconds), LabJson.Default.TickResult);
}
