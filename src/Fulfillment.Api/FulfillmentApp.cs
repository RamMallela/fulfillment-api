using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Fulfillment.Core;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Fulfillment.Api;

public sealed record PlaceOrderBody(IReadOnlyList<OrderLine>? Lines);
public sealed record RestockBody(int Quantity);
public sealed record SubscribeBody(string Url, string? Secret);

public sealed class RateLimitOptions
{
    public int Burst { get; set; } = 120;
    public int PerSecond { get; set; } = 60;
}

public sealed class DispatcherSettings
{
    public int IntervalMs { get; set; } = 500;
    public int MaxAttempts { get; set; } = 8;
    public int BaseDelayMs { get; set; } = 1000;
}

/// <summary>
/// Builds the HTTP API. Program.cs runs it; tests build it with their own store and webhook sender and
/// call it over real HTTP.
/// </summary>
public static class FulfillmentApp
{
    public const string ClientHeader = "X-Client-Id";
    public const string IdempotencyHeader = "Idempotency-Key";
    static readonly string[] Endpoints = ["POST /v1/orders", "GET /v1/orders/{id}", "POST /v1/orders/{id}/{pick|pack|ship|cancel}", "GET /v1/inventory", "POST /v1/inventory/{sku}/restock", "POST /v1/webhooks", "GET /v1/events", "GET /v1/stats"];
    const string ErrorDocs = "https://github.com/RamMallela/fulfillment-api/blob/main/docs/errors.md#";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        var services = builder.Services;
        var config = builder.Configuration.GetSection("Fulfillment");

        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });
        services.AddProblemDetails(o => o.CustomizeProblemDetails = c => c.ProblemDetails.Extensions["traceId"] = c.HttpContext.TraceIdentifier);
        services.TryAddSingleton(TimeProvider.System);
#if NUGET
        // With a connection string, orders live in PostgreSQL; without one, in memory (demos and tests).
        if (builder.Configuration.GetConnectionString("Fulfillment") is { Length: > 0 } connection)
            services.TryAddSingleton<IFulfillmentStore>(_ => new Fulfillment.Postgres.PostgresStore(connection, new Fulfillment.Postgres.PostgresStoreOptions
            {
                SeedCatalog = config.GetValue("SeedCatalog", true),
            }));
#endif
        services.TryAddSingleton<IFulfillmentStore>(_ => Catalog.Seeded());
        services.TryAddSingleton(sp => new FulfillmentService(sp.GetRequiredService<IFulfillmentStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddHttpClient<HttpWebhookSender>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.TryAddSingleton<IWebhookSender>(sp => sp.GetRequiredService<HttpWebhookSender>());
        services.Configure<DispatcherSettings>(config.GetSection("Dispatcher"));
        services.AddSingleton<DispatcherHeartbeat>();
        services.AddHostedService<DispatcherWorker>();
        services.AddHealthChecks()
            .AddCheck<StoreHealthCheck>("store", tags: ["ready"])
            .AddCheck<DispatcherHealthCheck>("outbox-dispatcher", tags: ["ready"]);
        services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()
            .WithExposedHeaders("ETag", "Location", "Idempotent-Replayed", "Retry-After")));

        // A token bucket per client: a burst allowance that refills steadily. Clients are told when to retry.
        var limits = config.GetSection("RateLimit").Get<RateLimitOptions>() ?? new();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetTokenBucketLimiter(ClientOf(ctx), _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = limits.Burst,
                    TokensPerPeriod = limits.PerSecond,
                    ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                    QueueLimit = 0,
                    AutoReplenishment = true,
                }));
            o.OnRejected = async (ctx, ct) =>
            {
                var retry = ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromSeconds(1);
                ctx.HttpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await Results.Problem(title: "Too many requests", detail: $"Slow down: this client can send {limits.PerSecond} requests a second, with bursts up to {limits.Burst}.",
                    statusCode: 429, type: ErrorDocs + "rate-limited").ExecuteAsync(ctx.HttpContext);
            };
        });
#if NUGET
        services.AddOpenApi();
#endif

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseCors();
        app.UseRateLimiter();
#if NUGET
        app.MapOpenApi();
#endif
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });
        app.MapGet("/", () => Results.Ok(new
        {
            name = "Fulfillment API",
            docs = "https://github.com/RamMallela/fulfillment-api",
            storage = app.Services.GetRequiredService<IFulfillmentStore>() is InMemoryStore ? "memory" : "postgres",
            endpoints = Endpoints,
        })).ExcludeFromDescription();

        var v1 = app.MapGroup("/v1");
        MapOrders(v1.MapGroup("/orders").WithTags("Orders"));
        MapInventory(v1.MapGroup("/inventory").WithTags("Inventory"));
        MapWebhooks(v1);
        return app;
    }

    /* ---------- Orders ---------- */

    static void MapOrders(RouteGroupBuilder g)
    {
        g.MapPost("/", async Task<IResult> (HttpContext http, [FromBody] PlaceOrderBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var key = http.Request.Headers[IdempotencyHeader].ToString();
            var r = await svc.PlaceOrder(ClientOf(http), key, body.Lines ?? [], ct);
            if (!r.Ok) return Problem(r.Error!);
            var (order, replayed, _) = r.Value!;
            if (replayed) http.Response.Headers["Idempotent-Replayed"] = "true";
            http.Response.Headers.ETag = ETag(order);
            return TypedResults.Created($"/v1/orders/{order.Id}", order);
        })
        .WithSummary("Place an order")
        .WithDescription("Reserves stock for every line, or backorders the whole order if any line is short. Send an Idempotency-Key header: retrying with the same key returns the original response instead of creating a second order.");

        g.MapGet("/", async (OrderStatus? status, int? limit, FulfillmentService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.Store.ListOrders(status, Math.Clamp(limit ?? 50, 1, 500), ct)))
        .WithSummary("List orders, newest first");

        g.MapGet("/{id}", async Task<IResult> (string id, HttpContext http, FulfillmentService svc, CancellationToken ct) =>
        {
            var order = await svc.Store.GetOrder(id, ct);
            if (order is null) return Problem(new Error(ErrorKind.NotFound, $"There's no order '{id}'."));
            var etag = ETag(order);
            if (http.Request.Headers.IfNoneMatch == etag) return TypedResults.StatusCode(StatusCodes.Status304NotModified);
            http.Response.Headers.ETag = etag;
            return TypedResults.Ok(order);
        })
        .WithSummary("Get an order")
        .WithDescription("Returns an ETag with the order's version. Send it back as If-Match on an action to make sure nobody changed the order in between.");

        g.MapPost("/{id}/{action}", async Task<IResult> (string id, string action, HttpContext http, FulfillmentService svc, CancellationToken ct) =>
        {
            if (!Enum.TryParse<OrderAction>(action, ignoreCase: true, out var act) || !Enum.IsDefined(act))
                return Problem(new Error(ErrorKind.NotFound, $"'{action}' isn't an action. Use pick, pack, ship or cancel."));
            long? expected = null;
            var ifMatch = http.Request.Headers.IfMatch.ToString();
            if (ifMatch.Length > 0)
            {
                if (!TryParseETag(ifMatch, out var v)) return Problem(new Error(ErrorKind.Validation, "If-Match should be an ETag from this API, like \"3\".", new Dictionary<string, string[]> { ["If-Match"] = ["Not an ETag from this API."] }));
                expected = v;
            }
            var r = await svc.Act(id, act, expected, ct);
            if (!r.Ok) return Problem(r.Error!);
            http.Response.Headers.ETag = ETag(r.Value!);
            return TypedResults.Ok(r.Value);
        })
        .WithSummary("Pick, pack, ship or cancel an order")
        .WithDescription("Moves the order one step. Invalid moves (shipping before packing, anything after shipping) are refused with 409 and an explanation. With If-Match, a stale version is refused with 412.");
    }

    /* ---------- Inventory ---------- */

    static void MapInventory(RouteGroupBuilder g)
    {
        g.MapGet("/", async (FulfillmentService svc, CancellationToken ct) => TypedResults.Ok(await svc.Store.ListInventory(ct)))
            .WithSummary("Stock for every SKU: on hand, reserved and available");
        g.MapGet("/{sku}", async Task<IResult> (string sku, FulfillmentService svc, CancellationToken ct) =>
            await svc.Store.GetInventory(sku, ct) is { } item ? TypedResults.Ok(item) : Problem(new Error(ErrorKind.NotFound, $"There's no SKU '{sku}'.")))
            .WithSummary("Stock for one SKU");
        g.MapPost("/{sku}/restock", async Task<IResult> (string sku, [FromBody] RestockBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var r = await svc.Restock(sku, body.Quantity, ct);
            return r.Ok ? TypedResults.Ok(r.Value) : Problem(r.Error!);
        })
        .WithSummary("Receive stock")
        .WithDescription("Adds units, then allocates waiting backorders for this SKU, oldest first.");
    }

    /* ---------- Webhooks, events, stats ---------- */

    static void MapWebhooks(RouteGroupBuilder v1)
    {
        v1.MapPost("/webhooks", async Task<IResult> ([FromBody] SubscribeBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var r = await svc.Subscribe(body.Url, body.Secret, ct);
            return r.Ok ? TypedResults.Created($"/v1/webhooks/{r.Value!.Id}", r.Value) : Problem(r.Error!);
        })
        .WithTags("Webhooks").WithSummary("Subscribe a URL to order events")
        .WithDescription("Every order change is posted to the URL as JSON, signed with HMAC-SHA256 in the Fulfillment-Signature header. Delivery is at least once: use the event id to ignore duplicates. The secret is only shown here.");

        v1.MapGet("/events", async (int? limit, FulfillmentService svc, CancellationToken ct) => TypedResults.Ok(await svc.Store.ListEvents(Math.Clamp(limit ?? 50, 1, 500), ct)))
            .WithTags("Webhooks").WithSummary("Recent order events, newest first");
        v1.MapGet("/deliveries", async (int? limit, FulfillmentService svc, CancellationToken ct) => TypedResults.Ok(await svc.Store.ListDeliveries(Math.Clamp(limit ?? 50, 1, 500), ct)))
            .WithTags("Webhooks").WithSummary("Webhook deliveries: pending, delivered or dead, with attempts and the last error");

        v1.MapGet("/stats", async (FulfillmentService svc, CancellationToken ct) =>
        {
            var orders = await svc.Store.ListOrders(null, int.MaxValue, ct);
            return TypedResults.Ok(new
            {
                orders = Enum.GetValues<OrderStatus>().ToDictionary(s => JsonNamingPolicy.CamelCase.ConvertName(s.ToString()), s => orders.Count(o => o.Status == s)),
                conflictsRetried = Telemetry.Totals.Conflicts,
                idempotentReplays = Telemetry.Totals.Replays,
                webhooksDelivered = Telemetry.Totals.Delivered,
                webhookFailures = Telemetry.Totals.Failed,
            });
        }).WithTags("Stats").WithSummary("Counts for dashboards: orders by status, races retried, retries replayed, webhook outcomes");
    }

    /* ---------- Helpers ---------- */

    /// <summary>Which client a request belongs to, for idempotency keys and rate limits.</summary>
    public static string ClientOf(HttpContext ctx)
    {
        var id = ctx.Request.Headers[ClientHeader].ToString();
        if (id.Length is > 0 and <= 64) return id;
        return ctx.Connection.RemoteIpAddress?.ToString() ?? IPAddress.Loopback.ToString();
    }

    static string ETag(Order o) => $"\"{o.Version}\"";

    static bool TryParseETag(string value, out long version)
    {
        var v = value.Trim();
        if (v.StartsWith("W/", StringComparison.Ordinal)) v = v[2..];
        return long.TryParse(v.Trim('"'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out version);
    }

    /// <summary>Maps engine errors to RFC 9457 problem details with a stable type per kind.</summary>
    static IResult Problem(Error e)
    {
        if (e.Kind == ErrorKind.Validation && e.Fields is { Count: > 0 })
            return TypedResults.ValidationProblem(e.Fields.ToDictionary(), detail: e.Message, type: ErrorDocs + "validation", title: "The request isn't valid");
        var (status, slug, title) = e.Kind switch
        {
            ErrorKind.NotFound => (404, "not-found", "Not found"),
            ErrorKind.InvalidTransition => (409, "invalid-transition", "That move isn't allowed"),
            ErrorKind.PreconditionFailed => (412, "stale-version", "The order changed since you read it"),
            ErrorKind.IdempotencyMismatch => (422, "idempotency-key-reused", "Idempotency-Key reused for a different request"),
            ErrorKind.Contention => (503, "contention", "Too much contention, retry"),
            _ => (400, "validation", "The request isn't valid"),
        };
        return new ProblemWithHeaders(TypedResults.Problem(detail: e.Message, statusCode: status, title: title, type: ErrorDocs + slug), e.Kind == ErrorKind.Contention ? "1" : null);
    }

    sealed class ProblemWithHeaders(ProblemHttpResult inner, string? retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext http)
        {
            if (retryAfter is not null) http.Response.Headers.RetryAfter = retryAfter;
            return inner.ExecuteAsync(http);
        }
    }
}
