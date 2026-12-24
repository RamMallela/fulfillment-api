namespace Fulfillment.Core;

/// <summary>
/// A row to write and the version the writer read. ExpectedVersion is null for a new row. Value already
/// carries the new version (expected + 1).
/// </summary>
public readonly record struct Versioned<T>(T Value, long? ExpectedVersion);

/// <summary>
/// Everything one command changes, committed all-or-nothing: the order, the stock it reserves or
/// releases, the events it raises and their outbox deliveries, and the idempotency record that ties it
/// to the client's request. Because the events go in the same commit as the change, a crash can't leave
/// an order shipped with no "shipped" event, or an event for a change that never happened.
/// </summary>
public sealed class Changeset
{
    public List<Versioned<InventoryItem>> Inventory { get; } = [];
    public List<Versioned<Order>> Orders { get; } = [];
    public List<OrderEvent> Events { get; } = [];
    public List<Delivery> Deliveries { get; } = [];
    /// <summary>The stock history entries for this commit's inventory changes. Insert-only.</summary>
    public List<StockMovement> Movements { get; } = [];
    /// <summary>Insert-only: the commit fails if a record with this client and key already exists.</summary>
    public IdempotencyRecord? Idempotency { get; set; }
}

public enum CommitStatus { Committed, Conflict }

/// <summary>
/// Storage for the engine. Implementations must make <see cref="Commit"/> atomic and must refuse it when
/// any row's current version differs from the version the writer expected (optimistic concurrency).
/// </summary>
public interface IFulfillmentStore
{
    Task<InventoryItem?> GetInventory(string sku, CancellationToken ct = default);
    Task<IReadOnlyList<InventoryItem>> ListInventory(CancellationToken ct = default);
    Task<Order?> GetOrder(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Order>> ListOrders(OrderStatus? status, int limit, CancellationToken ct = default);
    /// <summary>Backordered orders that include this SKU, oldest first.</summary>
    Task<IReadOnlyList<Order>> Backordered(string sku, CancellationToken ct = default);
    Task<IdempotencyRecord?> GetIdempotency(string clientId, string key, CancellationToken ct = default);
    Task<string> NextOrderId(CancellationToken ct = default);
    Task<CommitStatus> Commit(Changeset changes, CancellationToken ct = default);

    Task<IReadOnlyList<WebhookSubscription>> Subscriptions(CancellationToken ct = default);
    Task AddSubscription(WebhookSubscription subscription, CancellationToken ct = default);
    Task<IReadOnlyList<OrderEvent>> ListEvents(int limit, CancellationToken ct = default);
    Task<OrderEvent?> GetEvent(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Delivery>> ListDeliveries(int limit, CancellationToken ct = default);
    /// <summary>A SKU's stock history, newest first.</summary>
    Task<IReadOnlyList<StockMovement>> ListMovements(string sku, int limit, CancellationToken ct = default);
    /// <summary>Pending deliveries whose next attempt is due, oldest first.</summary>
    Task<IReadOnlyList<Delivery>> DueDeliveries(DateTimeOffset now, int max, CancellationToken ct = default);
    Task UpdateDelivery(Delivery delivery, CancellationToken ct = default);
}

public sealed class InMemoryStoreOptions
{
    /// <summary>
    /// Refuse stale writes. Turn off only to demonstrate the race it prevents: without it, two requests
    /// that read the same stock both reserve it.
    /// </summary>
    public bool EnforceVersions { get; set; } = true;

    /// <summary>A delay on every read and commit, like a round trip to a database server.</summary>
    public TimeSpan Latency { get; set; } = TimeSpan.Zero;
}

/// <summary>
/// A thread-safe store in memory, for development, tests and the in-browser demo. It keeps the same
/// guarantees as the database store: atomic commits and version checks.
/// </summary>
public sealed class InMemoryStore(InMemoryStoreOptions? options = null) : IFulfillmentStore
{
    readonly InMemoryStoreOptions _opt = options ?? new();
    readonly Lock _gate = new();
    readonly Dictionary<string, InventoryItem> _inventory = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Order> _orders = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string, string), IdempotencyRecord> _idempotency = [];
    readonly List<WebhookSubscription> _subscriptions = [];
    readonly List<OrderEvent> _events = [];
    readonly Dictionary<string, Delivery> _deliveries = [];
    readonly List<StockMovement> _movements = [];
    long _nextOrder = 10000;

    public InMemoryStoreOptions Options => _opt;

    /// <summary>Adds or replaces a SKU's stock directly, for seeding.</summary>
    public void Seed(InventoryItem item)
    {
        lock (_gate) _inventory[item.Sku] = item;
    }

    Task Hop(CancellationToken ct) => _opt.Latency > TimeSpan.Zero ? Task.Delay(_opt.Latency, ct) : Task.CompletedTask;

    public async Task<InventoryItem?> GetInventory(string sku, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate) return _inventory.GetValueOrDefault(sku);
    }

    public async Task<IReadOnlyList<InventoryItem>> ListInventory(CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate) return _inventory.Values.OrderBy(i => i.Sku, StringComparer.Ordinal).ToList();
    }

    public async Task<Order?> GetOrder(string id, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate) return _orders.GetValueOrDefault(id);
    }

    public async Task<IReadOnlyList<Order>> ListOrders(OrderStatus? status, int limit, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate)
            return _orders.Values.Where(o => status is null || o.Status == status)
                .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id, StringComparer.Ordinal)
                .Take(limit).ToList();
    }

    public async Task<IReadOnlyList<Order>> Backordered(string sku, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate)
            return _orders.Values
                .Where(o => o.Status == OrderStatus.Backordered && o.Lines.Any(l => string.Equals(l.Sku, sku, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(o => o.CreatedAt).ThenBy(o => o.Id, StringComparer.Ordinal).ToList();
    }

    public async Task<IdempotencyRecord?> GetIdempotency(string clientId, string key, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate) return _idempotency.GetValueOrDefault((clientId, key));
    }

    public Task<string> NextOrderId(CancellationToken ct = default) =>
        Task.FromResult($"ORD-{Interlocked.Increment(ref _nextOrder)}");

    public async Task<CommitStatus> Commit(Changeset changes, CancellationToken ct = default)
    {
        await Hop(ct);
        lock (_gate)
        {
            // Check everything first, then write everything: all or nothing.
            if (_opt.EnforceVersions)
            {
                foreach (var (item, expected) in changes.Inventory)
                    if (!Matches(_inventory.GetValueOrDefault(item.Sku)?.Version, expected)) return CommitStatus.Conflict;
                foreach (var (order, expected) in changes.Orders)
                    if (!Matches(_orders.GetValueOrDefault(order.Id)?.Version, expected)) return CommitStatus.Conflict;
            }
            if (changes.Idempotency is { } rec && _idempotency.ContainsKey((rec.ClientId, rec.Key))) return CommitStatus.Conflict;

            foreach (var (item, _) in changes.Inventory) _inventory[item.Sku] = item;
            foreach (var (order, _) in changes.Orders) _orders[order.Id] = order;
            _events.AddRange(changes.Events);
            foreach (var d in changes.Deliveries) _deliveries[d.Id] = d;
            _movements.AddRange(changes.Movements);
            if (changes.Idempotency is { } r) _idempotency[(r.ClientId, r.Key)] = r;
            return CommitStatus.Committed;
        }
    }

    static bool Matches(long? current, long? expected) => current == expected;

    public Task<IReadOnlyList<WebhookSubscription>> Subscriptions(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<WebhookSubscription>>(_subscriptions.ToList());
    }

    public Task AddSubscription(WebhookSubscription subscription, CancellationToken ct = default)
    {
        lock (_gate) _subscriptions.Add(subscription);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OrderEvent>> ListEvents(int limit, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<OrderEvent>>(_events.AsEnumerable().Reverse().Take(limit).ToList());
    }

    public Task<OrderEvent?> GetEvent(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_events.FirstOrDefault(e => e.Id == id));
    }

    public Task<IReadOnlyList<StockMovement>> ListMovements(string sku, int limit, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<StockMovement>>(Enumerable.Reverse(_movements).Where(m => string.Equals(m.Sku, sku, StringComparison.OrdinalIgnoreCase)).Take(limit).ToList());
    }

    public Task<IReadOnlyList<Delivery>> ListDeliveries(int limit, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Delivery>>(_deliveries.Values.OrderByDescending(d => d.NextAttemptAt).Take(limit).ToList());
    }

    public Task<IReadOnlyList<Delivery>> DueDeliveries(DateTimeOffset now, int max, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<Delivery>>(_deliveries.Values
                .Where(d => d.State == DeliveryState.Pending && d.NextAttemptAt <= now)
                .OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id, StringComparer.Ordinal).Take(max).ToList());
    }

    public Task UpdateDelivery(Delivery delivery, CancellationToken ct = default)
    {
        lock (_gate) _deliveries[delivery.Id] = delivery;
        return Task.CompletedTask;
    }
}
