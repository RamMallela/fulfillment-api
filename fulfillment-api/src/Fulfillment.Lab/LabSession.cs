using Fulfillment.Core;

namespace Fulfillment.Lab;

/// <summary>Which protections are on. Each can be switched off to show what it prevents.</summary>
public sealed record LabSettings(bool VersionChecks = true, bool Idempotency = true, bool Outbox = true, int LatencyMs = 4);

/// <summary>A clock the control room moves forward, so retry backoff plays out in seconds of simulated time.</summary>
public sealed class LabClock(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>
/// One sandboxed copy of the engine with its own store, clock, dispatcher and a simulated webhook receiver.
/// Every command goes through the real <see cref="FulfillmentService"/>; the lab only decides which
/// protections are on, and records what happened as the API would have answered it.
/// </summary>
public sealed class LabSession
{
    public const string Secret = "whsec_lab_demo";
    public LabSettings Settings { get; }
    readonly LabClock _clock = new(new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero));
    readonly InMemoryStore _store;
    readonly FulfillmentService _svc;
    readonly OutboxDispatcher _dispatcher;
    readonly SimReceiver _receiver;
    readonly Lock _gate = new();
    readonly List<LogEntry> _log = [];
    readonly List<AttemptRecord> _attempts = [];
    readonly long _conflictBase, _replayBase;
    int _seq, _keys, _eventsSeen, _lost;
    bool _crashArmed, _crashed;
    string? _lastKey;
    (string Sku, int Qty)? _lastBody;

    LabSession(LabSettings settings)
    {
        Settings = settings;
        _store = Catalog.Seeded(new InMemoryStoreOptions { EnforceVersions = settings.VersionChecks, Latency = TimeSpan.FromMilliseconds(Math.Clamp(settings.LatencyMs, 0, 50)) });
        _svc = new FulfillmentService(_store, _clock);
        _receiver = new SimReceiver(_clock);
        _dispatcher = new OutboxDispatcher(_store, _receiver, _clock, new DispatcherOptions { BaseDelay = TimeSpan.FromSeconds(1), MaxAttempts = 6, Jitter = 0.15 }, new Random(7));
        _conflictBase = Telemetry.Totals.Conflicts;
        _replayBase = Telemetry.Totals.Replays;
    }

    /// <summary>A fresh lab. With the outbox on, the simulated receiver is subscribed like any client.</summary>
    public static async Task<LabSession> Create(LabSettings settings)
    {
        var lab = new LabSession(settings);
        if (settings.Outbox) await lab._svc.Subscribe("https://receiver.example/hooks", Secret);
        lab.Log("POST", "/lab/reset", 200, Describe(settings));
        return lab;
    }

    public InMemoryStore Store => _store;
    public SimReceiver Receiver => _receiver;

    /* ---------- Chapter 1: the last ten lamps ---------- */

    /// <summary>Many clients order the same SKU at the same moment; each needs one unit.</summary>
    public async Task<BurstResult> Burst(string sku, int clients)
    {
        clients = Math.Clamp(clients, 1, 200);
        var before = await _store.GetInventory(sku) ?? throw new ArgumentException($"No SKU {sku}.", nameof(sku));
        var conflicts = Telemetry.Totals.Conflicts;
        var finished = 0;
        var batch = ++_keys;
        var requests = await Task.WhenAll(Enumerable.Range(1, clients).Select(async i =>
        {
            var r = await _svc.PlaceOrder($"client-{i}", $"burst-{batch}-{i}", [new OrderLine(sku, 1)]);
            var done = Interlocked.Increment(ref finished);
            return r.Ok
                ? new BurstRequest(i, r.Value!.Order.Id, r.Value.Order.Status, r.Value.Attempts, done)
                : new BurstRequest(i, null, OrderStatus.Received, 0, done);
        }));
        var after = (await _store.GetInventory(sku))!;
        var allocated = requests.Count(r => r.Status == OrderStatus.Allocated);
        var raced = Telemetry.Totals.Conflicts - conflicts;
        Log("POST", $"/v1/orders × {clients}", 201,
            $"{allocated} allocated, {clients - allocated} backordered from {before.Available} available" + (raced > 0 ? $"; {raced} commits lost a race and retried" : ""));
        await AfterCommand();
        return new BurstResult(sku, before.Available, requests, allocated, requests.Count(r => r.Status == OrderStatus.Backordered),
            Math.Max(0, allocated - before.Available), after.Reserved - before.Reserved, raced, await Snapshot());
    }

    /* ---------- Chapter 2: the lost response ---------- */

    /// <summary>
    /// A client places an order, the response is lost on the way back, and the client sends it again.
    /// A client using idempotency keys resends the same key; without them the retry is a brand-new request.
    /// </summary>
    public async Task<RetryResult> LostResponse(string sku, int qty)
    {
        var item = await _store.GetInventory(sku) ?? throw new ArgumentException($"No SKU {sku}.", nameof(sku));
        var key = NewKey();
        var first = await _svc.PlaceOrder("shop", key, [new OrderLine(sku, qty)]);
        if (!first.Ok) throw new InvalidOperationException(first.Error!.Message);
        Log("POST", "/v1/orders", 201, $"Created {first.Value!.Order.Id}, but the response never reached the client (timeout)", Header(key));
        await AfterCommand();

        var retryKey = Settings.Idempotency ? key : NewKey();
        var retry = await _svc.PlaceOrder("shop", retryKey, [new OrderLine(sku, qty)]);
        if (!retry.Ok) throw new InvalidOperationException(retry.Error!.Message);
        Log("POST", "/v1/orders", 201, retry.Value!.Replayed
            ? $"Retry answered with the original {retry.Value.Order.Id} (Idempotent-Replayed: true)"
            : $"Retry created a second order, {retry.Value.Order.Id}", Header(retryKey));
        await AfterCommand();
        _lastKey = key;
        _lastBody = (sku, qty);

        var after = (await _store.GetInventory(sku))!;
        var created = first.Value.Order.Id == retry.Value.Order.Id ? 1 : 2;
        return new RetryResult(key, retryKey, first.Value.Order, retry.Value.Order, retry.Value.Replayed, created, after.Reserved - item.Reserved, await Snapshot());
    }

    /// <summary>Reuses the last key for a different order: refused with 422 when keys are honored.</summary>
    public async Task<ActionResult> ReuseKey()
    {
        var (sku, qty) = _lastBody ?? ("HDPH-WL-01", 1);
        var key = _lastKey ?? NewKey();
        var r = await _svc.PlaceOrder("shop", Settings.Idempotency ? key : NewKey(), [new OrderLine(sku, qty + 2)]);
        return await Answer(r.Ok ? r.Value!.Order : null, r.Error, "POST", "/v1/orders", 201, r.Ok ? $"Created {r.Value!.Order.Id}" : null, Header(key));
    }

    /* ---------- Chapters 3 and 4: the crash, and the receiver that's down ---------- */

    /// <summary>Acts on an order, then the process dies right after the commit, before any webhook is sent.</summary>
    public async Task<CrashResult> CrashAfter(string orderId, string action)
    {
        var eventsBefore = (await _store.ListEvents(int.MaxValue)).Count;
        var lostBefore = _lost;
        // The process dies right after the commit: before the dispatcher's next pass with the outbox,
        // or before the direct send without it.
        _crashArmed = true;
        var wasCrashed = _crashed;
        if (Settings.Outbox) _crashed = true;
        var act = await Act(orderId, action, -1);
        var atRisk = (await _store.ListEvents(int.MaxValue)).Count - eventsBefore;
        if (!act.Ok) _crashed = wasCrashed;
        if (act.Ok)
        {
            Log("CRASH", "process", 0, Settings.Outbox
                ? $"Process died after the commit. {atRisk} event{(atRisk == 1 ? "" : "s")} waiting in the outbox."
                : $"Process died between saving and sending. {_lost - lostBefore} event{(_lost - lostBefore == 1 ? "" : "s")} lost for good.");
        }
        _crashArmed = false;
        return new CrashResult(act.Ok, act.Order, act.Problem, atRisk, _lost - lostBefore, await Snapshot());
    }

    /// <summary>Restarts after a crash. With the outbox, the new dispatcher finds the pending deliveries.</summary>
    public async Task<TickResult> Restart()
    {
        _crashed = false;
        Log("START", "process", 0, Settings.Outbox ? "Process restarted; the dispatcher resumes from the outbox." : "Process restarted. Nothing remembers the lost events.");
        var made = await Dispatch();
        return new TickResult(made, await Snapshot());
    }

    /// <summary>Takes the receiver down (or brings it up), or makes its next n requests fail.</summary>
    public async Task<Snapshot> SetReceiver(bool up, int failNext)
    {
        _receiver.Up = up;
        _receiver.FailNext = Math.Max(0, failNext);
        Log("HOOK", "receiver", 0, up ? (failNext > 0 ? $"Receiver will fail its next {failNext} requests" : "Receiver is up") : "Receiver is down");
        return await Snapshot();
    }

    /// <summary>Moves simulated time forward a second at a time, running the dispatcher each second.</summary>
    public async Task<TickResult> Tick(int seconds)
    {
        var made = new List<AttemptRecord>();
        for (var i = 0; i < Math.Clamp(seconds, 1, 600); i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(1));
            made.AddRange(await Dispatch());
        }
        return new TickResult(made, await Snapshot());
    }

    /* ---------- Free play ---------- */

    public async Task<ActionResult> Place(string sku, int qty)
    {
        var key = NewKey();
        var r = await _svc.PlaceOrder("shop", key, [new OrderLine(sku, qty)]);
        return await Answer(r.Ok ? r.Value!.Order : null, r.Error, "POST", "/v1/orders", 201, r.Ok ? $"{r.Value!.Order.Id} {r.Value.Order.Status.ToString().ToLowerInvariant()}" : null, Header(key));
    }

    /// <summary>Picks, packs, ships or cancels. ifMatch is the version the caller read, or -1 for none.</summary>
    public async Task<ActionResult> Act(string orderId, string action, int ifMatch)
    {
        if (!Enum.TryParse<OrderAction>(action, true, out var a) || !Enum.IsDefined(a))
            return await Answer(null, new Error(ErrorKind.NotFound, $"'{action}' isn't an action."), "POST", $"/v1/orders/{orderId}/{action}", 200, null, null);
        var r = await _svc.Act(orderId, a, ifMatch >= 0 ? ifMatch : null);
        return await Answer(r.Value, r.Error, "POST", $"/v1/orders/{orderId}/{action.ToLowerInvariant()}", 200,
            r.Ok ? $"{orderId} is {r.Value!.Status.ToString().ToLowerInvariant()}" : null, ifMatch >= 0 ? $"If-Match: \"{ifMatch}\"" : null);
    }

    public async Task<ActionResult> Restock(string sku, int qty)
    {
        var r = await _svc.Restock(sku, qty);
        var note = r.Ok ? $"{sku} +{qty}" + (r.Value!.Allocated.Count > 0 ? $"; allocated {string.Join(", ", r.Value.Allocated.Select(o => o.Id))}" : "") : null;
        return await Answer(null, r.Error, "POST", $"/v1/inventory/{sku}/restock", 200, note, null);
    }

    /* ---------- State ---------- */

    public async Task<Snapshot> Snapshot()
    {
        // Everything is read with await first: the browser runs this on one thread, so nothing may block.
        var deliveries = await _store.ListDeliveries(int.MaxValue);
        var orders = await _store.ListOrders(null, 80);
        var inventory = await _store.ListInventory();
        var events = await _store.ListEvents(40);
        lock (_gate)
            return new Snapshot(Settings, _clock.GetUtcNow(), _crashed, inventory, orders, events, deliveries.Take(40).ToList(),
                new ReceiverState(_receiver.Up, _receiver.FailNext, _receiver.Inbox.TakeLast(40).Reverse().ToList()),
                new LabStats(Telemetry.Totals.Conflicts - _conflictBase, Telemetry.Totals.Replays - _replayBase, _lost,
                    deliveries.Count(d => d.State == DeliveryState.Delivered), _receiver.Failures,
                    deliveries.Count(d => d.State == DeliveryState.Pending), deliveries.Count(d => d.State == DeliveryState.Dead)),
                _log.TakeLast(80).Reverse().ToList(), _attempts.TakeLast(40).Reverse().ToList());
    }

    /* ---------- Plumbing ---------- */

    /// <summary>
    /// After each command: with the outbox, the dispatcher runs straight away (unless crashed). Without it,
    /// the lab does what "send right after saving" code does: post each new event once, and if the
    /// process has just died, or the receiver is down, that event is simply gone.
    /// </summary>
    async Task AfterCommand()
    {
        if (Settings.Outbox) { if (!_crashed) await Dispatch(); return; }
        var all = await _store.ListEvents(int.MaxValue);
        var fresh = all.Take(all.Count - _eventsSeen).Reverse().ToList();
        _eventsSeen = all.Count;
        foreach (var evt in fresh)
        {
            if (_crashArmed) { _lost++; continue; }
            var order = (await _store.GetOrder(evt.OrderId))!;
            var ok = await _receiver.Send(new WebhookSubscription("direct", "https://receiver.example/hooks", Secret, evt.At), new WebhookPayload(evt.Id, evt.Type, evt.At, order), default);
            Record(new AttemptRecord(evt.Id, evt.Type, evt.OrderId, _clock.GetUtcNow(), 1, ok.Ok, ok.Error, null, !ok.Ok));
            if (!ok.Ok) { _lost++; Log("HOOK", "send", 0, $"{evt.Type} for {evt.OrderId} failed ({ok.Error}) and won't be retried: lost."); }
        }
    }

    async Task<List<AttemptRecord>> Dispatch()
    {
        var made = new List<AttemptRecord>();
        if (!Settings.Outbox || _crashed) return made;
        var mark = _receiver.Attempts.Count;
        await _dispatcher.RunOnce();
        var deliveries = (await _store.ListDeliveries(int.MaxValue)).ToDictionary(d => d.EventId);
        foreach (var a in _receiver.Attempts.Skip(mark))
        {
            var d = deliveries.GetValueOrDefault(a.EventId);
            var rec = new AttemptRecord(a.EventId, a.Type, a.OrderId, a.At, d?.Attempts ?? 1, a.Ok, a.Error,
                d is { State: DeliveryState.Pending } ? d.NextAttemptAt : null, d?.State == DeliveryState.Dead);
            made.Add(rec);
            Record(rec);
        }
        return made;
    }

    void Record(AttemptRecord r) { lock (_gate) _attempts.Add(r); }

    async Task<ActionResult> Answer(Order? order, Error? error, string method, string path, int okStatus, string? okNote, string? header)
    {
        if (error is null)
        {
            Log(method, path, okStatus, okNote ?? "OK", header);
            await AfterCommand();
            return new ActionResult(true, order, null, await Snapshot());
        }
        var p = ProblemFor(error);
        Log(method, path, p.Status, p.Detail, header);
        return new ActionResult(false, null, p, await Snapshot());
    }

    /// <summary>The problem details the HTTP API returns for an engine error, kept in step with FulfillmentApp.</summary>
    public static Problem ProblemFor(Error e)
    {
        var (status, slug, title) = e.Kind switch
        {
            ErrorKind.NotFound => (404, "not-found", "Not found"),
            ErrorKind.InvalidTransition => (409, "invalid-transition", "That move isn't allowed"),
            ErrorKind.PreconditionFailed => (412, "stale-version", "The order changed since you read it"),
            ErrorKind.IdempotencyMismatch => (422, "idempotency-key-reused", "Idempotency-Key reused for a different request"),
            ErrorKind.Contention => (503, "contention", "Too much contention, retry"),
            _ => (400, "validation", "The request isn't valid"),
        };
        var detail = e.Fields is { Count: > 0 } f ? string.Join(" ", f.Values.SelectMany(v => v)) : e.Message;
        return new Problem(status, slug, title, detail);
    }

    string NewKey() => $"key-{Interlocked.Increment(ref _keys):D4}";
    static string Header(string key) => $"Idempotency-Key: {key}";

    void Log(string method, string path, int status, string summary, string? detail = null)
    {
        lock (_gate) _log.Add(new LogEntry(++_seq, _clock.GetUtcNow(), method, path, status, summary, detail));
    }

    static string Describe(LabSettings s) =>
        $"Version checks {(s.VersionChecks ? "on" : "off")}, idempotency keys {(s.Idempotency ? "honored" : "ignored")}, outbox {(s.Outbox ? "on" : "off (send right after saving)")}.";
}
