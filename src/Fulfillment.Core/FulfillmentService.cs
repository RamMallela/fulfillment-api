using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Fulfillment.Core;

public sealed class ServiceOptions
{
    /// <summary>How many times a command retries after losing a race before giving up with Contention.</summary>
    public int MaxAttempts { get; set; } = 24;

    /// <summary>The longest pause between attempts. Pauses grow exponentially up to this.</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMilliseconds(100);
}

/// <summary>
/// The commands. Each one reads what it needs, decides, and commits every change in one atomic step
/// that checks the versions it read. If another request got there first, the commit is refused and the
/// command starts over from fresh data, so decisions are never made on stale stock.
/// </summary>
public sealed class FulfillmentService(IFulfillmentStore store, TimeProvider clock, ServiceOptions? options = null)
{
    readonly ServiceOptions _opt = options ?? new();

    public IFulfillmentStore Store => store;

    /* ---------- Placing an order ---------- */

    /// <summary>
    /// Accepts an order and reserves its stock if every line is available, or backorders it whole.
    /// The idempotency key makes this safe to retry: the same key and request get the original response.
    /// </summary>
    public async Task<Result<PlaceOrderResult>> PlaceOrder(string clientId, string idempotencyKey, IReadOnlyList<OrderLine> lines, CancellationToken ct = default)
    {
        using var activity = Telemetry.Source.StartActivity("PlaceOrder");
        activity?.SetTag("client.id", clientId);

        var problems = Validate(idempotencyKey, lines);
        if (problems.Count > 0) return Result<PlaceOrderResult>.Fail(ErrorKind.Validation, "The order isn't valid.", problems);
        var merged = Merge(lines);
        var hash = Hash(merged);
        string? id = null;

        for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
        {
            var seen = await store.GetIdempotency(clientId, idempotencyKey, ct);
            if (seen is not null)
            {
                if (seen.RequestHash != hash)
                    return Result<PlaceOrderResult>.Fail(ErrorKind.IdempotencyMismatch,
                        $"Idempotency-Key '{idempotencyKey}' was already used for a different order ({seen.Response.Id}). Use a new key for a new order.");
                Telemetry.Totals.Replay();
                activity?.SetTag("idempotency.replayed", true);
                return Result<PlaceOrderResult>.Success(new(seen.Response, Replayed: true, attempt));
            }

            var items = new List<InventoryItem>();
            foreach (var line in merged)
            {
                var item = await store.GetInventory(line.Sku, ct);
                if (item is null)
                    return Result<PlaceOrderResult>.Fail(ErrorKind.Validation, "The order isn't valid.",
                        new Dictionary<string, string[]> { [$"lines.{line.Sku}"] = [$"There's no SKU '{line.Sku}'."] });
                items.Add(item);
            }

            var now = clock.GetUtcNow();
            id ??= await store.NextOrderId(ct);
            var order = new Order(id, clientId, merged, OrderStatus.Received, 1, now, [new StatusChange(OrderStatus.Received, now, null)]);
            var changes = new Changeset();

            var short_ = merged.Zip(items).Where(p => p.Second.Available < p.First.Quantity).ToList();
            if (short_.Count == 0)
            {
                foreach (var (line, item) in merged.Zip(items))
                    changes.Inventory.Add(new(item with { Reserved = item.Reserved + line.Quantity, Version = item.Version + 1 }, item.Version));
                order = order.With(OrderStatus.Allocated, now);
            }
            else
            {
                var note = "Waiting for " + string.Join(", ", short_.Select(p => $"{p.First.Quantity - Math.Max(0, p.Second.Available)} × {p.First.Sku}"));
                order = order.With(OrderStatus.Backordered, now, note);
            }

            changes.Orders.Add(new(order, null));
            await Raise(changes, order, now, ct);
            changes.Idempotency = new IdempotencyRecord(clientId, idempotencyKey, hash, order, now);

            if (await store.Commit(changes, ct) == CommitStatus.Committed)
            {
                Telemetry.OrdersPlaced.Add(1, new KeyValuePair<string, object?>("status", order.Status.ToString()));
                activity?.SetTag("order.id", order.Id);
                activity?.SetTag("order.status", order.Status.ToString());
                return Result<PlaceOrderResult>.Success(new(order, Replayed: false, attempt));
            }
            await Lost(attempt, ct);
        }
        return Result<PlaceOrderResult>.Fail(ErrorKind.Contention, "Too many simultaneous changes to the same stock. Retry with the same Idempotency-Key.");
    }

    /* ---------- Moving an order along ---------- */

    /// <summary>
    /// Picks, packs, ships or cancels. With expectedVersion (from an If-Match header), the action only
    /// happens if nobody has changed the order since the caller last read it.
    /// </summary>
    public async Task<Result<Order>> Act(string orderId, OrderAction action, long? expectedVersion = null, CancellationToken ct = default)
    {
        using var activity = Telemetry.Source.StartActivity("Act");
        activity?.SetTag("order.id", orderId);
        activity?.SetTag("order.action", action.ToString());

        for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
        {
            var order = await store.GetOrder(orderId, ct);
            if (order is null) return Result<Order>.Fail(ErrorKind.NotFound, $"There's no order '{orderId}'.");
            if (expectedVersion is { } v && v != order.Version)
                return Result<Order>.Fail(ErrorKind.PreconditionFailed, $"The order changed since you read it (you have version {v}, it's now at {order.Version}). Read it again before acting.");
            if (!OrderRules.TryMove(order.Status, action, out var to))
                return Result<Order>.Fail(ErrorKind.InvalidTransition, OrderRules.Explain(order.Status, action));

            var now = clock.GetUtcNow();
            var changes = new Changeset();
            // Shipping takes the units out of the building; cancelling hands reserved units back.
            if (action == OrderAction.Ship || (action == OrderAction.Cancel && order.HoldsStock))
            {
                foreach (var line in order.Lines)
                {
                    var item = await store.GetInventory(line.Sku, ct) ?? throw new InvalidOperationException($"SKU {line.Sku} vanished.");
                    var next = action == OrderAction.Ship
                        ? item with { OnHand = item.OnHand - line.Quantity, Reserved = item.Reserved - line.Quantity }
                        : item with { Reserved = item.Reserved - line.Quantity };
                    changes.Inventory.Add(new(next with { Version = item.Version + 1 }, item.Version));
                }
            }
            var updated = order.With(to, now) with { Version = order.Version + 1 };
            changes.Orders.Add(new(updated, order.Version));
            await Raise(changes, updated, now, ct);

            if (await store.Commit(changes, ct) == CommitStatus.Committed)
            {
                if (action == OrderAction.Cancel && order.HoldsStock)
                    foreach (var line in order.Lines) await AllocateBackorders(line.Sku, ct);
                return Result<Order>.Success(updated);
            }
            await Lost(attempt, ct);
        }
        return Result<Order>.Fail(ErrorKind.Contention, "Too many simultaneous changes to this order. Retry.");
    }

    /* ---------- Stock ---------- */

    /// <summary>Receives stock, then allocates waiting backorders that include this SKU, oldest first.</summary>
    public async Task<Result<RestockResult>> Restock(string sku, int quantity, CancellationToken ct = default)
    {
        using var activity = Telemetry.Source.StartActivity("Restock");
        if (quantity is < 1 or > 100_000)
            return Result<RestockResult>.Fail(ErrorKind.Validation, "The restock isn't valid.", new Dictionary<string, string[]> { ["quantity"] = ["Quantity must be between 1 and 100,000."] });

        for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
        {
            var item = await store.GetInventory(sku, ct);
            if (item is null) return Result<RestockResult>.Fail(ErrorKind.NotFound, $"There's no SKU '{sku}'.");
            var changes = new Changeset();
            changes.Inventory.Add(new(item with { OnHand = item.OnHand + quantity, Version = item.Version + 1 }, item.Version));
            if (await store.Commit(changes, ct) == CommitStatus.Committed)
            {
                var allocated = await AllocateBackorders(sku, ct);
                var after = await store.GetInventory(sku, ct) ?? item;
                return Result<RestockResult>.Success(new(after, allocated));
            }
            await Lost(attempt, ct);
        }
        return Result<RestockResult>.Fail(ErrorKind.Contention, "Too many simultaneous changes to this SKU. Retry.");
    }

    /// <summary>
    /// Allocates backordered orders containing this SKU, oldest first. An order that still can't be
    /// filled completely is skipped, so a large order waiting doesn't block smaller ones behind it.
    /// </summary>
    public async Task<IReadOnlyList<Order>> AllocateBackorders(string sku, CancellationToken ct = default)
    {
        var allocated = new List<Order>();
        foreach (var waiting in await store.Backordered(sku, ct))
        {
            for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
            {
                var order = await store.GetOrder(waiting.Id, ct);
                if (order is null || order.Status != OrderStatus.Backordered) break;
                var items = new List<InventoryItem>();
                foreach (var line in order.Lines) items.Add((await store.GetInventory(line.Sku, ct))!);
                if (order.Lines.Zip(items).Any(p => p.Second.Available < p.First.Quantity)) break;

                var now = clock.GetUtcNow();
                var changes = new Changeset();
                foreach (var (line, item) in order.Lines.Zip(items))
                    changes.Inventory.Add(new(item with { Reserved = item.Reserved + line.Quantity, Version = item.Version + 1 }, item.Version));
                var updated = order.With(OrderStatus.Allocated, now, "Stock arrived") with { Version = order.Version + 1 };
                changes.Orders.Add(new(updated, order.Version));
                await Raise(changes, updated, now, ct);
                if (await store.Commit(changes, ct) == CommitStatus.Committed) { allocated.Add(updated); break; }
                await Lost(attempt, ct);
            }
        }
        return allocated;
    }

    /* ---------- Webhooks ---------- */

    public async Task<Result<WebhookSubscription>> Subscribe(string url, string? secret, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return Result<WebhookSubscription>.Fail(ErrorKind.Validation, "The subscription isn't valid.", new Dictionary<string, string[]> { ["url"] = ["Use an absolute http or https URL."] });
        var sub = new WebhookSubscription("sub_" + Guid.CreateVersion7().ToString("N")[..12], uri.ToString(),
            string.IsNullOrWhiteSpace(secret) ? "whsec_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : secret, clock.GetUtcNow());
        await store.AddSubscription(sub, ct);
        return Result<WebhookSubscription>.Success(sub);
    }

    /// <summary>Adds the order's event, and one outbox delivery per subscriber, to the same commit.</summary>
    async Task Raise(Changeset changes, Order order, DateTimeOffset now, CancellationToken ct)
    {
        var evt = new OrderEvent("evt_" + Guid.CreateVersion7().ToString("N"), "order." + order.Status.ToString().ToLowerInvariant(), order.Id, order.Status, order.Version, now);
        changes.Events.Add(evt);
        foreach (var sub in await store.Subscriptions(ct))
            changes.Deliveries.Add(new Delivery("dlv_" + Guid.CreateVersion7().ToString("N"), evt.Id, sub.Id, DeliveryState.Pending, 0, now, null, null));
    }

    /* ---------- Helpers ---------- */

    /// <summary>After losing a race: a short, growing, randomized pause, so retries don't collide again in lockstep.</summary>
    /// <summary>
    /// After losing a race: pause for a random time up to 2 ms × 2^attempt, capped ("full jitter"). Without
    /// the spread, every loser retries at the same moment and they collide again, so a hot SKU with 200
    /// buyers would admit one winner per round. The load test measures this.
    /// </summary>
    Task Lost(int attempt, CancellationToken ct)
    {
        Telemetry.Totals.Conflict();
        Activity.Current?.AddEvent(new ActivityEvent("commit.conflict"));
        var ceiling = Math.Min(_opt.MaxBackoff.TotalMilliseconds, 2 * Math.Pow(2, attempt));
        return Task.Delay(TimeSpan.FromMilliseconds(1 + Random.Shared.NextDouble() * ceiling), ct);
    }

    static Dictionary<string, string[]> Validate(string key, IReadOnlyList<OrderLine>? lines)
    {
        var p = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(key)) p["Idempotency-Key"] = ["Send an Idempotency-Key header (a UUID works) so retries can't create duplicate orders."];
        else if (key.Length > 200) p["Idempotency-Key"] = ["Keep the Idempotency-Key under 200 characters."];
        if (lines is null || lines.Count == 0) p["lines"] = ["An order needs at least one line."];
        else if (lines.Count > OrderRules.MaxLines) p["lines"] = [$"An order can have at most {OrderRules.MaxLines} lines."];
        else
            for (var i = 0; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i].Sku)) p[$"lines[{i}].sku"] = ["Every line needs a SKU."];
                if (lines[i].Quantity is < 1 or > OrderRules.MaxQuantity) p[$"lines[{i}].quantity"] = [$"Quantity must be between 1 and {OrderRules.MaxQuantity}."];
            }
        return p;
    }

    /// <summary>One line per SKU, in a stable order, so equivalent requests hash the same.</summary>
    static List<OrderLine> Merge(IReadOnlyList<OrderLine> lines) =>
        lines.GroupBy(l => l.Sku.Trim().ToUpperInvariant())
            .Select(g => new OrderLine(g.Key, g.Sum(l => l.Quantity)))
            .OrderBy(l => l.Sku, StringComparer.Ordinal).ToList();

    static string Hash(IEnumerable<OrderLine> lines) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(";", lines.Select(l => $"{l.Sku}:{l.Quantity}")))));
}
