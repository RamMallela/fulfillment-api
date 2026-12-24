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
    public Task<Result<PlaceOrderResult>> PlaceOrder(string clientId, string idempotencyKey, IReadOnlyList<OrderLine> lines, CancellationToken ct = default) =>
        PlaceOrder(clientId, idempotencyKey, new OrderRequest(lines), ct);

    public async Task<Result<PlaceOrderResult>> PlaceOrder(string clientId, string idempotencyKey, OrderRequest request, CancellationToken ct = default)
    {
        using var activity = Telemetry.Source.StartActivity("PlaceOrder");
        activity?.SetTag("client.id", clientId);

        var lines = request.Lines;
        var problems = Validate(idempotencyKey, lines);
        ValidateDetails(request, problems);
        if (problems.Count > 0) return Result<PlaceOrderResult>.Fail(ErrorKind.Validation, "The order isn't valid.", problems);
        var merged = Merge(lines);
        var reference = string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference.Trim();
        var shipTo = request.ShipTo is { } a ? a with { Country = a.Country.Trim().ToUpperInvariant() } : null;
        var hash = Hash(merged, reference, shipTo);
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
            var order = new Order(id, clientId, merged, OrderStatus.Received, 1, now, [new StatusChange(OrderStatus.Received, now, null)], reference, shipTo);
            var changes = new Changeset();

            var short_ = merged.Zip(items).Where(p => p.Second.Available < p.First.Quantity).ToList();
            if (short_.Count == 0)
            {
                foreach (var (line, item) in merged.Zip(items))
                {
                    var next = item with { Reserved = item.Reserved + line.Quantity, Version = item.Version + 1 };
                    changes.Inventory.Add(new(next, item.Version));
                    Record(changes, item, next, "allocate", now, id, actor: Actor ?? clientId);
                }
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
    public Task<Result<Order>> Act(string orderId, OrderAction action, long? expectedVersion = null, CancellationToken ct = default) =>
        Act(orderId, action, expectedVersion, null, ct);

    /// <summary>Moves an order one step. Shipping can carry the carrier, tracking number and packages.</summary>
    public async Task<Result<Order>> Act(string orderId, OrderAction action, long? expectedVersion, ShipmentDetails? shipment, CancellationToken ct = default)
    {
        if (shipment is not null)
        {
            if (action != OrderAction.Ship)
                return Result<Order>.Fail(ErrorKind.Validation, "Only shipping takes shipment details.", new Dictionary<string, string[]> { ["shipment"] = [$"Send shipment details with ship, not {action.ToString().ToLowerInvariant()}."] });
            var problems = ValidateShipment(shipment);
            if (problems.Count > 0) return Result<Order>.Fail(ErrorKind.Validation, "The shipment details aren't valid.", problems);
        }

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
                    var next = (action == OrderAction.Ship
                        ? item with { OnHand = item.OnHand - line.Quantity, Reserved = item.Reserved - line.Quantity }
                        : item with { Reserved = item.Reserved - line.Quantity }) with { Version = item.Version + 1 };
                    changes.Inventory.Add(new(next, item.Version));
                    Record(changes, item, next, action == OrderAction.Ship ? "ship" : "release", now, order.Id);
                }
            }
            var updated = order.With(to, now) with { Version = order.Version + 1 };
            if (action == OrderAction.Ship && shipment is not null)
                updated = updated with
                {
                    Shipment = new Shipment(shipment.Carrier.Trim(), shipment.TrackingNumber.Trim(), shipment.Service?.Trim(), shipment.TrackingUrl?.Trim(), shipment.Packages ?? [], now),
                };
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
            var restocked = item with { OnHand = item.OnHand + quantity, Version = item.Version + 1 };
            changes.Inventory.Add(new(restocked, item.Version));
            Record(changes, item, restocked, "restock", clock.GetUtcNow());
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
                {
                    var next = item with { Reserved = item.Reserved + line.Quantity, Version = item.Version + 1 };
                    changes.Inventory.Add(new(next, item.Version));
                    Record(changes, item, next, "allocate", now, order.Id, "Backorder filled");
                }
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

    // The request's fingerprint, so a key reused for a different order is caught. Lines-only orders hash
    // exactly as they always have.
    static string Hash(IEnumerable<OrderLine> lines, string? reference, Address? shipTo)
    {
        var text = string.Join(";", lines.Select(l => $"{l.Sku}:{l.Quantity}"));
        if (reference is not null) text += "|ref:" + reference;
        if (shipTo is not null) text += "|to:" + System.Text.Json.JsonSerializer.Serialize(shipTo);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    static void ValidateDetails(OrderRequest r, Dictionary<string, string[]> p)
    {
        if (r.Reference is { Length: > 100 }) p["reference"] = ["Keep the reference to 100 characters."];
        if (r.ShipTo is not { } a) return;
        void Need(string field, string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) p[$"shipTo.{field}"] = ["Required."];
            else if (value.Length > max) p[$"shipTo.{field}"] = [$"Keep it to {max} characters."];
        }
        void Max(string field, string? value, int max)
        {
            if (value is { } v && v.Length > max) p[$"shipTo.{field}"] = [$"Keep it to {max} characters."];
        }
        Need("name", a.Name, 200);
        Need("line1", a.Line1, 200);
        Max("line2", a.Line2, 200);
        Need("city", a.City, 100);
        Max("region", a.Region, 100);
        Need("postalCode", a.PostalCode, 20);
        Max("phone", a.Phone, 40);
        if (a.Country is null || a.Country.Trim().Length != 2 || !a.Country.Trim().All(char.IsAsciiLetter))
            p["shipTo.country"] = ["Use a two-letter country code, like US or IN."];
    }

    /// <summary>Who is making changes through this service, recorded in the stock history (the API sets the calling client).</summary>
    public string? Actor { get; init; }

    void Record(Changeset c, InventoryItem before, InventoryItem after, string kind, DateTimeOffset now, string? orderId = null, string? note = null, string? actor = null) =>
        c.Movements.Add(new StockMovement("mov_" + Guid.CreateVersion7().ToString("N"), after.Sku, kind,
            after.OnHand - before.OnHand, after.Reserved - before.Reserved, after.OnHand, after.Reserved, orderId, note, actor ?? Actor, now));

    static Dictionary<string, string[]> ValidateShipment(ShipmentDetails d)
    {
        var p = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(d.Carrier)) p["shipment.carrier"] = ["Name the carrier (for example UPS, FedEx, USPS, DHL)."];
        else if (d.Carrier.Length > 50) p["shipment.carrier"] = ["Keep the carrier to 50 characters."];
        if (string.IsNullOrWhiteSpace(d.TrackingNumber)) p["shipment.trackingNumber"] = ["Give the tracking number (or the carrier's reference)."];
        else if (d.TrackingNumber.Length > 100) p["shipment.trackingNumber"] = ["Keep the tracking number to 100 characters."];
        if (d.Service is { Length: > 50 }) p["shipment.service"] = ["Keep the service to 50 characters."];
        if (d.TrackingUrl is { } url && (url.Length > 500 || !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)))
            p["shipment.trackingUrl"] = ["Use a full http(s) link, up to 500 characters."];
        if (d.Packages is { Count: > 100 }) p["shipment.packages"] = ["At most 100 packages per shipment."];
        else if (d.Packages is { } packages)
            for (var i = 0; i < packages.Count; i++)
            {
                var k = packages[i];
                if (k.WeightGrams is < 1 or > 2_000_000) p[$"shipment.packages[{i}].weightGrams"] = ["Weight is in grams, between 1 and 2,000,000."];
                foreach (var (name, v) in new[] { ("lengthMm", k.LengthMm), ("widthMm", k.WidthMm), ("heightMm", k.HeightMm) })
                    if (v is < 1 or > 10_000) p[$"shipment.packages[{i}].{name}"] = ["Sizes are in millimetres, between 1 and 10,000."];
            }
        return p;
    }

    /* ---------- Products and stock corrections ---------- */

    /// <summary>A SKU: letters, digits, dots, dashes and underscores, starting with a letter or digit.</summary>
    public static bool IsValidSku(string sku) =>
        sku.Length is >= 1 and <= 64 && char.IsAsciiLetterOrDigit(sku[0]) && sku.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>Adds a SKU with no stock, or renames an existing one. Stock is never touched here.</summary>
    public async Task<Result<(InventoryItem Item, bool Created)>> UpsertProduct(string sku, string name, CancellationToken ct = default)
    {
        sku = (sku ?? "").Trim().ToUpperInvariant();
        var p = new Dictionary<string, string[]>();
        if (!IsValidSku(sku)) p["sku"] = ["A SKU is 1 to 64 letters, digits, dots, dashes or underscores, starting with a letter or digit."];
        if (string.IsNullOrWhiteSpace(name)) p["name"] = ["Give the product a name."];
        else if (name.Length > 200) p["name"] = ["Keep the name to 200 characters."];
        if (p.Count > 0) return Result<(InventoryItem, bool)>.Fail(ErrorKind.Validation, "The product isn't valid.", p);
        name = name.Trim();

        for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
        {
            var item = await store.GetInventory(sku, ct);
            if (item is not null && item.Name == name) return Result<(InventoryItem, bool)>.Success((item, false));
            var next = item is null ? new InventoryItem(sku, name, 0, 0, 1) : item with { Name = name, Version = item.Version + 1 };
            var changes = new Changeset();
            changes.Inventory.Add(new(next, item?.Version));
            if (await store.Commit(changes, ct) == CommitStatus.Committed) return Result<(InventoryItem, bool)>.Success((next, item is null));
            await Lost(attempt, ct);
        }
        return Result<(InventoryItem, bool)>.Fail(ErrorKind.Contention, "Too many simultaneous changes to this SKU. Retry.");
    }

    /// <summary>
    /// Corrects on-hand stock after a count, damage or loss. A correction can't take away units that are
    /// promised to orders: cancel or reallocate those first. Found units go to waiting backorders, like a restock.
    /// </summary>
    public async Task<Result<RestockResult>> Adjust(string sku, int delta, string reason, CancellationToken ct = default)
    {
        var p = new Dictionary<string, string[]>();
        if (delta == 0 || Math.Abs(delta) > 100_000) p["delta"] = ["Change on-hand stock by between 1 and 100,000 units, up or down."];
        if (string.IsNullOrWhiteSpace(reason)) p["reason"] = ["Say why (a cycle count, damage, loss), so the change can be explained later."];
        else if (reason.Length > 200) p["reason"] = ["Keep the reason to 200 characters."];
        if (p.Count > 0) return Result<RestockResult>.Fail(ErrorKind.Validation, "The adjustment isn't valid.", p);

        for (var attempt = 1; attempt <= _opt.MaxAttempts; attempt++)
        {
            var item = await store.GetInventory(sku, ct);
            if (item is null) return Result<RestockResult>.Fail(ErrorKind.NotFound, $"There's no SKU '{sku}'.");
            var onHand = item.OnHand + delta;
            if (onHand < item.Reserved)
                return Result<RestockResult>.Fail(ErrorKind.InvalidTransition,
                    $"{item.Sku} has {item.OnHand} on hand and {item.Reserved} promised to orders, so on-hand can't go below {item.Reserved}. Cancel or ship those orders first.");
            var changes = new Changeset();
            var adjusted = item with { OnHand = onHand, Version = item.Version + 1 };
            changes.Inventory.Add(new(adjusted, item.Version));
            Record(changes, item, adjusted, "adjust", clock.GetUtcNow(), note: reason.Trim());
            if (await store.Commit(changes, ct) == CommitStatus.Committed)
            {
                var allocated = delta > 0 ? await AllocateBackorders(item.Sku, ct) : Array.Empty<Order>();
                var after = await store.GetInventory(item.Sku, ct) ?? item;
                return Result<RestockResult>.Success(new(after, allocated));
            }
            await Lost(attempt, ct);
        }
        return Result<RestockResult>.Fail(ErrorKind.Contention, "Too many simultaneous changes to this SKU. Retry.");
    }
}
