using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Fulfillment.Core;

/// <summary>
/// Traces and metrics through System.Diagnostics, the same sources OpenTelemetry collects from, so any
/// OpenTelemetry exporter (or dotnet-counters) can read them without the engine depending on one.
/// </summary>
public static class Telemetry
{
    public const string Name = "Fulfillment";
    public static readonly ActivitySource Source = new(Name);
    static readonly Meter Meter = new(Name);

    public static readonly Counter<long> OrdersPlaced = Meter.CreateCounter<long>("fulfillment.orders.placed", description: "Orders accepted, tagged by the status they landed in.");
    public static readonly Counter<long> CommitConflicts = Meter.CreateCounter<long>("fulfillment.commit.conflicts", description: "Commits refused because another request changed the same rows first; each is retried.");
    public static readonly Counter<long> IdempotentReplays = Meter.CreateCounter<long>("fulfillment.idempotency.replays", description: "Retried requests answered from the original response instead of creating a duplicate.");
    public static readonly Counter<long> WebhookAttempts = Meter.CreateCounter<long>("fulfillment.webhooks.attempts", description: "Webhook delivery attempts, tagged by outcome.");

    /// <summary>Running totals for the API's /v1/stats endpoint and the demo.</summary>
    public static class Totals
    {
        static long _conflicts, _replays, _delivered, _failed;
        public static long Conflicts => Interlocked.Read(ref _conflicts);
        public static long Replays => Interlocked.Read(ref _replays);
        public static long Delivered => Interlocked.Read(ref _delivered);
        public static long Failed => Interlocked.Read(ref _failed);
        internal static void Conflict() { Interlocked.Increment(ref _conflicts); CommitConflicts.Add(1); }
        internal static void Replay() { Interlocked.Increment(ref _replays); IdempotentReplays.Add(1); }
        internal static void Attempt(bool ok)
        {
            Interlocked.Increment(ref ok ? ref _delivered : ref _failed);
            WebhookAttempts.Add(1, new KeyValuePair<string, object?>("outcome", ok ? "delivered" : "failed"));
        }
    }
}
