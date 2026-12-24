using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Fulfillment.Core;

/// <summary>
/// A business whose stock and orders are kept apart from everyone else's: for a 3PL, one of the brands
/// it fulfills for. Each tenant has its own store, so one tenant's requests can never read another's rows.
/// </summary>
public sealed record Tenant(string Id, string Name, DateTimeOffset CreatedAt);

/// <summary>An API key as listed: the secret itself is never stored, only its hash and first characters.</summary>
public sealed record ApiKeyInfo(string Id, string TenantId, string Name, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

/// <summary>A key just created. <see cref="Secret"/> is shown once, here, and can't be recovered later.</summary>
public sealed record NewApiKey(ApiKeyInfo Key, string Secret);

/// <summary>Tenants, their API keys, and each tenant's store.</summary>
public interface ITenantDirectory
{
    /// <summary>"memory" or "postgres", for the API's front page.</summary>
    string Storage { get; }

    /// <summary>The tenant a key belongs to, or null if the key is unknown or revoked.</summary>
    Task<Tenant?> Authenticate(string apiKey, CancellationToken ct = default);

    Task<Tenant?> GetTenant(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Tenant>> ListTenants(CancellationToken ct = default);
    Task<Result<Tenant>> CreateTenant(string id, string name, CancellationToken ct = default);
    Task<Result<NewApiKey>> CreateKey(string tenantId, string name, CancellationToken ct = default);
    Task<IReadOnlyList<ApiKeyInfo>> ListKeys(string tenantId, CancellationToken ct = default);
    Task<bool> RevokeKey(string tenantId, string keyId, CancellationToken ct = default);

    /// <summary>The store holding this tenant's stock, orders and webhooks.</summary>
    IFulfillmentStore StoreFor(string tenantId);

    /// <summary>Throws if the storage isn't answering; for the readiness probe.</summary>
    Task Ping(CancellationToken ct = default);
}

/// <summary>Key format, hashing and naming rules shared by every directory.</summary>
public static class Tenancy
{
    public const string KeyPrefix = "fk_";
    const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>Tenant ids: 2 to 40 lowercase letters, digits and dashes, starting with a letter. They're used in URLs and schema names.</summary>
    public static bool IsValidId(string id) =>
        id.Length is >= 2 and <= 40 && char.IsAsciiLetterLower(id[0]) && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') && !id.EndsWith('-');

    public static Dictionary<string, string[]> ValidateTenant(string id, string name)
    {
        var p = new Dictionary<string, string[]>();
        if (!IsValidId(id ?? "")) p["id"] = ["Use 2 to 40 lowercase letters, digits and dashes, starting with a letter (for example acme-outdoor)."];
        if (string.IsNullOrWhiteSpace(name)) p["name"] = ["Give the tenant a name."];
        else if (name.Length > 200) p["name"] = ["Keep the name to 200 characters."];
        return p;
    }

    public static Dictionary<string, string[]> ValidateKeyName(string name)
    {
        var p = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(name)) p["name"] = ["Name the key after what will use it (for example shopify-sync), so it can be revoked on its own."];
        else if (name.Length > 100) p["name"] = ["Keep the name to 100 characters."];
        return p;
    }

    /// <summary>A new secret: "fk_" and 40 random characters, about 238 bits.</summary>
    public static string NewSecret()
    {
        Span<char> chars = stackalloc char[40];
        for (var i = 0; i < chars.Length; i++) chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return KeyPrefix + new string(chars);
    }

    /// <summary>Keys are random, so a plain SHA-256 is enough to make a leaked table useless (no salt or slow hash needed).</summary>
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>The first characters of a key, safe to show in lists so people can tell keys apart.</summary>
    public static string PrefixOf(string secret) => secret[..Math.Min(secret.Length, 10)];

    public static string NewKeyId() => "key_" + Guid.CreateVersion7().ToString("N")[..20];

    /// <summary>Compares two secrets in constant time, so response timing can't reveal how much of a guess was right.</summary>
    public static bool SameSecret(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
}

/// <summary>Tenants and keys in memory: for trying the API out and for tests. Everything is gone on restart.</summary>
public sealed class InMemoryTenantDirectory(TimeProvider clock, Func<IFulfillmentStore>? newStore = null) : ITenantDirectory
{
    readonly Lock _gate = new();
    readonly Dictionary<string, Tenant> _tenants = new(StringComparer.Ordinal);
    readonly Dictionary<string, (ApiKeyInfo Key, string Hash)> _keys = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, IFulfillmentStore> _stores = new(StringComparer.Ordinal);
    readonly Func<IFulfillmentStore> _newStore = newStore ?? (() => new InMemoryStore());

    public string Storage => "memory";

    public Task<Tenant?> Authenticate(string apiKey, CancellationToken ct = default)
    {
        var hash = Tenancy.Hash(apiKey);
        lock (_gate)
        {
            var match = _keys.Values.FirstOrDefault(k => Tenancy.SameSecret(k.Hash, hash) && k.Key.RevokedAt is null);
            return Task.FromResult(match.Key is null ? null : _tenants.GetValueOrDefault(match.Key.TenantId));
        }
    }

    public Task<Tenant?> GetTenant(string id, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_tenants.GetValueOrDefault(id));
    }

    public Task<IReadOnlyList<Tenant>> ListTenants(CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<Tenant>>(_tenants.Values.OrderBy(t => t.Id, StringComparer.Ordinal).ToList());
    }

    public Task<Result<Tenant>> CreateTenant(string id, string name, CancellationToken ct = default)
    {
        var p = Tenancy.ValidateTenant(id, name);
        if (p.Count > 0) return Task.FromResult(Result<Tenant>.Fail(ErrorKind.Validation, "The tenant isn't valid.", p));
        lock (_gate)
        {
            if (_tenants.ContainsKey(id)) return Task.FromResult(Result<Tenant>.Fail(ErrorKind.InvalidTransition, $"There's already a tenant '{id}'."));
            var t = new Tenant(id, name.Trim(), clock.GetUtcNow());
            _tenants[id] = t;
            return Task.FromResult(Result<Tenant>.Success(t));
        }
    }

    public Task<Result<NewApiKey>> CreateKey(string tenantId, string name, CancellationToken ct = default)
    {
        var p = Tenancy.ValidateKeyName(name);
        if (p.Count > 0) return Task.FromResult(Result<NewApiKey>.Fail(ErrorKind.Validation, "The key isn't valid.", p));
        lock (_gate)
        {
            if (!_tenants.ContainsKey(tenantId)) return Task.FromResult(Result<NewApiKey>.Fail(ErrorKind.NotFound, $"There's no tenant '{tenantId}'."));
            var secret = Tenancy.NewSecret();
            var key = new ApiKeyInfo(Tenancy.NewKeyId(), tenantId, name.Trim(), Tenancy.PrefixOf(secret), clock.GetUtcNow(), null);
            _keys[key.Id] = (key, Tenancy.Hash(secret));
            return Task.FromResult(Result<NewApiKey>.Success(new NewApiKey(key, secret)));
        }
    }

    public Task<IReadOnlyList<ApiKeyInfo>> ListKeys(string tenantId, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<ApiKeyInfo>>(_keys.Values.Select(k => k.Key).Where(k => k.TenantId == tenantId).OrderBy(k => k.CreatedAt).ToList());
    }

    public Task<bool> RevokeKey(string tenantId, string keyId, CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (!_keys.TryGetValue(keyId, out var k) || k.Key.TenantId != tenantId) return Task.FromResult(false);
            if (k.Key.RevokedAt is null) _keys[keyId] = (k.Key with { RevokedAt = clock.GetUtcNow() }, k.Hash);
            return Task.FromResult(true);
        }
    }

    public IFulfillmentStore StoreFor(string tenantId) => _stores.GetOrAdd(tenantId, _ => _newStore());

    public Task Ping(CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>
/// One tenant and no keys: the API's open mode, for demos and tests, where every request uses the same
/// store and no key is needed. Never for a real deployment.
/// </summary>
public sealed class SingleTenantDirectory(IFulfillmentStore store, TimeProvider clock) : ITenantDirectory
{
    public const string TenantId = "default";
    readonly Tenant _tenant = new(TenantId, "Default", clock.GetUtcNow());

    public string Storage => store is InMemoryStore ? "memory" : "postgres";
    public Tenant Only => _tenant;
    public Task<Tenant?> Authenticate(string apiKey, CancellationToken ct = default) => Task.FromResult<Tenant?>(_tenant);
    public Task<Tenant?> GetTenant(string id, CancellationToken ct = default) => Task.FromResult(id == TenantId ? _tenant : null);
    public Task<IReadOnlyList<Tenant>> ListTenants(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<Tenant>>([_tenant]);
    public Task<Result<Tenant>> CreateTenant(string id, string name, CancellationToken ct = default) => Task.FromResult(Result<Tenant>.Fail(ErrorKind.InvalidTransition, "Open mode has a single tenant."));
    public Task<Result<NewApiKey>> CreateKey(string tenantId, string name, CancellationToken ct = default) => Task.FromResult(Result<NewApiKey>.Fail(ErrorKind.InvalidTransition, "Open mode doesn't use keys."));
    public Task<IReadOnlyList<ApiKeyInfo>> ListKeys(string tenantId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ApiKeyInfo>>([]);
    public Task<bool> RevokeKey(string tenantId, string keyId, CancellationToken ct = default) => Task.FromResult(false);
    public IFulfillmentStore StoreFor(string tenantId) => store;
    public Task Ping(CancellationToken ct = default) => store.GetInventory("health-check", ct);
}
