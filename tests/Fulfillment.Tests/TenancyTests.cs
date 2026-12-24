using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Fulfillment.Api;
using Fulfillment.Postgres;
using Npgsql;

namespace Fulfillment.Tests;

/// <summary>What every tenant directory must do, run against the in-memory one and the PostgreSQL one.</summary>
public static class DirectoryContract
{
    public static async Task Keys_open_their_own_tenant_and_nothing_else(ITenantDirectory dir)
    {
        Assert.True((await dir.CreateTenant("acme", "Acme Outdoor")).Ok);
        Assert.True((await dir.CreateTenant("birch", "Birch & Co")).Ok);
        var acme = (await dir.CreateKey("acme", "shopify-sync")).Value!;
        var birch = (await dir.CreateKey("birch", "erp")).Value!;

        Assert.StartsWith("fk_", acme.Secret, StringComparison.Ordinal);
        Assert.Equal("acme", (await dir.Authenticate(acme.Secret))!.Id);
        Assert.Equal("birch", (await dir.Authenticate(birch.Secret))!.Id);
        Assert.Null(await dir.Authenticate(acme.Secret + "x"));
        Assert.Null(await dir.Authenticate("fk_" + new string('A', 40)));

        Assert.True(await dir.RevokeKey("acme", acme.Key.Id));
        Assert.Null(await dir.Authenticate(acme.Secret));
        Assert.Equal("birch", (await dir.Authenticate(birch.Secret))!.Id);
        Assert.False(await dir.RevokeKey("birch", acme.Key.Id)); // another tenant's key
    }

    public static async Task Listed_keys_show_a_prefix_never_the_secret(ITenantDirectory dir)
    {
        await dir.CreateTenant("acme", "Acme Outdoor");
        var created = (await dir.CreateKey("acme", "shopify-sync")).Value!;
        var listed = Assert.Single(await dir.ListKeys("acme"));
        Assert.Equal(created.Key.Id, listed.Id);
        Assert.Equal(created.Secret[..10], listed.Prefix);
        Assert.DoesNotContain(created.Secret, JsonSerializer.Serialize(listed), StringComparison.Ordinal);
        Assert.Empty(await dir.ListKeys("nobody"));
    }

    public static async Task Tenants_are_validated_and_unique(ITenantDirectory dir)
    {
        Assert.Equal(ErrorKind.Validation, (await dir.CreateTenant("Acme", "Upper case")).Error!.Kind);
        Assert.Equal(ErrorKind.Validation, (await dir.CreateTenant("a", "Too short")).Error!.Kind);
        Assert.Equal(ErrorKind.Validation, (await dir.CreateTenant("acme; drop", "Not a slug")).Error!.Kind);
        Assert.Equal(ErrorKind.Validation, (await dir.CreateTenant("acme", " ")).Error!.Kind);
        Assert.True((await dir.CreateTenant("acme-outdoor", "Acme")).Ok);
        Assert.Equal(ErrorKind.InvalidTransition, (await dir.CreateTenant("acme-outdoor", "Again")).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await dir.CreateKey("nobody", "x")).Error!.Kind);
        Assert.Equal(new[] { "acme-outdoor" }, (await dir.ListTenants()).Select(t => t.Id).ToArray());
    }

    public static async Task Each_tenant_has_its_own_stock_and_orders(ITenantDirectory dir)
    {
        await dir.CreateTenant("acme", "Acme");
        await dir.CreateTenant("birch", "Birch");
        var acme = new FulfillmentService(dir.StoreFor("acme"), TimeProvider.System);
        var birch = new FulfillmentService(dir.StoreFor("birch"), TimeProvider.System);

        Assert.True((await acme.UpsertProduct("TENT-2P", "Two-person tent")).Ok);
        await acme.Restock("TENT-2P", 5);
        var order = (await acme.PlaceOrder("c1", "k1", Make.Lines(("TENT-2P", 2)))).Value!.Order;

        Assert.Null(await dir.StoreFor("birch").GetInventory("TENT-2P"));
        Assert.Null(await dir.StoreFor("birch").GetOrder(order.Id));
        Assert.Empty(await dir.StoreFor("birch").ListOrders(null, 10));
        Assert.Equal(ErrorKind.Validation, (await birch.PlaceOrder("c1", "k1", Make.Lines(("TENT-2P", 1)))).Error!.Kind);
        Assert.Equal(2, (await dir.StoreFor("acme").GetInventory("TENT-2P"))!.Reserved);
    }
}

public sealed class InMemoryDirectoryContract
{
    static InMemoryTenantDirectory New() => new(TimeProvider.System);
    [Fact] public Task Keys_open_their_own_tenant_and_nothing_else() => DirectoryContract.Keys_open_their_own_tenant_and_nothing_else(New());
    [Fact] public Task Listed_keys_show_a_prefix_never_the_secret() => DirectoryContract.Listed_keys_show_a_prefix_never_the_secret(New());
    [Fact] public Task Tenants_are_validated_and_unique() => DirectoryContract.Tenants_are_validated_and_unique(New());
    [Fact] public Task Each_tenant_has_its_own_stock_and_orders() => DirectoryContract.Each_tenant_has_its_own_stock_and_orders(New());
}

/// <summary>A fresh database per test, dropped afterwards, since the directory owns whole schemas.</summary>
[Collection("postgres")]
public sealed class PostgresDirectoryContract
{
    static async Task On(Func<PostgresTenantDirectory, string, Task> test)
    {
        var name = "dir_" + Guid.NewGuid().ToString("N")[..12];
        await Admin($"CREATE DATABASE {name}");
        var cs = new NpgsqlConnectionStringParts(PostgresTestDb.ConnectionString!).WithDatabase(name);
        try
        {
            await using var dir = new PostgresTenantDirectory(cs, TimeProvider.System);
            await test(dir, cs);
        }
        finally { await Admin($"DROP DATABASE {name} WITH (FORCE)"); }
    }

    static async Task Admin(string sql)
    {
        await using var db = NpgsqlDataSource.Create(PostgresTestDb.ConnectionString!);
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    [PostgresFact] public Task Keys_open_their_own_tenant_and_nothing_else() => On((d, _) => DirectoryContract.Keys_open_their_own_tenant_and_nothing_else(d));
    [PostgresFact] public Task Listed_keys_show_a_prefix_never_the_secret() => On((d, _) => DirectoryContract.Listed_keys_show_a_prefix_never_the_secret(d));
    [PostgresFact] public Task Tenants_are_validated_and_unique() => On((d, _) => DirectoryContract.Tenants_are_validated_and_unique(d));
    [PostgresFact] public Task Each_tenant_has_its_own_stock_and_orders() => On((d, _) => DirectoryContract.Each_tenant_has_its_own_stock_and_orders(d));

    [PostgresFact]
    public Task Each_tenant_gets_its_own_schema_and_every_migration_runs_once() => On(async (dir, cs) =>
    {
        await dir.CreateTenant("acme-outdoor", "Acme");
        await dir.CreateTenant("birch", "Birch");

        await using var db = NpgsqlDataSource.Create(cs);
        await using var conn = await db.OpenConnectionAsync();
        async Task<long> Count(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            return (long)(await cmd.ExecuteScalarAsync())!;
        }
        Assert.Equal(1, await Count("SELECT count(*) FROM information_schema.tables WHERE table_schema = 't_acme_outdoor' AND table_name = 'orders'"));
        Assert.Equal(1, await Count("SELECT count(*) FROM information_schema.tables WHERE table_schema = 't_birch' AND table_name = 'orders'"));
        var store = Migrations.All("store").Count;
        Assert.Equal(store, await Count("SELECT count(*) FROM t_acme_outdoor.schema_migrations"));
        Assert.Equal(Migrations.All("control").Count, await Count("SELECT count(*) FROM fulfillment.schema_migrations"));

        // A second instance starting on the same database finds everything applied and changes nothing.
        await using (var again = new PostgresTenantDirectory(cs, TimeProvider.System))
        {
            await again.ListTenants();
            await ((PostgresStore)again.StoreFor("acme-outdoor")).Ping();
        }
        Assert.Equal(store, await Count("SELECT count(*) FROM t_acme_outdoor.schema_migrations"));
        Assert.Equal(3, store);
    });
}

/// <summary>Builds a connection string with a different database, keeping the rest.</summary>
sealed class NpgsqlConnectionStringParts(string cs)
{
    public string WithDatabase(string db) =>
        string.Join(';', cs.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.TrimStart().StartsWith("Database=", StringComparison.OrdinalIgnoreCase)).Append($"Database={db}"));
}

/// <summary>The API with API keys: what an operator and their tenants see.</summary>
public sealed class ApiKeyTests
{
    const string AdminKey = "admin-key-for-tests-0123456789abcdef";
    static readonly Dictionary<string, string?> Keys = new() { ["Fulfillment:Auth:Mode"] = "ApiKeys", ["Fulfillment:Auth:AdminKey"] = AdminKey };

    static HttpRequestMessage Req(HttpMethod m, string path, string? key, object? body = null)
    {
        var r = new HttpRequestMessage(m, path);
        if (key is not null) r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    static async Task<string> TenantWithKey(TestApi api, string id)
    {
        (await api.Http.SendAsync(Req(HttpMethod.Post, "/admin/tenants", AdminKey, new { id, name = id }))).EnsureSuccessStatusCode();
        var res = await api.Http.SendAsync(Req(HttpMethod.Post, $"/admin/tenants/{id}/keys", AdminKey, new { name = "tests" }));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await TestApi.Body(res)).GetProperty("secret").GetString()!;
    }

    [Fact]
    public void The_api_wont_start_with_keys_but_no_admin_key()
    {
        var e = Assert.Throws<InvalidOperationException>(() => FulfillmentApp.Build([], b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Fulfillment:Auth:Mode"] = "ApiKeys" })));
        Assert.Contains("AdminKey", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => FulfillmentApp.Build([], b => b.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Fulfillment:Auth:AdminKey"] = "too-short" })));
    }

    [Fact]
    public async Task Requests_without_a_valid_key_are_refused()
    {
        await using var api = await TestApi.Start(settings: Keys);
        var none = await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", null));
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("Bearer", none.Headers.WwwAuthenticate.ToString());
        Assert.EndsWith("#unauthorized", (await TestApi.Body(none)).GetProperty("type").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", "fk_nope"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Http.SendAsync(Req(HttpMethod.Get, "/admin/tenants", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Http.SendAsync(Req(HttpMethod.Get, "/admin/tenants", AdminKey + "x"))).StatusCode);
        // A tenant's key is not an admin key.
        var key = await TenantWithKey(api, "acme");
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Http.SendAsync(Req(HttpMethod.Get, "/admin/tenants", key))).StatusCode);
        // Public endpoints stay public.
        Assert.Equal(HttpStatusCode.OK, (await api.Http.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Http.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Tenants_cant_see_each_others_stock_or_orders()
    {
        await using var api = await TestApi.Start(settings: Keys);
        var acme = await TenantWithKey(api, "acme");
        var birch = await TenantWithKey(api, "birch");

        Assert.Equal(HttpStatusCode.Created, (await api.Http.SendAsync(Req(HttpMethod.Put, "/v1/inventory/tent-2p", acme, new { name = "Two-person tent" }))).StatusCode);
        (await api.Http.SendAsync(Req(HttpMethod.Post, "/v1/inventory/TENT-2P/restock", acme, new { quantity = 5 }))).EnsureSuccessStatusCode();
        var place = Req(HttpMethod.Post, "/v1/orders", acme, new { lines = new[] { new { sku = "TENT-2P", quantity = 1 } } });
        place.Headers.Add("Idempotency-Key", "a-1");
        var placed = await api.Http.SendAsync(place);
        Assert.Equal(HttpStatusCode.Created, placed.StatusCode);
        var id = (await TestApi.Body(placed)).GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.OK, (await api.Http.SendAsync(Req(HttpMethod.Get, $"/v1/orders/{id}", acme))).StatusCode);
        // Without an X-Client-Id, the stock history names the key that made the change by its visible prefix.
        using (var bare = new HttpClient { BaseAddress = api.Http.BaseAddress })
            (await bare.SendAsync(Req(HttpMethod.Post, "/v1/inventory/TENT-2P/restock", acme, new { quantity = 1 }))).EnsureSuccessStatusCode();
        var history = await TestApi.Body(await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory/TENT-2P/movements", acme)));
        Assert.Equal("restock", history[0].GetProperty("kind").GetString());
        Assert.Equal(acme[..10], history[0].GetProperty("actor").GetString());
        Assert.Equal("tests", history[1].GetProperty("actor").GetString()); // the order, sent with X-Client-Id: tests
        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.SendAsync(Req(HttpMethod.Get, $"/v1/orders/{id}", birch))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.SendAsync(Req(HttpMethod.Get, $"/v1/orders/{id}", birch))).StatusCode);
        Assert.Equal(0, (await TestApi.Body(await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", birch)))).GetArrayLength());
        Assert.Equal(1, (await TestApi.Body(await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", acme)))).GetArrayLength());
    }

    [Fact]
    public async Task A_revoked_key_stops_working_and_listing_never_shows_secrets()
    {
        await using var api = await TestApi.Start(settings: Keys);
        var key = await TenantWithKey(api, "acme");
        Assert.Equal(HttpStatusCode.OK, (await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", key))).StatusCode);

        var list = await api.Http.SendAsync(Req(HttpMethod.Get, "/admin/tenants/acme/keys", AdminKey));
        var text = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(key, text, StringComparison.Ordinal);
        var keyId = JsonDocument.Parse(text).RootElement[0].GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.NoContent, (await api.Http.SendAsync(Req(HttpMethod.Delete, $"/admin/tenants/acme/keys/{keyId}", AdminKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.Http.SendAsync(Req(HttpMethod.Get, "/v1/inventory", key))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.SendAsync(Req(HttpMethod.Delete, "/admin/tenants/acme/keys/key_nope", AdminKey))).StatusCode);
    }

    [Fact]
    public async Task Open_mode_has_no_admin_api()
    {
        await using var api = await TestApi.Start();
        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.GetAsync("/admin/tenants")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.Http.GetAsync("/v1/inventory")).StatusCode);
    }
}

/// <summary>Products, stock corrections and order details, through the API.</summary>
public sealed class CatalogAndOrderDetailTests
{
    [Fact]
    public async Task Shipping_records_the_carrier_and_tracking_and_the_history_shows_it()
    {
        await using var api = await TestApi.Start();
        var id = (await TestApi.Body(await api.PlaceOrder("s-1", ("MUG-CER-12", 2)))).GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Http.PostAsJsonAsync($"/v1/orders/{id}/pick", new { carrier = "UPS", trackingNumber = "1Z" })).StatusCode);
        (await api.Http.PostAsync($"/v1/orders/{id}/pick", null)).EnsureSuccessStatusCode();
        (await api.Http.PostAsync($"/v1/orders/{id}/pack", null)).EnsureSuccessStatusCode();

        var bad = await api.Http.PostAsJsonAsync($"/v1/orders/{id}/ship", new { carrier = "UPS", trackingNumber = "", trackingUrl = "javascript:alert(1)", packages = new[] { new { weightGrams = 0 } } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await TestApi.Body(bad)).GetProperty("errors");
        foreach (var f in new[] { "shipment.trackingNumber", "shipment.trackingUrl", "shipment.packages[0].weightGrams" }) Assert.True(errors.TryGetProperty(f, out _), f);

        var shipped = await api.Http.PostAsJsonAsync($"/v1/orders/{id}/ship", new
        {
            carrier = "UPS", service = "Ground", trackingNumber = "1Z999AA10123456784",
            trackingUrl = "https://www.ups.com/track?tracknum=1Z999AA10123456784",
            packages = new[] { new { weightGrams = 1200, lengthMm = 300, widthMm = 200, heightMm = 150 } },
        });
        Assert.Equal(HttpStatusCode.OK, shipped.StatusCode);
        var shipment = (await TestApi.Body(shipped)).GetProperty("shipment");
        Assert.Equal("1Z999AA10123456784", shipment.GetProperty("trackingNumber").GetString());
        Assert.Equal(1200, shipment.GetProperty("packages")[0].GetProperty("weightGrams").GetInt32());

        var history = await TestApi.Body(await api.Http.GetAsync("/v1/inventory/mug-cer-12/movements"));
        Assert.Equal("ship", history[0].GetProperty("kind").GetString());
        Assert.Equal(-2, history[0].GetProperty("onHandChange").GetInt32());
        Assert.Equal("allocate", history[1].GetProperty("kind").GetString());
        Assert.Equal("tests", history[0].GetProperty("actor").GetString());
    }

    [Fact]
    public async Task Skus_are_created_renamed_and_validated()
    {
        await using var api = await TestApi.Start(settings: new() { ["Fulfillment:SeedCatalog"] = "false" });
        var created = await api.Http.PutAsJsonAsync("/v1/inventory/tent-2p", new { name = "Two-person tent" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = await TestApi.Body(created);
        Assert.Equal("TENT-2P", item.GetProperty("sku").GetString());
        Assert.Equal(0, item.GetProperty("onHand").GetInt32());

        var renamed = await api.Http.PutAsJsonAsync("/v1/inventory/TENT-2P", new { name = "2P tent, green" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("2P tent, green", (await TestApi.Body(renamed)).GetProperty("name").GetString());

        Assert.Equal(HttpStatusCode.BadRequest, (await api.Http.PutAsJsonAsync("/v1/inventory/bad%20sku", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.Http.PutAsJsonAsync("/v1/inventory/OK-1", new { name = "" })).StatusCode);
        Assert.Equal(1, (await TestApi.Body(await api.Http.GetAsync("/v1/inventory"))).GetArrayLength());
    }

    [Fact]
    public async Task Adjustments_need_a_reason_and_cant_take_promised_units()
    {
        await using var api = await TestApi.Start();
        (await api.PlaceOrder("o-1", ("KB-MECH-TKL", 10))).EnsureSuccessStatusCode(); // 15 on hand, 10 promised

        Assert.Equal(HttpStatusCode.BadRequest, (await api.Http.PostAsJsonAsync("/v1/inventory/KB-MECH-TKL/adjust", new { delta = -2, reason = "" })).StatusCode);
        var tooMuch = await api.Http.PostAsJsonAsync("/v1/inventory/KB-MECH-TKL/adjust", new { delta = -6, reason = "cycle count" });
        Assert.Equal(HttpStatusCode.Conflict, tooMuch.StatusCode);
        Assert.Contains("promised", (await TestApi.Body(tooMuch)).GetProperty("detail").GetString(), StringComparison.Ordinal);

        var ok = await TestApi.Body(await api.Http.PostAsJsonAsync("/v1/inventory/KB-MECH-TKL/adjust", new { delta = -5, reason = "two damaged, three missing" }));
        Assert.Equal(10, ok.GetProperty("item").GetProperty("onHand").GetInt32());
        Assert.Equal(0, ok.GetProperty("item").GetProperty("available").GetInt32());

        // A backorder waits, then found units go to it.
        var waiting = await TestApi.Body(await api.PlaceOrder("o-2", ("KB-MECH-TKL", 3)));
        Assert.Equal("backordered", waiting.GetProperty("status").GetString());
        var found = await TestApi.Body(await api.Http.PostAsJsonAsync("/v1/inventory/KB-MECH-TKL/adjust", new { delta = 3, reason = "found on the wrong shelf" }));
        Assert.Equal(waiting.GetProperty("id").GetString(), found.GetProperty("allocated")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Orders_keep_their_reference_and_address_and_retries_must_match()
    {
        await using var api = await TestApi.Start();
        object Body(string reference) => new
        {
            lines = new[] { new { sku = "MUG-CER-12", quantity = 1 } },
            reference,
            shipTo = new { name = "Priya Rao", line1 = "1 Market St", city = "Tempe", region = "AZ", postalCode = "85281", country = "us" },
        };
        async Task<HttpResponseMessage> Send(object body, string key)
        {
            var r = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(body) };
            r.Headers.Add("Idempotency-Key", key);
            return await api.Http.SendAsync(r);
        }

        var first = await Send(Body("#1042"), "ref-1");
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var order = await TestApi.Body(first);
        Assert.Equal("#1042", order.GetProperty("reference").GetString());
        Assert.Equal("US", order.GetProperty("shipTo").GetProperty("country").GetString());
        var fetched = await TestApi.Body(await api.Http.GetAsync($"/v1/orders/{order.GetProperty("id").GetString()}"));
        Assert.Equal("Tempe", fetched.GetProperty("shipTo").GetProperty("city").GetString());

        Assert.Equal("true", (await Send(Body("#1042"), "ref-1")).Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal((HttpStatusCode)422, (await Send(Body("#9999"), "ref-1")).StatusCode);

        var bad = await Send(new { lines = new[] { new { sku = "MUG-CER-12", quantity = 1 } }, shipTo = new { name = "X", line1 = "", city = "Tempe", postalCode = "1", country = "USA" } }, "ref-2");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await TestApi.Body(bad)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("shipTo.line1", out _));
        Assert.True(errors.TryGetProperty("shipTo.country", out _));
    }
}
