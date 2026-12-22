using System.Text.Json;
using System.Text.Json.Serialization;
using Fulfillment.Core;

namespace Fulfillment.Lab;

public sealed record LogEntry(int Seq, DateTimeOffset At, string Method, string Path, int Status, string Summary, string? Detail);
public sealed record Problem(int Status, string Type, string Title, string Detail);
public sealed record ReceivedHook(string EventId, string Type, string OrderId, OrderStatus Status, DateTimeOffset At, bool SignatureOk, bool Duplicate);
public sealed record ReceiverAttempt(string EventId, string Type, string OrderId, DateTimeOffset At, bool Ok, string? Error);
public sealed record AttemptRecord(string EventId, string EventType, string OrderId, DateTimeOffset At, int Attempt, bool Ok, string? Error, DateTimeOffset? NextAt, bool Dead);
public sealed record LabStats(long Conflicts, long Replays, int Lost, int Delivered, int Failures, int Pending, int Dead);
public sealed record ReceiverState(bool Up, int FailNext, IReadOnlyList<ReceivedHook> Inbox);
public sealed record Snapshot(
    LabSettings Settings, DateTimeOffset Clock, bool Crashed,
    IReadOnlyList<InventoryItem> Inventory, IReadOnlyList<Order> Orders, IReadOnlyList<OrderEvent> Events,
    IReadOnlyList<Delivery> Deliveries, ReceiverState Receiver, LabStats Stats,
    IReadOnlyList<LogEntry> Log, IReadOnlyList<AttemptRecord> Attempts);

public sealed record BurstRequest(int Client, string? OrderId, OrderStatus Status, int Attempts, int Finished);
public sealed record BurstResult(string Sku, int Stock, IReadOnlyList<BurstRequest> Requests, int Allocated, int Backordered, int Oversold, int ReservedAfter, long Conflicts, Snapshot Snapshot);
public sealed record RetryResult(string Key, string RetryKey, Order First, Order Retry, bool Replayed, int OrdersCreated, int Reserved, Snapshot Snapshot);
public sealed record ActionResult(bool Ok, Order? Order, Problem? Problem, Snapshot Snapshot);
public sealed record TickResult(IReadOnlyList<AttemptRecord> Attempts, Snapshot Snapshot);
public sealed record CrashResult(bool Ok, Order? Order, Problem? Problem, int EventsAtRisk, int Lost, Snapshot Snapshot);

/// <summary>
/// Source-generated JSON, so serialization works after the WebAssembly build trims unused code
/// (reflection-based serialization is off there).
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Snapshot))]
[JsonSerializable(typeof(BurstResult))]
[JsonSerializable(typeof(RetryResult))]
[JsonSerializable(typeof(ActionResult))]
[JsonSerializable(typeof(TickResult))]
[JsonSerializable(typeof(CrashResult))]
[JsonSerializable(typeof(WebhookPayload))]
public sealed partial class LabJson : JsonSerializerContext;
