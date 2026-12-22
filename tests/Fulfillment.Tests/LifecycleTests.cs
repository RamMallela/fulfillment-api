namespace Fulfillment.Tests;

public class LifecycleTests
{
    [Theory]
    [InlineData(OrderStatus.Allocated, OrderAction.Pick, OrderStatus.Picking)]
    [InlineData(OrderStatus.Picking, OrderAction.Pack, OrderStatus.Packed)]
    [InlineData(OrderStatus.Packed, OrderAction.Ship, OrderStatus.Shipped)]
    [InlineData(OrderStatus.Backordered, OrderAction.Cancel, OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Packed, OrderAction.Cancel, OrderStatus.Cancelled)]
    public void Allowed_moves_go_where_the_table_says(OrderStatus from, OrderAction action, OrderStatus to)
    {
        Assert.True(OrderRules.TryMove(from, action, out var result));
        Assert.Equal(to, result);
    }

    [Fact]
    public void Nothing_moves_out_of_a_final_status_and_every_refusal_is_explained()
    {
        foreach (var from in Enum.GetValues<OrderStatus>())
            foreach (var action in Enum.GetValues<OrderAction>())
            {
                if (OrderRules.TryMove(from, action, out _)) { Assert.False(from is OrderStatus.Shipped or OrderStatus.Cancelled); continue; }
                var why = OrderRules.Explain(from, action);
                Assert.False(string.IsNullOrWhiteSpace(why));
                var words = why.ToLowerInvariant();
                Assert.True(words.Contains(from.ToString().ToLowerInvariant()) || words.Contains(action.ToString().ToLowerInvariant()), why);
            }
    }

    [Fact]
    public async Task An_order_goes_from_allocated_to_shipped_and_shipping_takes_the_stock_out()
    {
        var svc = Make.Service(out var store);
        var order = await Make.Allocated(svc, "MUG-CER-12", 3);
        Assert.Equal(3, (await store.GetInventory("MUG-CER-12"))!.Reserved);

        foreach (var action in new[] { OrderAction.Pick, OrderAction.Pack, OrderAction.Ship })
            Assert.True((await svc.Act(order.Id, action)).Ok);

        var shipped = (await store.GetOrder(order.Id))!;
        Assert.Equal(OrderStatus.Shipped, shipped.Status);
        Assert.Equal(4, shipped.Version);
        Assert.Equal(new[] { OrderStatus.Received, OrderStatus.Allocated, OrderStatus.Picking, OrderStatus.Packed, OrderStatus.Shipped }, shipped.History.Select(h => h.Status).ToArray());
        var mug = (await store.GetInventory("MUG-CER-12"))!;
        Assert.Equal(117, mug.OnHand);
        Assert.Equal(0, mug.Reserved);
    }

    [Fact]
    public async Task Shipping_before_packing_is_refused_with_a_reason()
    {
        var svc = Make.Service(out _);
        var order = await Make.Allocated(svc);
        var r = await svc.Act(order.Id, OrderAction.Ship);
        Assert.Equal(ErrorKind.InvalidTransition, r.Error!.Kind);
        Assert.Contains("packed first", r.Error.Message);
    }

    [Fact]
    public async Task A_stale_version_is_refused_and_the_order_is_untouched()
    {
        var svc = Make.Service(out var store);
        var order = await Make.Allocated(svc);
        Assert.True((await svc.Act(order.Id, OrderAction.Pick, expectedVersion: order.Version)).Ok);
        var stale = await svc.Act(order.Id, OrderAction.Cancel, expectedVersion: order.Version);
        Assert.Equal(ErrorKind.PreconditionFailed, stale.Error!.Kind);
        Assert.Equal(OrderStatus.Picking, (await store.GetOrder(order.Id))!.Status);
    }

    [Fact]
    public async Task An_order_short_on_any_line_is_backordered_whole_and_reserves_nothing()
    {
        var svc = Make.Service(out var store);
        var r = await svc.PlaceOrder("c1", "k", Make.Lines(("MUG-CER-12", 2), ("LAMP-DESK-LED", 11)));
        Assert.Equal(OrderStatus.Backordered, r.Value!.Order.Status);
        Assert.Contains("1 × LAMP-DESK-LED", r.Value.Order.History[^1].Note);
        Assert.Equal(0, (await store.GetInventory("MUG-CER-12"))!.Reserved);
        Assert.Equal(0, (await store.GetInventory("LAMP-DESK-LED"))!.Reserved);
    }

    [Fact]
    public async Task Restocking_allocates_backorders_oldest_first_and_skips_ones_still_short()
    {
        var clock = ManualClock.At2027();
        var svc = Make.Service(out var store, clock);
        await Make.Allocated(svc, "LAMP-DESK-LED", 10);
        var first = (await svc.PlaceOrder("c1", "a", Make.Lines(("LAMP-DESK-LED", 4)))).Value!.Order;
        clock.Advance(TimeSpan.FromMinutes(1));
        var big = (await svc.PlaceOrder("c1", "b", Make.Lines(("LAMP-DESK-LED", 50)))).Value!.Order;
        clock.Advance(TimeSpan.FromMinutes(1));
        var last = (await svc.PlaceOrder("c1", "c", Make.Lines(("LAMP-DESK-LED", 3)))).Value!.Order;

        var r = await svc.Restock("LAMP-DESK-LED", 8);
        Assert.True(r.Ok);
        Assert.Equal(new[] { first.Id, last.Id }, r.Value!.Allocated.Select(o => o.Id).ToArray());
        Assert.Equal(OrderStatus.Backordered, (await store.GetOrder(big.Id))!.Status);
        Assert.Equal(1, r.Value.Item.Available);
        Assert.Equal("Stock arrived", (await store.GetOrder(first.Id))!.History[^1].Note);
    }

    [Fact]
    public async Task Cancelling_releases_stock_to_the_next_backorder()
    {
        var svc = Make.Service(out var store);
        var holder = await Make.Allocated(svc, "LAMP-DESK-LED", 10);
        var waiting = (await svc.PlaceOrder("c1", "w", Make.Lines(("LAMP-DESK-LED", 2)))).Value!.Order;
        Assert.Equal(OrderStatus.Backordered, waiting.Status);

        Assert.True((await svc.Act(holder.Id, OrderAction.Cancel)).Ok);
        Assert.Equal(OrderStatus.Allocated, (await store.GetOrder(waiting.Id))!.Status);
        Assert.Equal(2, (await store.GetInventory("LAMP-DESK-LED"))!.Reserved);
    }

    [Fact]
    public async Task Duplicate_lines_merge_and_unknown_skus_or_bad_quantities_are_rejected_by_field()
    {
        var svc = Make.Service(out _);
        var ok = await svc.PlaceOrder("c1", "m", Make.Lines(("mug-cer-12", 1), ("MUG-CER-12", 2)));
        Assert.Equal(new[] { new OrderLine("MUG-CER-12", 3) }, ok.Value!.Order.Lines.ToArray());

        var bad = await svc.PlaceOrder("c1", "x", Make.Lines(("MUG-CER-12", 0), ("", 2)));
        Assert.Equal(ErrorKind.Validation, bad.Error!.Kind);
        Assert.Contains("lines[0].quantity", bad.Error.Fields!.Keys);
        Assert.Contains("lines[1].sku", bad.Error.Fields.Keys);

        var unknown = await svc.PlaceOrder("c1", "y", Make.Lines(("NO-SUCH-SKU", 1)));
        Assert.Contains("NO-SUCH-SKU", unknown.Error!.Fields!.Values.Single()[0]);

        var noKey = await svc.PlaceOrder("c1", " ", Make.Lines(("MUG-CER-12", 1)));
        Assert.Contains("Idempotency-Key", noKey.Error!.Fields!.Keys);
    }
}
