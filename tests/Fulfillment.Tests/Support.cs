using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Fulfillment.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fulfillment.Tests;

/// <summary>A clock tests move by hand.</summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    DateTimeOffset _now = start;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
    public static ManualClock At2027() => new(new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero));
}

/// <summary>Records what would have been sent, and fails the first N sends.</summary>
public sealed class RecordingSender(int failFirst = 0) : IWebhookSender
{
    int _calls;
    public ConcurrentQueue<WebhookPayload> Sent { get; } = new();
    public int Calls => _calls;

    public Task<SendResult> Send(WebhookSubscription subscription, WebhookPayload payload, CancellationToken ct)
    {
        if (Interlocked.Increment(ref _calls) <= failFirst) return Task.FromResult(new SendResult(false, "HTTP 503"));
        Sent.Enqueue(payload);
        return Task.FromResult(new SendResult(true));
    }
}

public static class Make
{
    public static FulfillmentService Service(out InMemoryStore store, TimeProvider? clock = null, InMemoryStoreOptions? options = null)
    {
        store = Catalog.Seeded(options);
        return new FulfillmentService(store, clock ?? ManualClock.At2027());
    }

    public static OrderLine[] Lines(params (string Sku, int Qty)[] lines) => lines.Select(l => new OrderLine(l.Sku, l.Qty)).ToArray();

    public static async Task<Order> Allocated(FulfillmentService svc, string sku = "MUG-CER-12", int qty = 1)
    {
        var r = await svc.PlaceOrder("c1", Guid.NewGuid().ToString(), Lines((sku, qty)));
        Assert.True(r.Ok, r.Error?.Message);
        Assert.Equal(OrderStatus.Allocated, r.Value!.Order.Status);
        return r.Value.Order;
    }
}

/// <summary>The real API on a free local port, called over real HTTP.</summary>
public sealed class TestApi : IAsyncDisposable
{
    public required WebApplication App { get; init; }
    public required HttpClient Http { get; init; }
    public static readonly JsonSerializerOptions Json = Fulfillment.Core.HttpWebhookSender.Json;

    public static async Task<TestApi> Start(Action<WebApplicationBuilder>? configure = null, Dictionary<string, string?>? settings = null)
    {
        var app = FulfillmentApp.Build([], b =>
        {
            b.WebHost.UseUrls("http://127.0.0.1:0");
            b.Logging.ClearProviders();
            // Open mode (no keys) unless a test asks for API keys.
            var all = new Dictionary<string, string?> { ["Fulfillment:Auth:Mode"] = "Open" };
            foreach (var (k, v) in settings ?? []) all[k] = v;
            b.Configuration.AddInMemoryCollection(all);
            configure?.Invoke(b);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Add(FulfillmentApp.ClientHeader, "tests");
        return new TestApi { App = app, Http = http };
    }

    public Task<HttpResponseMessage> PlaceOrder(string key, params (string Sku, int Qty)[] lines)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/v1/orders") { Content = JsonContent.Create(new { lines = lines.Select(l => new { sku = l.Sku, quantity = l.Qty }) }) };
        req.Headers.Add(FulfillmentApp.IdempotencyHeader, key);
        return Http.SendAsync(req);
    }

    public static async Task<JsonElement> Body(HttpResponseMessage res) => JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
    }
}
