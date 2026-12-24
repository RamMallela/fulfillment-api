using System.Text.Json;
using System.Text.Json.Serialization;
using Fulfillment.Core;
using Npgsql;

namespace Fulfillment.Postgres;

public sealed class PostgresStoreOptions
{
    /// <summary>Create the tables on first use. Safe with several instances starting at once.</summary>
    public bool ApplySchema { get; set; } = true;

    /// <summary>Add the starter catalog's SKUs if they aren't there yet. Existing stock is left alone.</summary>
    public bool SeedCatalog { get; set; }

    /// <summary>
    /// How long a dispatcher's claim on a delivery lasts. If an instance dies mid-send, another picks
    /// the delivery up once the claim runs out.
    /// </summary>
    public TimeSpan DeliveryClaim { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// The engine's storage on PostgreSQL. Each <see cref="Commit"/> is one transaction: every row is written
/// with <c>UPDATE ... WHERE version = expected</c> (or an insert that must not collide), and if any of
/// them touches no row, the whole transaction rolls back and the caller re-reads and retries. No locks are
/// held between a request's reads and its commit.
/// </summary>
public sealed class PostgresStore : IFulfillmentStore, IAsyncDisposable
{
    readonly NpgsqlDataSource _db;
    readonly bool _ownsDb;
    readonly string? _schema;
    readonly PostgresStoreOptions _opt;
    readonly Lazy<Task> _ready;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>A store with its own connection pool, in the connection string's default schema.</summary>
    public PostgresStore(string connectionString, PostgresStoreOptions? options = null)
        : this(NpgsqlDataSource.Create(connectionString), null, options, ownsDb: true) { }

    /// <summary>
    /// A store in its own schema on a shared connection pool: one per tenant. The schema is created on
    /// first use. Every connection is pointed at the schema as it's opened, so each tenant's queries only
    /// ever see that tenant's tables.
    /// </summary>
    public PostgresStore(NpgsqlDataSource db, string schema, PostgresStoreOptions? options = null)
        : this(db, schema, options, ownsDb: false) { }

    PostgresStore(NpgsqlDataSource db, string? schema, PostgresStoreOptions? options, bool ownsDb)
    {
        if (schema is not null && !Migrations.IsSafeName(schema)) throw new ArgumentException($"'{schema}' isn't a safe schema name.", nameof(schema));
        _db = db;
        _ownsDb = ownsDb;
        _schema = schema;
        _opt = options ?? new();
        _ready = new(Prepare, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public ValueTask DisposeAsync() => _ownsDb ? _db.DisposeAsync() : ValueTask.CompletedTask;

    /* ---------- Setup ---------- */

    async Task Prepare()
    {
        await using var conn = await OpenRaw(CancellationToken.None);
        await using var tx = await conn.BeginTransactionAsync();
        if (_opt.ApplySchema)
        {
            await Exec(conn, tx, "SELECT pg_advisory_xact_lock(74616)", CancellationToken.None);
            if (_schema is not null) await Exec(conn, tx, $"CREATE SCHEMA IF NOT EXISTS {_schema}", CancellationToken.None);
            await Migrations.Apply(conn, tx, "store", CancellationToken.None);
        }
        if (_opt.SeedCatalog)
            foreach (var item in Catalog.Starter)
                await Exec(conn, tx, "INSERT INTO inventory (sku, name, on_hand, reserved, version) VALUES (@sku, @name, @on_hand, @reserved, @version) ON CONFLICT (sku) DO NOTHING",
                    CancellationToken.None, ("sku", item.Sku), ("name", item.Name), ("on_hand", item.OnHand), ("reserved", item.Reserved), ("version", item.Version));
        await tx.CommitAsync();
    }

    async Task<NpgsqlConnection> OpenRaw(CancellationToken ct)
    {
        var conn = await _db.OpenConnectionAsync(ct);
        if (_schema is not null) await Exec(conn, null, $"SET search_path TO {_schema}", ct);
        return conn;
    }

    async Task<NpgsqlConnection> Open(CancellationToken ct)
    {
        await _ready.Value.WaitAsync(ct);
        return await OpenRaw(ct);
    }

    /// <summary>Adds or replaces a SKU's stock directly, for seeding and tests.</summary>
    public async Task Seed(InventoryItem item, CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await Exec(conn, null, """
            INSERT INTO inventory (sku, name, on_hand, reserved, version) VALUES (@sku, @name, @on_hand, @reserved, @version)
            ON CONFLICT (sku) DO UPDATE SET name = excluded.name, on_hand = excluded.on_hand, reserved = excluded.reserved, version = excluded.version
            """, ct, ("sku", item.Sku), ("name", item.Name), ("on_hand", item.OnHand), ("reserved", item.Reserved), ("version", item.Version));
    }

    /// <summary>Checks the database answers, for the readiness probe.</summary>
    public async Task Ping(CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await Exec(conn, null, "SELECT 1", ct);
    }

    /* ---------- Reads ---------- */

    const string InventoryColumns = "sku, name, on_hand, reserved, version";
    const string OrderColumns = "id, client_id, status, version, created_at, lines, history, reference, ship_to, shipment";
    const string DeliveryColumns = "id, event_id, subscription_id, state, attempts, next_attempt_at, delivered_at, last_error";

    public async Task<InventoryItem?> GetInventory(string sku, CancellationToken ct = default) =>
        One(await Query($"SELECT {InventoryColumns} FROM inventory WHERE sku = upper(@sku)", ReadInventory, ct, ("sku", sku)));

    public Task<IReadOnlyList<InventoryItem>> ListInventory(CancellationToken ct = default) =>
        Query($"SELECT {InventoryColumns} FROM inventory ORDER BY sku", ReadInventory, ct);

    public async Task<Order?> GetOrder(string id, CancellationToken ct = default) =>
        One(await Query($"SELECT {OrderColumns} FROM orders WHERE id = upper(@id)", ReadOrder, ct, ("id", id)));

    public Task<IReadOnlyList<Order>> ListOrders(OrderStatus? status, int limit, CancellationToken ct = default) =>
        Query($"SELECT {OrderColumns} FROM orders WHERE (@status::text IS NULL OR status = @status::text) ORDER BY created_at DESC, id DESC LIMIT @limit",
            ReadOrder, ct, ("status", status?.ToString()), ("limit", limit));

    public Task<IReadOnlyList<Order>> Backordered(string sku, CancellationToken ct = default) =>
        // Containment (@>) on the lines array uses the partial GIN index.
        Query($"""
            SELECT {OrderColumns} FROM orders
            WHERE status = 'Backordered' AND lines @> jsonb_build_array(jsonb_build_object('sku', upper(@sku::text)))
            ORDER BY created_at, id
            """, ReadOrder, ct, ("sku", sku));

    public async Task<IdempotencyRecord?> GetIdempotency(string clientId, string key, CancellationToken ct = default) =>
        One(await Query("SELECT client_id, key, request_hash, response, created_at FROM idempotency WHERE client_id = @client AND key = @key",
            r => new IdempotencyRecord(r.GetString(0), r.GetString(1), r.GetString(2), FromJson<Order>(r.GetString(3)), Time(r, 4)),
            ct, ("client", clientId), ("key", key)));

    public async Task<string> NextOrderId(CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await using var cmd = new NpgsqlCommand("SELECT nextval('order_number')", conn);
        return $"ORD-{(long)(await cmd.ExecuteScalarAsync(ct))!}";
    }

    public Task<IReadOnlyList<WebhookSubscription>> Subscriptions(CancellationToken ct = default) =>
        Query("SELECT id, url, secret, created_at FROM subscriptions ORDER BY created_at, id",
            r => new WebhookSubscription(r.GetString(0), r.GetString(1), r.GetString(2), Time(r, 3)), ct);

    public async Task AddSubscription(WebhookSubscription subscription, CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await Exec(conn, null, "INSERT INTO subscriptions (id, url, secret, created_at) VALUES (@id, @url, @secret, @at)",
            ct, ("id", subscription.Id), ("url", subscription.Url), ("secret", subscription.Secret), ("at", Utc(subscription.CreatedAt)));
    }

    const string EventColumns = "id, type, order_id, status, order_version, at";

    public Task<IReadOnlyList<OrderEvent>> ListEvents(int limit, CancellationToken ct = default) =>
        Query($"SELECT {EventColumns} FROM events ORDER BY seq DESC LIMIT @limit", ReadEvent, ct, ("limit", limit));

    public async Task<OrderEvent?> GetEvent(string id, CancellationToken ct = default) =>
        One(await Query($"SELECT {EventColumns} FROM events WHERE id = @id", ReadEvent, ct, ("id", id)));

    public Task<IReadOnlyList<StockMovement>> ListMovements(string sku, int limit, CancellationToken ct = default) =>
        Query("""
            SELECT id, sku, kind, on_hand_change, reserved_change, on_hand_after, reserved_after, order_id, note, actor, at
            FROM stock_movements WHERE sku = upper(@sku) ORDER BY seq DESC LIMIT @limit
            """, r => new StockMovement(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6),
                MaybeString(r, 7), MaybeString(r, 8), MaybeString(r, 9), Time(r, 10)), ct, ("sku", sku), ("limit", limit));

    public Task<IReadOnlyList<Delivery>> ListDeliveries(int limit, CancellationToken ct = default) =>
        Query($"SELECT {DeliveryColumns} FROM deliveries ORDER BY next_attempt_at DESC, id DESC LIMIT @limit", ReadDelivery, ct, ("limit", limit));

    /// <summary>
    /// Claims the deliveries that are due, so several dispatchers (one per API instance) can work the
    /// outbox at once: <c>FOR UPDATE SKIP LOCKED</c> hands each row to one of them, and the claim keeps the
    /// others off it until <see cref="UpdateDelivery"/> records the outcome or the claim runs out.
    /// </summary>
    public async Task<IReadOnlyList<Delivery>> DueDeliveries(DateTimeOffset now, int max, CancellationToken ct = default)
    {
        var claimed = await Query($"""
            WITH due AS (
                SELECT id FROM deliveries
                WHERE state = 'Pending' AND next_attempt_at <= @now AND (claimed_until IS NULL OR claimed_until <= @now)
                ORDER BY next_attempt_at, id
                LIMIT @max
                FOR UPDATE SKIP LOCKED)
            UPDATE deliveries d SET claimed_until = @until FROM due WHERE d.id = due.id
            RETURNING {string.Join(", ", DeliveryColumns.Split(", ").Select(c => "d." + c))}
            """, ReadDelivery, ct, ("now", Utc(now)), ("max", max), ("until", Utc(now + _opt.DeliveryClaim)));
        return claimed.OrderBy(d => d.NextAttemptAt).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
    }

    public async Task UpdateDelivery(Delivery delivery, CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await Exec(conn, null, """
            UPDATE deliveries SET state = @state, attempts = @attempts, next_attempt_at = @next,
                delivered_at = @delivered::timestamptz, last_error = @error::text, claimed_until = NULL
            WHERE id = @id
            """, ct, ("id", delivery.Id), ("state", delivery.State.ToString()), ("attempts", delivery.Attempts), ("next", Utc(delivery.NextAttemptAt)),
            ("delivered", delivery.DeliveredAt is { } at ? Utc(at) : null), ("error", delivery.LastError));
    }

    /* ---------- The commit ---------- */

    public async Task<CommitStatus> Commit(Changeset changes, CancellationToken ct = default)
    {
        await using var conn = await Open(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await Write(conn, tx, changes, ct))
            {
                await tx.RollbackAsync(ct);
                return CommitStatus.Conflict;
            }
            await tx.CommitAsync(ct);
            return CommitStatus.Committed;
        }
        catch (PostgresException e) when (e.SqlState is "23505" or "40001" or "40P01")
        {
            // A duplicate key, a serialization failure or a deadlock: someone else got there first.
            // Disposing the transaction rolls it back.
            return CommitStatus.Conflict;
        }
    }

    /// <summary>Writes the changeset; false as soon as one row isn't at the version the caller read.</summary>
    static async Task<bool> Write(NpgsqlConnection conn, NpgsqlTransaction tx, Changeset c, CancellationToken ct)
    {
        // The idempotency key goes first, so a duplicate retry fails before it touches any stock.
        if (c.Idempotency is { } rec && await Exec(conn, tx, """
                INSERT INTO idempotency (client_id, key, request_hash, response, created_at)
                VALUES (@client, @key, @hash, @response::jsonb, @at) ON CONFLICT DO NOTHING
                """, ct, ("client", rec.ClientId), ("key", rec.Key), ("hash", rec.RequestHash), ("response", ToJson(rec.Response)), ("at", Utc(rec.CreatedAt))) != 1)
            return false;

        // Rows are always locked in the same order (inventory by SKU, then orders by id), so two
        // commits can't each hold a row the other needs.
        foreach (var (item, expected) in c.Inventory.OrderBy(v => v.Value.Sku, StringComparer.Ordinal))
        {
            var args = new (string, object?)[] { ("sku", item.Sku), ("name", item.Name), ("on_hand", item.OnHand), ("reserved", item.Reserved), ("version", item.Version), ("expected", expected) };
            var sql = expected is null
                ? "INSERT INTO inventory (sku, name, on_hand, reserved, version) VALUES (@sku, @name, @on_hand, @reserved, @version) ON CONFLICT DO NOTHING"
                : "UPDATE inventory SET name = @name, on_hand = @on_hand, reserved = @reserved, version = @version WHERE sku = @sku AND version = @expected";
            if (await Exec(conn, tx, sql, ct, args.Where(a => expected is not null || a.Item1 != "expected").ToArray()) != 1) return false;
        }

        foreach (var (order, expected) in c.Orders.OrderBy(v => v.Value.Id, StringComparer.Ordinal))
        {
            var args = new List<(string, object?)>
            {
                ("id", order.Id), ("client", order.ClientId), ("status", order.Status.ToString()), ("version", order.Version),
                ("created", Utc(order.CreatedAt)), ("lines", ToJson(order.Lines)), ("history", ToJson(order.History)),
                ("reference", order.Reference), ("ship_to", order.ShipTo is null ? null : ToJson(order.ShipTo)),
                ("shipment", order.Shipment is null ? null : ToJson(order.Shipment)),
            };
            string sql;
            if (expected is null)
                sql = """
                    INSERT INTO orders (id, client_id, status, version, created_at, lines, history, reference, ship_to, shipment)
                    VALUES (@id, @client, @status, @version, @created, @lines::jsonb, @history::jsonb, @reference::text, @ship_to::jsonb, @shipment::jsonb) ON CONFLICT DO NOTHING
                    """;
            else
            {
                args.Add(("expected", expected));
                sql = """
                    UPDATE orders SET status = @status, version = @version, lines = @lines::jsonb, history = @history::jsonb,
                        reference = @reference::text, ship_to = @ship_to::jsonb, shipment = @shipment::jsonb
                    WHERE id = @id AND version = @expected
                    """;
            }
            if (await Exec(conn, tx, sql, ct, [.. args]) != 1) return false;
        }

        foreach (var m in c.Movements)
            await Exec(conn, tx, """
                INSERT INTO stock_movements (id, sku, kind, on_hand_change, reserved_change, on_hand_after, reserved_after, order_id, note, actor, at)
                VALUES (@id, @sku, @kind, @dh, @dr, @h, @r, @order::text, @note::text, @actor::text, @at)
                """, ct, ("id", m.Id), ("sku", m.Sku), ("kind", m.Kind), ("dh", m.OnHandChange), ("dr", m.ReservedChange), ("h", m.OnHandAfter),
                ("r", m.ReservedAfter), ("order", m.OrderId), ("note", m.Note), ("actor", m.Actor), ("at", Utc(m.At)));

        foreach (var e in c.Events)
            await Exec(conn, tx, "INSERT INTO events (id, type, order_id, status, order_version, at) VALUES (@id, @type, @order, @status, @version, @at)",
                ct, ("id", e.Id), ("type", e.Type), ("order", e.OrderId), ("status", e.Status.ToString()), ("version", e.OrderVersion), ("at", Utc(e.At)));

        foreach (var d in c.Deliveries)
            await Exec(conn, tx, """
                INSERT INTO deliveries (id, event_id, subscription_id, state, attempts, next_attempt_at, delivered_at, last_error)
                VALUES (@id, @event, @sub, @state, @attempts, @next, @delivered::timestamptz, @error::text)
                """, ct, ("id", d.Id), ("event", d.EventId), ("sub", d.SubscriptionId), ("state", d.State.ToString()), ("attempts", d.Attempts),
                ("next", Utc(d.NextAttemptAt)), ("delivered", d.DeliveredAt is { } at ? Utc(at) : null), ("error", d.LastError));
        return true;
    }

    /* ---------- Plumbing ---------- */

    internal static async Task<int> Exec(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    async Task<IReadOnlyList<T>> Query<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var conn = await Open(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await r.ReadAsync(ct)) rows.Add(read(r));
        return rows;
    }

    static T? One<T>(IReadOnlyList<T> rows) where T : class => rows.Count > 0 ? rows[0] : null;

    // Npgsql writes timestamptz from UTC DateTimes and reads them back as UTC.
    static DateTime Utc(DateTimeOffset t) => t.UtcDateTime;
    static DateTimeOffset Time(NpgsqlDataReader r, int i) => new(DateTime.SpecifyKind(r.GetFieldValue<DateTime>(i), DateTimeKind.Utc));
    static DateTimeOffset? MaybeTime(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : Time(r, i);
    static string? MaybeString(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    static string ToJson<T>(T value) => JsonSerializer.Serialize(value, Json);
    static T FromJson<T>(string json) => JsonSerializer.Deserialize<T>(json, Json) ?? throw new InvalidDataException("Stored JSON was empty.");

    static InventoryItem ReadInventory(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt64(4));

    static Order ReadOrder(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), FromJson<OrderLine[]>(r.GetString(5)), Enum.Parse<OrderStatus>(r.GetString(2)),
        r.GetInt64(3), Time(r, 4), FromJson<StatusChange[]>(r.GetString(6)), MaybeString(r, 7), r.IsDBNull(8) ? null : FromJson<Address>(r.GetString(8)), r.IsDBNull(9) ? null : FromJson<Shipment>(r.GetString(9)));

    static OrderEvent ReadEvent(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), Enum.Parse<OrderStatus>(r.GetString(3)), r.GetInt64(4), Time(r, 5));

    static Delivery ReadDelivery(NpgsqlDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetString(2), Enum.Parse<DeliveryState>(r.GetString(3)), r.GetInt32(4), Time(r, 5), MaybeTime(r, 6), MaybeString(r, 7));
}
