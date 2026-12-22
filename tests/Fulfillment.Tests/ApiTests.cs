using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fulfillment.Tests;

/// <summary>The API end to end, over real HTTP on a local port.</summary>
public class ApiTests
{
    [Fact]
    public async Task Placing_an_order_returns_201_with_location_and_etag()
    {
        await using var api = await TestApi.Start();
        var res = await api.PlaceOrder("k1", ("MUG-CER-12", 2));
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await TestApi.Body(res);
        var id = body.GetProperty("id").GetString();
        Assert.Equal($"/v1/orders/{id}", res.Headers.Location!.ToString());
        Assert.Equal("\"1\"", res.Headers.ETag!.Tag);
        Assert.Equal("allocated", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_retry_is_marked_as_a_replay_and_reuse_for_a_new_order_is_422()
    {
        await using var api = await TestApi.Start();
        var first = await TestApi.Body(await api.PlaceOrder("same", ("MUG-CER-12", 1)));
        var retry = await api.PlaceOrder("same", ("MUG-CER-12", 1));
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(first.GetProperty("id").GetString(), (await TestApi.Body(retry)).GetProperty("id").GetString());

        var reuse = await api.PlaceOrder("same", ("MUG-CER-12", 9));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reuse.StatusCode);
        Assert.EndsWith("#idempotency-key-reused", (await TestApi.Body(reuse)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Errors_are_problem_details_with_the_right_status()
    {
        await using var api = await TestApi.Start();
        var id = (await TestApi.Body(await api.PlaceOrder("k", ("MUG-CER-12", 1)))).GetProperty("id").GetString();

        var ship = await api.Http.PostAsync($"/v1/orders/{id}/ship", null);
        Assert.Equal(HttpStatusCode.Conflict, ship.StatusCode);
        Assert.Equal("application/problem+json", ship.Content.Headers.ContentType!.MediaType);
        Assert.Contains("packed first", (await TestApi.Body(ship)).GetProperty("detail").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.GetAsync("/v1/orders/ORD-1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.Http.PostAsync($"/v1/orders/{id}/teleport", null)).StatusCode);

        var invalid = await api.PlaceOrder("v", ("MUG-CER-12", 0));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.True((await TestApi.Body(invalid)).GetProperty("errors").TryGetProperty("lines[0].quantity", out _));

        var noKey = await api.Http.PostAsJsonAsync("/v1/orders", new { lines = new[] { new { sku = "MUG-CER-12", quantity = 1 } } });
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
    }

    [Fact]
    public async Task If_match_protects_against_acting_on_a_stale_read_and_if_none_match_saves_a_download()
    {
        await using var api = await TestApi.Start();
        var id = (await TestApi.Body(await api.PlaceOrder("k", ("MUG-CER-12", 1)))).GetProperty("id").GetString();

        var get = await api.Http.GetAsync($"/v1/orders/{id}");
        var etag = get.Headers.ETag!.Tag;
        var cached = new HttpRequestMessage(HttpMethod.Get, $"/v1/orders/{id}");
        cached.Headers.TryAddWithoutValidation("If-None-Match", etag);
        Assert.Equal(HttpStatusCode.NotModified, (await api.Http.SendAsync(cached)).StatusCode);

        async Task<HttpResponseMessage> Act(string action)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"/v1/orders/{id}/{action}");
            req.Headers.TryAddWithoutValidation("If-Match", etag);
            return await api.Http.SendAsync(req);
        }
        var pick = await Act("pick");
        Assert.Equal(HttpStatusCode.OK, pick.StatusCode);
        Assert.Equal("\"2\"", pick.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Act("cancel")).StatusCode);
    }

    [Fact]
    public async Task Restocking_over_http_allocates_the_backorder()
    {
        await using var api = await TestApi.Start();
        var id = (await TestApi.Body(await api.PlaceOrder("k", ("KB-MECH-TKL", 20)))).GetProperty("id").GetString();
        var res = await api.Http.PostAsJsonAsync("/v1/inventory/KB-MECH-TKL/restock", new { quantity = 10 });
        var body = await TestApi.Body(res);
        Assert.Equal(id, body.GetProperty("allocated")[0].GetProperty("id").GetString());
        Assert.Equal(5, body.GetProperty("item").GetProperty("available").GetInt32());
    }

    [Fact]
    public async Task A_client_over_its_rate_limit_gets_429_with_retry_after()
    {
        await using var api = await TestApi.Start(settings: new() { ["Fulfillment:RateLimit:Burst"] = "3", ["Fulfillment:RateLimit:PerSecond"] = "1" });
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++) codes.Add((await api.Http.GetAsync("/v1/inventory")).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        var limited = await api.Http.GetAsync("/v1/inventory");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);

        // Another client has its own bucket.
        var other = new HttpRequestMessage(HttpMethod.Get, "/v1/inventory");
        other.Headers.Add("X-Client-Id", "someone-else");
        Assert.Equal(HttpStatusCode.OK, (await api.Http.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_report_live_and_ready()
    {
        await using var api = await TestApi.Start(settings: new() { ["Fulfillment:Dispatcher:IntervalMs"] = "50" });
        Assert.Equal(HttpStatusCode.OK, (await api.Http.GetAsync("/health/live")).StatusCode);
        for (var i = 0; i < 40 && (await api.Http.GetAsync("/health/ready")).StatusCode != HttpStatusCode.OK; i++) await Task.Delay(50);
        Assert.Equal(HttpStatusCode.OK, (await api.Http.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Fifty_concurrent_http_orders_never_oversell()
    {
        var store = Catalog.Seeded(new InMemoryStoreOptions { Latency = TimeSpan.FromMilliseconds(2) });
        await using var api = await TestApi.Start(b => b.Services.AddSingleton<IFulfillmentStore>(store),
            new() { ["Fulfillment:RateLimit:Burst"] = "1000" });
        var responses = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => api.PlaceOrder($"race-{i}", ("LAMP-DESK-LED", 1))));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        var statuses = await Task.WhenAll(responses.Select(async r => (await TestApi.Body(r)).GetProperty("status").GetString()));
        Assert.Equal(10, statuses.Count(s => s == "allocated"));
        Assert.Equal(10, (await store.GetInventory("LAMP-DESK-LED"))!.Reserved);
    }

    [Fact]
    public async Task Webhooks_arrive_signed_at_a_real_receiver_even_after_it_was_down()
    {
        // A real receiver on its own port: it refuses the first two posts (as if it were down), then
        // verifies the signature on each one it accepts.
        var received = new ConcurrentQueue<string>();
        var badSignatures = 0;
        var calls = 0;
        var receiverBuilder = WebApplication.CreateBuilder();
        receiverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        receiverBuilder.Logging.ClearProviders();
        await using var receiver = receiverBuilder.Build();
        receiver.MapPost("/hooks", async (HttpRequest req) =>
        {
            if (Interlocked.Increment(ref calls) <= 2) return Results.StatusCode(503);
            var body = await new StreamReader(req.Body).ReadToEndAsync();
            if (!WebhookSignature.Verify("whsec_e2e", req.Headers[WebhookSignature.Header].ToString(), body, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)))
                Interlocked.Increment(ref badSignatures);
            received.Enqueue(req.Headers["Fulfillment-Event-Id"].ToString());
            return Results.Ok();
        });
        await receiver.StartAsync();
        var hookUrl = receiver.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/hooks";

        await using var api = await TestApi.Start(settings: new() { ["Fulfillment:Dispatcher:IntervalMs"] = "40", ["Fulfillment:Dispatcher:BaseDelayMs"] = "50" });
        var sub = await api.Http.PostAsJsonAsync("/v1/webhooks", new { url = hookUrl, secret = "whsec_e2e" });
        Assert.Equal(HttpStatusCode.Created, sub.StatusCode);
        var id = (await TestApi.Body(await api.PlaceOrder("k", ("TEE-ORG-M", 1)))).GetProperty("id").GetString();
        await api.Http.PostAsync($"/v1/orders/{id}/pick", null);

        for (var i = 0; i < 100 && received.Count < 2; i++) await Task.Delay(50);
        Assert.Equal(2, received.Distinct().Count());
        Assert.Equal(0, badSignatures);
        var deliveries = await TestApi.Body(await api.Http.GetAsync("/v1/deliveries"));
        Assert.All(deliveries.EnumerateArray(), d => Assert.Equal("delivered", d.GetProperty("state").GetString()));
        Assert.Contains(deliveries.EnumerateArray(), d => d.GetProperty("attempts").GetInt32() > 1);
    }
}
