namespace Fulfillment.Tests;

public class OutboxTests
{
    static async Task<(FulfillmentService Svc, InMemoryStore Store, ManualClock Clock)> Subscribed()
    {
        var clock = ManualClock.At2027();
        var svc = Make.Service(out var store, clock);
        Assert.True((await svc.Subscribe("https://client.example/hooks", "whsec_test")).Ok);
        return (svc, store, clock);
    }

    [Fact]
    public async Task Every_change_writes_its_event_and_delivery_in_the_same_commit()
    {
        var (svc, store, _) = await Subscribed();
        var order = await Make.Allocated(svc);
        await svc.Act(order.Id, OrderAction.Pick);

        var events = await store.ListEvents(10);
        Assert.Equal(new[] { "order.picking", "order.allocated" }, events.Select(e => e.Type).ToArray());
        Assert.Equal(2, (await store.ListDeliveries(10)).Count(d => d.State == DeliveryState.Pending));
    }

    [Fact]
    public async Task A_refused_change_raises_no_event()
    {
        var (svc, store, _) = await Subscribed();
        var order = await Make.Allocated(svc);
        var stale = await svc.Act(order.Id, OrderAction.Ship);
        Assert.False(stale.Ok);
        Assert.Single(await store.ListEvents(10));
    }

    [Fact]
    public async Task Pending_deliveries_survive_a_crash_and_the_next_dispatcher_sends_them()
    {
        var (svc, store, clock) = await Subscribed();
        await Make.Allocated(svc);
        // The process "crashes" here: the change is committed, but nothing has been sent. A new
        // dispatcher, as after a restart, starts from what's stored.
        var sender = new RecordingSender();
        var dispatcher = new OutboxDispatcher(store, sender, clock);
        Assert.Equal(1, await dispatcher.RunOnce());
        var sent = Assert.Single(sender.Sent);
        Assert.Equal("order.allocated", sent.Type);
        Assert.Equal(DeliveryState.Delivered, (await store.ListDeliveries(1))[0].State);
        Assert.Equal(0, await dispatcher.RunOnce());
    }

    [Fact]
    public async Task Failed_deliveries_back_off_exponentially_then_succeed()
    {
        var (svc, store, clock) = await Subscribed();
        await Make.Allocated(svc);
        var sender = new RecordingSender(failFirst: 3);
        var dispatcher = new OutboxDispatcher(store, sender, clock, new DispatcherOptions { BaseDelay = TimeSpan.FromSeconds(1), Jitter = 0 });

        var waits = new List<TimeSpan>();
        for (var i = 0; i < 3; i++)
        {
            await dispatcher.RunOnce();
            var d = (await store.ListDeliveries(1))[0];
            Assert.Equal(DeliveryState.Pending, d.State);
            Assert.Equal("HTTP 503", d.LastError);
            waits.Add(d.NextAttemptAt - clock.GetUtcNow());
            Assert.Equal(0, await dispatcher.RunOnce()); // not due yet
            clock.Advance(d.NextAttemptAt - clock.GetUtcNow());
        }
        Assert.Equal(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, waits.ToArray());
        await dispatcher.RunOnce();
        var done = (await store.ListDeliveries(1))[0];
        Assert.Equal(DeliveryState.Delivered, done.State);
        Assert.Equal(4, done.Attempts);
    }

    [Fact]
    public async Task A_delivery_that_keeps_failing_is_marked_dead_after_the_last_attempt()
    {
        var (svc, store, clock) = await Subscribed();
        await Make.Allocated(svc);
        var dispatcher = new OutboxDispatcher(store, new RecordingSender(failFirst: 100), clock, new DispatcherOptions { MaxAttempts = 3, Jitter = 0 });
        for (var i = 0; i < 3; i++) { await dispatcher.RunOnce(); clock.Advance(TimeSpan.FromMinutes(10)); }
        var d = (await store.ListDeliveries(1))[0];
        Assert.Equal(DeliveryState.Dead, d.State);
        Assert.Equal(3, d.Attempts);
    }

    [Fact]
    public void Backoff_is_capped_and_jitter_stays_inside_its_band()
    {
        var d = new OutboxDispatcher(new InMemoryStore(), new RecordingSender(), TimeProvider.System,
            new DispatcherOptions { BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(30), Jitter = 0.2 }, new Random(7));
        for (var i = 0; i < 200; i++)
        {
            var b = d.Backoff(3).TotalSeconds;
            Assert.InRange(b, 3.2, 4.8);
        }
        Assert.InRange(d.Backoff(20).TotalSeconds, 24, 36);
    }

    [Fact]
    public void Signatures_verify_and_tampering_or_old_timestamps_fail()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var header = WebhookSignature.Sign("whsec_x", now.ToUnixTimeSeconds(), "{\"a\":1}");
        Assert.True(WebhookSignature.Verify("whsec_x", header, "{\"a\":1}", now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSignature.Verify("whsec_x", header, "{\"a\":2}", now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSignature.Verify("whsec_other", header, "{\"a\":1}", now, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSignature.Verify("whsec_x", header, "{\"a\":1}", now.AddMinutes(10), TimeSpan.FromMinutes(5)));
    }
}
