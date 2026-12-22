using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Fulfillment.Lab;

namespace Fulfillment.Browser;

/// <summary>The lab's calls, exported to JavaScript. Each returns a promise of a JSON string.</summary>
[SupportedOSPlatform("browser")]
public static partial class LabExports
{
    [JSExport] public static Task<string> Reset(bool versionChecks, bool idempotency, bool outbox, int latencyMs) => LabApi.Reset(versionChecks, idempotency, outbox, latencyMs);
    [JSExport] public static Task<string> Snapshot() => LabApi.Snapshot();
    [JSExport] public static Task<string> Burst(string sku, int clients) => LabApi.Burst(sku, clients);
    [JSExport] public static Task<string> LostResponse(string sku, int qty) => LabApi.LostResponse(sku, qty);
    [JSExport] public static Task<string> ReuseKey() => LabApi.ReuseKey();
    [JSExport] public static Task<string> Place(string sku, int qty) => LabApi.Place(sku, qty);
    [JSExport] public static Task<string> Act(string orderId, string action, int ifMatch) => LabApi.Act(orderId, action, ifMatch);
    [JSExport] public static Task<string> Restock(string sku, int qty) => LabApi.Restock(sku, qty);
    [JSExport] public static Task<string> CrashAfter(string orderId, string action) => LabApi.CrashAfter(orderId, action);
    [JSExport] public static Task<string> Restart() => LabApi.Restart();
    [JSExport] public static Task<string> SetReceiver(bool up, int failNext) => LabApi.SetReceiver(up, failNext);
    [JSExport] public static Task<string> Tick(int seconds) => LabApi.Tick(seconds);
}
