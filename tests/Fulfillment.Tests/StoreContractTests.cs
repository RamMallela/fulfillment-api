using Fulfillment.Postgres;
using Npgsql;

namespace Fulfillment.Tests;

/// <summary>
/// What every store must guarantee, written once and run against each store. The engine's correctness
/// rests on these: atomic commits, version checks, and keys that can't be used twice.
/// </summary>
public static class StoreContract
{
    static readonly DateTimeOffset T0 = new(2027, 1, 4, 9, 0, 0, TimeSpan.Zero);

    static Order NewOrder(string id, OrderStatus status = OrderStatus.Allocated, params OrderLine[] lines) =>
        new(id, "c1", lines.Length > 0 ? lines : [new OrderLine("MUG-CER-12", 2)], status, 1, T0,
            [new StatusChange(OrderStatus.Received, T0, null), new StatusChange(status, T0.AddSeconds(1), "first note")]);

    public static async Task Every_field_round_trips(IFulfillmentStore store)
    {
        var order = NewOrder("ORD-1", OrderStatus.Packed, new OrderLine("MUG-CER-12", 2), new OrderLine("NB-A5-DOT", 3));
        var evt = new OrderEvent("evt_1", "order.packed", order.Id, OrderStatus.Packed, 1, T0.AddMinutes(1));
        var sub = new WebhookSubscription("whsub_1", "https://example.com/hooks", "whsec_x", T0);
        await store.AddSubscription(sub);
        var delivery = new Delivery("dlv_1", evt.Id, sub.Id, DeliveryState.Pending, 0, T0.AddMinutes(1), null, null);
        var c = new Changeset { Idempotency = new IdempotencyRecord("c1", "key-1", "hash-1", order, T0) };
        c.Orders.Add(new(order, null));
        c.Events.Add(evt);
        c.Deliveries.Add(delivery);
        Assert.Equal(CommitStatus.Committed, await store.Commit(c));

        var back = (await store.GetOrder("ORD-1"))!;
        Assert.Equal(order.ClientId, back.ClientId);
        Assert.Equal(order.Status, back.Status);
        Assert.Equal(order.Version, back.Version);
        Assert.Equal(order.CreatedAt, back.CreatedAt);
        Assert.Equal(order.Lines.ToArray(), back.Lines.ToArray());
        Assert.Equal(order.History.ToArray(), back.History.ToArray());

        var rec = (await store.GetIdempotency("c1", "key-1"))!;
        Assert.Equal("hash-1", rec.RequestHash);
        Assert.Equal("ORD-1", rec.Response.Id);
        Assert.Equal(order.Lines.ToArray(), rec.Response.Lines.ToArray());
        Assert.Null(await store.GetIdempotency("c2", "key-1"));

        Assert.Equal(evt, await store.GetEvent("evt_1"));
        Assert.Equal(evt, Assert.Single(await store.ListEvents(10)));
        Assert.Equal(sub, Assert.Single(await store.Subscriptions()));
        Assert.Equal(delivery, Assert.Single(await store.ListDeliveries(10)));

        var done = delivery with { State = DeliveryState.Delivered, Attempts = 2, DeliveredAt = T0.AddMinutes(2), LastError = "HTTP 503 before" };
        await store.UpdateDelivery(done);
        Assert.Equal(done, Assert.Single(await store.ListDeliveries(10)));
    }

    public static async Task A_stale_version_is_refused_and_nothing_is_written(IFulfillmentStore store)
    {
        var mug = (await store.GetInventory("MUG-CER-12"))!;
        var first = new Changeset();
        first.Orders.Add(new(NewOrder("ORD-1"), null));
        Assert.Equal(CommitStatus.Committed, await store.Commit(first));

        // A good stock change in the same commit as a stale order change: neither may land.
        var c = new Changeset();
        c.Inventory.Add(new(mug with { Reserved = mug.Reserved + 2, Version = mug.Version + 1 }, mug.Version));
        c.Orders.Add(new(NewOrder("ORD-1", OrderStatus.Picking) with { Version = 2 }, 7));
        c.Events.Add(new OrderEvent("evt_stale", "order.picking", "ORD-1", OrderStatus.Picking, 2, T0));
        Assert.Equal(CommitStatus.Conflict, await store.Commit(c));

        Assert.Equal(mug, await store.GetInventory("MUG-CER-12"));
        Assert.Equal(OrderStatus.Allocated, (await store.GetOrder("ORD-1"))!.Status);
        Assert.Null(await store.GetEvent("evt_stale"));

        // The same change at the right version goes through.
        c.Orders[0] = new(c.Orders[0].Value, 1);
        Assert.Equal(CommitStatus.Committed, await store.Commit(c));
        Assert.Equal(mug.Reserved + 2, (await store.GetInventory("MUG-CER-12"))!.Reserved);
    }

    public static async Task Creating_a_row_that_exists_is_a_conflict(IFulfillmentStore store)
    {
        var c = new Changeset();
        c.Orders.Add(new(NewOrder("ORD-1"), null));
        Assert.Equal(CommitStatus.Committed, await store.Commit(c));
        var again = new Changeset();
        again.Orders.Add(new(NewOrder("ORD-1", OrderStatus.Backordered), null));
        Assert.Equal(CommitStatus.Conflict, await store.Commit(again));
        Assert.Equal(OrderStatus.Allocated, (await store.GetOrder("ORD-1"))!.Status);
    }

    public static async Task An_idempotency_key_can_only_be_recorded_once(IFulfillmentStore store)
    {
        Changeset With(string orderId)
        {
            var c = new Changeset { Idempotency = new IdempotencyRecord("c1", "same-key", "h", NewOrder(orderId), T0) };
            c.Orders.Add(new(NewOrder(orderId), null));
            return c;
        }
        Assert.Equal(CommitStatus.Committed, await store.Commit(With("ORD-1")));
        Assert.Equal(CommitStatus.Conflict, await store.Commit(With("ORD-2")));
        Assert.Null(await store.GetOrder("ORD-2"));
    }

    public static async Task Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten(IFulfillmentStore store)
    {
        var svc = new FulfillmentService(store, TimeProvider.System);
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            Task.Run(() => svc.PlaceOrder($"client{i}", $"key{i}", Make.Lines(("LAMP-DESK-LED", 1))))));

        Assert.All(results, r => Assert.True(r.Ok, r.Error?.Message));
        Assert.Equal(10, results.Count(r => r.Value!.Order.Status == OrderStatus.Allocated));
        Assert.Equal(40, results.Count(r => r.Value!.Order.Status == OrderStatus.Backordered));
        var lamp = (await store.GetInventory("LAMP-DESK-LED"))!;
        Assert.Equal(10, lamp.Reserved);
        Assert.Equal(0, lamp.Available);
        Assert.Equal(50, results.Select(r => r.Value!.Order.Id).Distinct().Count());
    }

    public static async Task Twenty_simultaneous_retries_create_one_order(IFulfillmentStore store)
    {
        var svc = new FulfillmentService(store, TimeProvider.System);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => svc.PlaceOrder("shop", "checkout-77", Make.Lines(("HDPH-WL-01", 1))))));

        Assert.All(results, r => Assert.True(r.Ok, r.Error?.Message));
        Assert.Single(results.Select(r => r.Value!.Order.Id).Distinct());
        Assert.Equal(1, (await store.GetInventory("HDPH-WL-01"))!.Reserved);
        Assert.Single(await store.ListOrders(null, 100));
    }

    public static async Task Restocking_allocates_backorders_oldest_first(IFulfillmentStore store)
    {
        var clock = ManualClock.At2027();
        var svc = new FulfillmentService(store, clock);
        var waiting = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var r = await svc.PlaceOrder("c1", $"k{i}", Make.Lines(("KB-MECH-TKL", 10)));
            waiting.Add(r.Value!.Order.Id);
            clock.Advance(TimeSpan.FromMinutes(1));
        }
        // The first fits in the 15 on hand; the next two wait.
        Assert.Equal(OrderStatus.Allocated, (await store.GetOrder(waiting[0]))!.Status);
        Assert.Equal(waiting[1..].ToArray(), (await store.Backordered("kb-mech-tkl")).Select(o => o.Id).ToArray());
        Assert.Empty(await store.Backordered("MUG-CER-12"));

        var restock = await svc.Restock("KB-MECH-TKL", 10);
        Assert.True(restock.Ok, restock.Error?.Message);
        Assert.Equal(OrderStatus.Allocated, (await store.GetOrder(waiting[1]))!.Status);
        Assert.Equal(OrderStatus.Backordered, (await store.GetOrder(waiting[2]))!.Status);
        Assert.Equal(new[] { waiting[2] }, (await store.ListOrders(OrderStatus.Backordered, 10)).Select(o => o.Id).ToArray());
    }

    public static async Task The_outbox_delivers_every_event(IFulfillmentStore store)
    {
        var clock = ManualClock.At2027();
        var svc = new FulfillmentService(store, clock);
        await svc.Subscribe("https://example.com/hooks", "whsec_test");
        var order = await Make.Allocated(svc);
        await svc.Act(order.Id, OrderAction.Pick);
        await svc.Act(order.Id, OrderAction.Pack);

        var sender = new RecordingSender(failFirst: 1);
        var dispatcher = new OutboxDispatcher(store, sender, clock, new DispatcherOptions { Jitter = 0 });
        for (var i = 0; i < 5; i++) { await dispatcher.RunOnce(); clock.Advance(TimeSpan.FromSeconds(5)); }

        Assert.Equal(new[] { "order.allocated", "order.packed", "order.picking" }, sender.Sent.Select(p => p.Type).Order(StringComparer.Ordinal).ToArray());
        Assert.All(await store.ListDeliveries(10), d => Assert.Equal(DeliveryState.Delivered, d.State));
    }
}

public static class HistoryContract
{
    public static async Task Every_stock_change_is_in_the_history_and_the_totals_add_up(IFulfillmentStore store)
    {
        var clock = ManualClock.At2027();
        var svc = new FulfillmentService(store, clock) { Actor = "warehouse-app" };
        var before = (await store.GetInventory("MUG-CER-12"))!;

        var shipped = (await svc.PlaceOrder("shop", "h1", Make.Lines(("MUG-CER-12", 2)))).Value!.Order;
        await svc.Act(shipped.Id, OrderAction.Pick);
        await svc.Act(shipped.Id, OrderAction.Pack);
        var details = new ShipmentDetails("UPS", "1Z999AA10123456784", "Ground", "https://www.ups.com/track?tracknum=1Z999AA10123456784", [new Package(1200, 300, 200, 150), new Package(800)]);
        var done = await svc.Act(shipped.Id, OrderAction.Ship, null, details);
        Assert.True(done.Ok, done.Error?.Message);
        await svc.Restock("MUG-CER-12", 5);
        await svc.Adjust("mug-cer-12", -1, "dropped during count");
        var cancelled = (await svc.PlaceOrder("shop", "h2", Make.Lines(("MUG-CER-12", 3)))).Value!.Order;
        await svc.Act(cancelled.Id, OrderAction.Cancel);

        var history = (await store.ListMovements("mug-cer-12", 100)).Reverse().ToList();
        Assert.Equal(new[] { "allocate", "ship", "restock", "adjust", "allocate", "release" }, history.Select(m => m.Kind).ToArray());
        Assert.Equal(new[] { shipped.Id, shipped.Id, null, null, cancelled.Id, cancelled.Id }, history.Select(m => m.OrderId).ToArray());
        Assert.Equal("dropped during count", history[3].Note);
        Assert.All(history, m => Assert.Equal("warehouse-app", m.Actor)); // whoever made each change

        // Each entry's "after" is the previous entry's "after" plus its change, ending at today's stock.
        var (onHand, reserved) = (before.OnHand, before.Reserved);
        foreach (var m in history)
        {
            onHand += m.OnHandChange; reserved += m.ReservedChange;
            Assert.Equal(onHand, m.OnHandAfter);
            Assert.Equal(reserved, m.ReservedAfter);
        }
        var now = (await store.GetInventory("MUG-CER-12"))!;
        Assert.Equal((now.OnHand, now.Reserved), (onHand, reserved));
        Assert.Equal(before.OnHand - 2 + 5 - 1, now.OnHand);

        // The shipment is stored on the order, packages and all.
        var stored = (await store.GetOrder(shipped.Id))!;
        Assert.Equal("UPS", stored.Shipment!.Carrier);
        Assert.Equal("1Z999AA10123456784", stored.Shipment.TrackingNumber);
        Assert.Equal(details.Packages!.ToArray(), stored.Shipment.Packages.ToArray());
        Assert.Equal(clock.GetUtcNow(), stored.Shipment.ShippedAt);
        Assert.Empty(await store.ListMovements("NB-A5-DOT", 10));
    }

    public static async Task A_failed_commit_leaves_no_history(IFulfillmentStore store)
    {
        var mug = (await store.GetInventory("MUG-CER-12"))!;
        var c = new Changeset();
        var next = mug with { Reserved = mug.Reserved + 1, Version = mug.Version + 1 };
        c.Inventory.Add(new(next, mug.Version + 5)); // stale
        c.Movements.Add(new StockMovement("mov_x", mug.Sku, "allocate", 0, 1, next.OnHand, next.Reserved, null, null, null, DateTimeOffset.UtcNow));
        Assert.Equal(CommitStatus.Conflict, await store.Commit(c));
        Assert.Empty(await store.ListMovements(mug.Sku, 10));
    }
}

public sealed class InMemoryStoreContract
{
    static IFulfillmentStore Store() => Catalog.Seeded();
    [Fact] public Task Every_field_round_trips() => StoreContract.Every_field_round_trips(Store());
    [Fact] public Task A_stale_version_is_refused_and_nothing_is_written() => StoreContract.A_stale_version_is_refused_and_nothing_is_written(Store());
    [Fact] public Task Creating_a_row_that_exists_is_a_conflict() => StoreContract.Creating_a_row_that_exists_is_a_conflict(Store());
    [Fact] public Task An_idempotency_key_can_only_be_recorded_once() => StoreContract.An_idempotency_key_can_only_be_recorded_once(Store());
    [Fact] public Task Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten() => StoreContract.Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten(Catalog.Seeded(new() { Latency = TimeSpan.FromMilliseconds(2) }));
    [Fact] public Task Twenty_simultaneous_retries_create_one_order() => StoreContract.Twenty_simultaneous_retries_create_one_order(Catalog.Seeded(new() { Latency = TimeSpan.FromMilliseconds(2) }));
    [Fact] public Task Restocking_allocates_backorders_oldest_first() => StoreContract.Restocking_allocates_backorders_oldest_first(Store());
    [Fact] public Task The_outbox_delivers_every_event() => StoreContract.The_outbox_delivers_every_event(Store());
    [Fact] public Task Every_stock_change_is_in_the_history_and_the_totals_add_up() => HistoryContract.Every_stock_change_is_in_the_history_and_the_totals_add_up(Store());
    [Fact] public Task A_failed_commit_leaves_no_history() => HistoryContract.A_failed_commit_leaves_no_history(Store());
}

/// <summary>Runs when FULFILLMENT_TEST_POSTGRES holds a connection string (CI sets it); skipped otherwise.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (PostgresTestDb.ConnectionString is null)
            Skip = "Set FULFILLMENT_TEST_POSTGRES to a PostgreSQL connection string to run the database tests (docker compose up db).";
    }
}

/// <summary>A PostgresStore in a schema of its own, dropped afterwards, so tests can't see each other's rows.</summary>
public sealed class PostgresTestDb : IAsyncDisposable
{
    public static readonly string? ConnectionString = Environment.GetEnvironmentVariable("FULFILLMENT_TEST_POSTGRES") is { Length: > 0 } cs ? cs : null;
    public required PostgresStore Store { get; init; }
    public required string Schema { get; init; }

    public static async Task<PostgresTestDb> Create(PostgresStoreOptions? options = null)
    {
        var schema = "test_" + Guid.NewGuid().ToString("N")[..12];
        await Admin($"CREATE SCHEMA {schema}");
        var store = new PostgresStore($"{ConnectionString};Search Path={schema}", options ?? new PostgresStoreOptions { SeedCatalog = true });
        return new PostgresTestDb { Store = store, Schema = schema };
    }

    static async Task Admin(string sql)
    {
        await using var db = NpgsqlDataSource.Create(ConnectionString!);
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        await Admin($"DROP SCHEMA {Schema} CASCADE");
    }
}

[Collection("postgres")]
public sealed class PostgresStoreContract
{
    static async Task On(Func<IFulfillmentStore, Task> test)
    {
        await using var db = await PostgresTestDb.Create();
        await test(db.Store);
    }

    [PostgresFact] public Task Every_field_round_trips() => On(StoreContract.Every_field_round_trips);
    [PostgresFact] public Task A_stale_version_is_refused_and_nothing_is_written() => On(StoreContract.A_stale_version_is_refused_and_nothing_is_written);
    [PostgresFact] public Task Creating_a_row_that_exists_is_a_conflict() => On(StoreContract.Creating_a_row_that_exists_is_a_conflict);
    [PostgresFact] public Task An_idempotency_key_can_only_be_recorded_once() => On(StoreContract.An_idempotency_key_can_only_be_recorded_once);
    [PostgresFact] public Task Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten() => On(StoreContract.Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten);
    [PostgresFact] public Task Twenty_simultaneous_retries_create_one_order() => On(StoreContract.Twenty_simultaneous_retries_create_one_order);
    [PostgresFact] public Task Restocking_allocates_backorders_oldest_first() => On(StoreContract.Restocking_allocates_backorders_oldest_first);
    [PostgresFact] public Task The_outbox_delivers_every_event() => On(StoreContract.The_outbox_delivers_every_event);
    [PostgresFact] public Task Every_stock_change_is_in_the_history_and_the_totals_add_up() => On(HistoryContract.Every_stock_change_is_in_the_history_and_the_totals_add_up);
    [PostgresFact] public Task A_failed_commit_leaves_no_history() => On(HistoryContract.A_failed_commit_leaves_no_history);

    [PostgresFact]
    public async Task Two_dispatchers_never_claim_the_same_delivery()
    {
        await using var db = await PostgresTestDb.Create();
        var clock = ManualClock.At2027();
        var svc = new FulfillmentService(db.Store, clock);
        await svc.Subscribe("https://example.com/hooks", null);
        for (var i = 0; i < 40; i++) await Make.Allocated(svc);

        var now = clock.GetUtcNow();
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => db.Store.DueDeliveries(now, 15))));
        var ids = claims.SelectMany(c => c.Select(d => d.Id)).ToList();
        Assert.Equal(40, ids.Count);
        Assert.Equal(40, ids.Distinct().Count());

        // Nothing is due again while the claims hold, and everything is once they run out (a dispatcher died).
        Assert.Empty(await db.Store.DueDeliveries(now.AddSeconds(5), 100));
        Assert.Equal(40, (await db.Store.DueDeliveries(now.AddMinutes(1), 100)).Count);
    }

    [PostgresFact]
    public async Task The_database_itself_refuses_to_reserve_more_than_is_on_hand()
    {
        await using var db = await PostgresTestDb.Create();
        var lamp = (await db.Store.GetInventory("LAMP-DESK-LED"))!;
        var c = new Changeset();
        c.Inventory.Add(new(lamp with { Reserved = lamp.OnHand + 1, Version = lamp.Version + 1 }, lamp.Version));
        var e = await Record(() => db.Store.Commit(c));
        Assert.Equal("23514", Assert.IsType<PostgresException>(e).SqlState); // check_violation
        Assert.Equal(lamp, await db.Store.GetInventory("LAMP-DESK-LED"));
    }

    [PostgresFact]
    public async Task Several_instances_can_start_on_the_same_database_at_once()
    {
        await using var db = await PostgresTestDb.Create();
        var cs = $"{PostgresTestDb.ConnectionString};Search Path={db.Schema}";
        var stores = Enumerable.Range(0, 5).Select(_ => new PostgresStore(cs, new PostgresStoreOptions { SeedCatalog = true })).ToList();
        var lists = await Task.WhenAll(stores.Select(s => s.ListInventory()));
        Assert.All(lists, l => Assert.Equal(Catalog.Starter.Count, l.Count));
        foreach (var s in stores) await s.DisposeAsync();
    }

    static async Task<Exception?> Record(Func<Task> f)
    {
        try { await f(); return null; }
        catch (Exception e) { return e; }
    }
}
