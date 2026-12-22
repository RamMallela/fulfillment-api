using System.Text.Json;
using Fulfillment.Lab;

namespace Fulfillment.Tests;

/// <summary>The control room's experiments: each protection on, then off, with the outcome it claims.</summary>
public class LabTests
{
    static Task<LabSession> NewLab(bool versions = true, bool keys = true, bool outbox = true) =>
        LabSession.Create(new LabSettings(versions, keys, outbox, LatencyMs: 3));

    [Fact]
    public async Task The_last_ten_lamps_go_to_exactly_ten_of_fifty_customers()
    {
        var lab = await NewLab();
        var r = await lab.Burst("LAMP-DESK-LED", 50);
        Assert.Equal(10, r.Allocated);
        Assert.Equal(40, r.Backordered);
        Assert.Equal(0, r.Oversold);
        Assert.Equal(10, r.ReservedAfter);
        Assert.Equal(Enumerable.Range(1, 50).ToArray(), r.Requests.Select(q => q.Finished).Order().ToArray());
        Assert.Contains(r.Requests, q => q.Attempts > 1);
    }

    [Fact]
    public async Task Without_version_checks_the_same_burst_oversells_and_loses_reservations()
    {
        var lab = await NewLab(versions: false);
        var r = await lab.Burst("LAMP-DESK-LED", 50);
        Assert.True(r.Oversold > 0, $"{r.Allocated} allocated");
        Assert.True(r.ReservedAfter < r.Allocated);
    }

    [Fact]
    public async Task A_lost_response_retried_with_its_key_creates_one_order()
    {
        var lab = await NewLab();
        var r = await lab.LostResponse("HDPH-WL-01", 1);
        Assert.True(r.Replayed);
        Assert.Equal(1, r.OrdersCreated);
        Assert.Equal(r.Key, r.RetryKey);
        Assert.Equal(1, r.Reserved);

        var reuse = await lab.ReuseKey();
        Assert.False(reuse.Ok);
        Assert.Equal(422, reuse.Problem!.Status);
    }

    [Fact]
    public async Task Without_keys_the_retry_is_a_second_order_and_reserves_twice()
    {
        var lab = await NewLab(keys: false);
        var r = await lab.LostResponse("HDPH-WL-01", 1);
        Assert.False(r.Replayed);
        Assert.Equal(2, r.OrdersCreated);
        Assert.Equal(2, r.Reserved);
        Assert.True((await lab.ReuseKey()).Ok);
    }

    [Fact]
    public async Task With_the_outbox_a_crash_loses_nothing_and_a_restart_delivers()
    {
        var lab = await NewLab();
        var order = (await lab.Place("MUG-CER-12", 1)).Order!;
        var crash = await lab.CrashAfter(order.Id, "pick");
        Assert.True(crash.Ok);
        Assert.Equal(1, crash.EventsAtRisk);
        Assert.Equal(0, crash.Lost);
        Assert.True(crash.Snapshot.Crashed);
        Assert.DoesNotContain(crash.Snapshot.Receiver.Inbox, h => h.Type == "order.picking");
        Assert.Equal(1, crash.Snapshot.Stats.Pending);

        var restart = await lab.Restart();
        Assert.Contains(restart.Snapshot.Receiver.Inbox, h => h.Type == "order.picking" && h.SignatureOk);
        Assert.Equal(0, restart.Snapshot.Stats.Pending);
    }

    [Fact]
    public async Task Without_the_outbox_a_crash_loses_the_event_for_good()
    {
        var lab = await NewLab(outbox: false);
        var order = (await lab.Place("MUG-CER-12", 1)).Order!;
        Assert.Single(lab.Receiver.Inbox);
        var crash = await lab.CrashAfter(order.Id, "pick");
        Assert.Equal(1, crash.Lost);
        var restart = await lab.Restart();
        Assert.DoesNotContain(restart.Snapshot.Receiver.Inbox, h => h.Type == "order.picking");
        Assert.Equal(1, restart.Snapshot.Stats.Lost);
    }

    [Fact]
    public async Task A_flaky_receiver_gets_the_event_after_backoff()
    {
        var lab = await NewLab();
        await lab.SetReceiver(up: true, failNext: 3);
        await lab.Place("TEE-ORG-M", 2);
        var attempts = new List<AttemptRecord>((await lab.Snapshot()).Attempts);
        for (var s = 0; s < 30 && !attempts.Any(a => a.Ok); s++) attempts.AddRange((await lab.Tick(1)).Attempts);

        var ordered = attempts.OrderBy(a => a.At).ToList();
        Assert.Equal(new[] { false, false, false, true }, ordered.Select(a => a.Ok).ToArray());
        var gaps = ordered.Zip(ordered.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).ToArray();
        Assert.True(gaps[0] < gaps[1] && gaps[1] < gaps[2], string.Join(", ", gaps));
        Assert.True(Assert.Single((await lab.Snapshot()).Receiver.Inbox).SignatureOk);
    }

    [Fact]
    public async Task A_receiver_that_stays_down_ends_in_a_dead_delivery()
    {
        var lab = await NewLab();
        await lab.SetReceiver(up: false, failNext: 0);
        await lab.Place("TEE-ORG-M", 1);
        for (var s = 0; s < 120; s++) await lab.Tick(1);
        var snap = await lab.Snapshot();
        Assert.Equal(1, snap.Stats.Dead);
        Assert.Empty(snap.Receiver.Inbox);
    }

    [Fact]
    public async Task Free_play_returns_the_same_problems_as_the_api()
    {
        var lab = await NewLab();
        var order = (await lab.Place("MUG-CER-12", 1)).Order!;
        Assert.Equal(409, (await lab.Act(order.Id, "ship", -1)).Problem!.Status);
        Assert.Equal(412, (await lab.Act(order.Id, "pick", 7)).Problem!.Status);
        Assert.True((await lab.Act(order.Id, "pick", (int)order.Version)).Ok);
        Assert.Equal(404, (await lab.Act("ORD-1", "pick", -1)).Problem!.Status);
    }

    [Fact]
    public async Task The_json_contract_uses_camel_case_and_enum_names()
    {
        var json = await LabApi.Reset(true, true, true, 0);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("settings").GetProperty("versionChecks").GetBoolean());
        var burst = JsonDocument.Parse(await LabApi.Burst("LAMP-DESK-LED", 12)).RootElement;
        Assert.Contains(burst.GetProperty("requests")[0].GetProperty("status").GetString(), new[] { "Allocated", "Backordered" });
        Assert.Equal(10, burst.GetProperty("allocated").GetInt32());
    }
}
