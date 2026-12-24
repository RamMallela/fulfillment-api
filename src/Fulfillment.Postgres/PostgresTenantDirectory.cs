using System.Collections.Concurrent;
using Fulfillment.Core;
using Npgsql;

namespace Fulfillment.Postgres;

/// <summary>
/// Tenants and API keys in PostgreSQL. The directory's own tables live in the <c>fulfillment</c> schema,
/// and each tenant's stock and orders in a schema of its own (<c>t_acme_outdoor</c> for tenant
/// <c>acme-outdoor</c>), all on one connection pool.
/// </summary>
public sealed class PostgresTenantDirectory : ITenantDirectory, IAsyncDisposable
{
    const string Control = "fulfillment";
    readonly NpgsqlDataSource _db;
    readonly TimeProvider _clock;
    readonly PostgresStoreOptions _storeOptions;
    readonly TimeSpan _keyCache;
    readonly Lazy<Task> _ready;
    readonly ConcurrentDictionary<string, PostgresStore> _stores = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, (Tenant? Tenant, DateTimeOffset Until)> _seen = new(StringComparer.Ordinal);

    /// <param name="keyCache">
    /// How long a key lookup is remembered, so busy clients don't cost a query per request. A revoked key
    /// stops working on this instance at once, and on other instances within this time.
    /// </param>
    public PostgresTenantDirectory(string connectionString, TimeProvider clock, PostgresStoreOptions? storeOptions = null, TimeSpan? keyCache = null)
    {
        _db = NpgsqlDataSource.Create(connectionString);
        _clock = clock;
        _storeOptions = storeOptions ?? new();
        _keyCache = keyCache ?? TimeSpan.FromSeconds(30);
        _ready = new(Prepare, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string Storage => "postgres";

    public static string SchemaFor(string tenantId) => "t_" + tenantId.Replace('-', '_');

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _stores.Values) await s.DisposeAsync();
        await _db.DisposeAsync();
    }

    async Task Prepare()
    {
        await using var conn = await _db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await PostgresStore.Exec(conn, tx, "SELECT pg_advisory_xact_lock(74617)", CancellationToken.None);
        await PostgresStore.Exec(conn, tx, $"CREATE SCHEMA IF NOT EXISTS {Control}", CancellationToken.None);
        await PostgresStore.Exec(conn, tx, $"SET LOCAL search_path TO {Control}", CancellationToken.None);
        await Migrations.Apply(conn, tx, "control", CancellationToken.None);
        await tx.CommitAsync();
    }

    async Task<NpgsqlConnection> Open(CancellationToken ct)
    {
        await _ready.Value.WaitAsync(ct);
        var conn = await _db.OpenConnectionAsync(ct);
        await PostgresStore.Exec(conn, null, $"SET search_path TO {Control}", ct);
        return conn;
    }

    async Task<List<T>> Query<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var conn = await Open(ct);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await r.ReadAsync(ct)) rows.Add(read(r));
        return rows;
    }

    async Task<int> Exec(string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var conn = await Open(ct);
        return await PostgresStore.Exec(conn, null, sql, ct, args);
    }

    static DateTimeOffset Time(NpgsqlDataReader r, int i) => new(DateTime.SpecifyKind(r.GetFieldValue<DateTime>(i), DateTimeKind.Utc));
    static Tenant ReadTenant(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), Time(r, 2));
    static ApiKeyInfo ReadKey(NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), Time(r, 4), r.IsDBNull(5) ? null : Time(r, 5));

    public async Task<Tenant?> Authenticate(string apiKey, CancellationToken ct = default)
    {
        if (!apiKey.StartsWith(Tenancy.KeyPrefix, StringComparison.Ordinal) || apiKey.Length > 100) return null;
        var hash = Tenancy.Hash(apiKey);
        var now = _clock.GetUtcNow();
        if (_seen.TryGetValue(hash, out var hit) && hit.Until > now) return hit.Tenant;
        var rows = await Query("""
            SELECT t.id, t.name, t.created_at FROM api_keys k JOIN tenants t ON t.id = k.tenant_id
            WHERE k.hash = @hash AND k.revoked_at IS NULL
            """, ReadTenant, ct, ("hash", hash));
        var tenant = rows.Count > 0 ? rows[0] : null;
        if (_seen.Count > 10_000) _seen.Clear();
        _seen[hash] = (tenant, now + _keyCache);
        return tenant;
    }

    public async Task<Tenant?> GetTenant(string id, CancellationToken ct = default)
    {
        var rows = await Query("SELECT id, name, created_at FROM tenants WHERE id = @id", ReadTenant, ct, ("id", id));
        return rows.Count > 0 ? rows[0] : null;
    }

    public async Task<IReadOnlyList<Tenant>> ListTenants(CancellationToken ct = default) =>
        await Query("SELECT id, name, created_at FROM tenants ORDER BY id", ReadTenant, ct);

    public async Task<Result<Tenant>> CreateTenant(string id, string name, CancellationToken ct = default)
    {
        var p = Tenancy.ValidateTenant(id, name);
        if (p.Count > 0) return Result<Tenant>.Fail(ErrorKind.Validation, "The tenant isn't valid.", p);
        var tenant = new Tenant(id, name.Trim(), _clock.GetUtcNow());
        var added = await Exec("INSERT INTO tenants (id, name, created_at) VALUES (@id, @name, @at) ON CONFLICT DO NOTHING", ct,
            ("id", tenant.Id), ("name", tenant.Name), ("at", tenant.CreatedAt.UtcDateTime));
        if (added == 0) return Result<Tenant>.Fail(ErrorKind.InvalidTransition, $"There's already a tenant '{id}'.");
        await ((PostgresStore)StoreFor(id)).Ping(ct); // creates the tenant's schema and tables now, not on its first request
        return Result<Tenant>.Success(tenant);
    }

    public async Task<Result<NewApiKey>> CreateKey(string tenantId, string name, CancellationToken ct = default)
    {
        var p = Tenancy.ValidateKeyName(name);
        if (p.Count > 0) return Result<NewApiKey>.Fail(ErrorKind.Validation, "The key isn't valid.", p);
        if (await GetTenant(tenantId, ct) is null) return Result<NewApiKey>.Fail(ErrorKind.NotFound, $"There's no tenant '{tenantId}'.");
        var secret = Tenancy.NewSecret();
        var key = new ApiKeyInfo(Tenancy.NewKeyId(), tenantId, name.Trim(), Tenancy.PrefixOf(secret), _clock.GetUtcNow(), null);
        await Exec("INSERT INTO api_keys (id, tenant_id, name, prefix, hash, created_at) VALUES (@id, @tenant, @name, @prefix, @hash, @at)", ct,
            ("id", key.Id), ("tenant", tenantId), ("name", key.Name), ("prefix", key.Prefix), ("hash", Tenancy.Hash(secret)), ("at", key.CreatedAt.UtcDateTime));
        return Result<NewApiKey>.Success(new NewApiKey(key, secret));
    }

    public async Task<IReadOnlyList<ApiKeyInfo>> ListKeys(string tenantId, CancellationToken ct = default) =>
        await Query("SELECT id, tenant_id, name, prefix, created_at, revoked_at FROM api_keys WHERE tenant_id = @tenant ORDER BY created_at, id", ReadKey, ct, ("tenant", tenantId));

    public async Task<bool> RevokeKey(string tenantId, string keyId, CancellationToken ct = default)
    {
        var n = await Exec("UPDATE api_keys SET revoked_at = COALESCE(revoked_at, @now) WHERE id = @id AND tenant_id = @tenant", ct,
            ("now", _clock.GetUtcNow().UtcDateTime), ("id", keyId), ("tenant", tenantId));
        _seen.Clear();
        return n == 1;
    }

    public IFulfillmentStore StoreFor(string tenantId)
    {
        if (!Tenancy.IsValidId(tenantId)) throw new ArgumentException($"'{tenantId}' isn't a tenant id.", nameof(tenantId));
        return _stores.GetOrAdd(tenantId, id => new PostgresStore(_db, SchemaFor(id), _storeOptions));
    }

    public async Task Ping(CancellationToken ct = default) => await Exec("SELECT 1", ct);
}
