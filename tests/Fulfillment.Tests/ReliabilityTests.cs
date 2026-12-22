namespace Fulfillment.Tests;

/// <summary>The guarantees: no overselling under concurrency, no duplicates on retry, no lost events.</summary>
public class ReliabilityTests
{
    // A few milliseconds per read and commit, like a database across the network, so concurrent
    // requests really do read the same stock before either writes.
    static InMemoryStoreOptions Slow(bool enforce = true) => new() { Latency = TimeSpan.FromMilliseconds(3), EnforceVersions = enforce };

    [Fact]
    public async Task Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten()
    {
        var svc = Make.Service(out var store, TimeProvider.System, Slow());
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            Task.Run(() => svc.PlaceOrder($"client{i}", $"key{i}", Make.Lines(("LAMP-DESK-LED", 1))))));

        Assert.All(results, r => Assert.True(r.Ok, r.Error?.Message));
        Assert.Equal(10, results.Count(r => r.Value!.Order.Status == OrderStatus.Allocated));
        Assert.Equal(40, results.Count(r => r.Value!.Order.Status == OrderStatus.Backordered));
        var lamp = (await store.GetInventory("LAMP-DESK-LED"))!;
        Assert.Equal(10, lamp.Reserved);
        Assert.Equal(0, lamp.Available);
    }

    [Fact]
    public async Task Without_version_checks_the_same_race_oversells()
    {
        // The control: the same 50 orders against a store that doesn't check versions. If this ever
        // stopped overselling, the test above would no longer prove anything.
        var svc = Make.Service(out var store, TimeProvider.System, Slow(enforce: false));
        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(i =>
            Task.Run(() => svc.PlaceOrder($"client{i}", $"key{i}", Make.Lines(("LAMP-DESK-LED", 1))))));
        var allocated = results.Count(r => r.Value!.Order.Status == OrderStatus.Allocated);
        Assert.True(allocated > 10, $"expected overselling without version checks, got {allocated} allocations");
        Assert.True((await store.GetInventory("LAMP-DESK-LED"))!.Reserved < allocated, "lost updates: reservations overwrote each other");
    }

    [Fact]
    public async Task Racing_ship_and_cancel_on_one_order_exactly_one_wins()
    {
        for (var round = 0; round < 20; round++)
        {
            var svc = Make.Service(out var store, TimeProvider.System, Slow());
            var order = await Make.Allocated(svc, "HDPH-WL-01", 2);
            await svc.Act(order.Id, OrderAction.Pick);
            await svc.Act(order.Id, OrderAction.Pack);

            var both = await Task.WhenAll(Task.Run(() => svc.Act(order.Id, OrderAction.Ship)), Task.Run(() => svc.Act(order.Id, OrderAction.Cancel)));
            Assert.Equal(1, both.Count(r => r.Ok));
            var final = (await store.GetOrder(order.Id))!;
            var item = (await store.GetInventory("HDPH-WL-01"))!;
            Assert.Equal(0, item.Reserved);
            Assert.Equal(final.Status == OrderStatus.Shipped ? 23 : 25, item.OnHand);
        }
    }

    [Fact]
    public async Task A_retried_request_returns_the_original_order_instead_of_a_second_one()
    {
        var svc = Make.Service(out var store);
        var first = await svc.PlaceOrder("shop", "abc-123", Make.Lines(("MUG-CER-12", 2)));
        var retry = await svc.PlaceOrder("shop", "abc-123", Make.Lines(("MUG-CER-12", 2)));

        Assert.False(first.Value!.Replayed);
        Assert.True(retry.Value!.Replayed);
        Assert.Equal(first.Value.Order, retry.Value.Order);
        Assert.Single(await store.ListOrders(null, 100));
        Assert.Equal(2, (await store.GetInventory("MUG-CER-12"))!.Reserved);
    }

    [Fact]
    public async Task The_same_key_from_another_client_is_a_different_request()
    {
        var svc = Make.Service(out var store);
        await svc.PlaceOrder("shop-a", "k", Make.Lines(("MUG-CER-12", 1)));
        var b = await svc.PlaceOrder("shop-b", "k", Make.Lines(("MUG-CER-12", 1)));
        Assert.False(b.Value!.Replayed);
        Assert.Equal(2, (await store.ListOrders(null, 100)).Count);
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_order_is_refused()
    {
        var svc = Make.Service(out _);
        await svc.PlaceOrder("shop", "k", Make.Lines(("MUG-CER-12", 1)));
        var r = await svc.PlaceOrder("shop", "k", Make.Lines(("MUG-CER-12", 5)));
        Assert.Equal(ErrorKind.IdempotencyMismatch, r.Error!.Kind);
    }

    [Fact]
    public async Task Twenty_simultaneous_retries_of_one_request_create_one_order()
    {
        var svc = Make.Service(out var store, TimeProvider.System, Slow());
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => svc.PlaceOrder("shop", "same-key", Make.Lines(("BTL-STEEL-750", 3))))));
        Assert.All(results, r => Assert.True(r.Ok));
        Assert.Single(results.Select(r => r.Value!.Order.Id).Distinct());
        Assert.Single(await store.ListOrders(null, 100));
        Assert.Equal(3, (await store.GetInventory("BTL-STEEL-750"))!.Reserved);
    }
}
