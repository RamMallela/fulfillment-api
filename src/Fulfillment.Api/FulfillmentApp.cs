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

public sealed record PlaceOrderBody(IReadOnlyList<OrderLine>? Lines, string? Reference = null, Address? ShipTo = null);
public sealed record RestockBody(int Quantity);
public sealed record ProductBody(string Name);
public sealed record AdjustBody(int Delta, string Reason);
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
    static readonly string[] Endpoints = ["POST /v1/orders", "GET /v1/orders/{id}", "POST /v1/orders/{id}/{pick|pack|ship|cancel}", "GET /v1/inventory", "GET /v1/inventory/{sku}/movements", "PUT /v1/inventory/{sku}", "POST /v1/inventory/{sku}/restock", "POST /v1/inventory/{sku}/adjust", "POST /v1/webhooks", "GET /v1/events", "GET /v1/stats", "/admin/tenants (operator)"];
    const string ErrorDocs = "https://github.com/RamMallela/fulfillment-api/blob/main/docs/errors.md#";

    const string ApiIntro = """
        Orders, stock and signed webhooks for warehouses and 3PLs. Start with the [getting-started guide](https://github.com/RamMallela/fulfillment-api/blob/main/docs/getting-started.md).

        **Authentication.** Send a tenant's API key as `Authorization: Bearer fk_...` on every `/v1` request. The operator issues keys through `/admin`, which takes the admin key instead.

        **Retries.** Send an `Idempotency-Key` header when placing an order. Retrying with the same key returns the original order, never a second one. On `429` or `503`, wait for `Retry-After` and retry with the same key.

        **Errors** are [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem documents whose `type` links to an explanation in [errors.md](https://github.com/RamMallela/fulfillment-api/blob/main/docs/errors.md).
        """;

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

        // Who may call the API. With API keys (the default) the operator's admin key is required, so a
        // deployment can't go live wide open by mistake.
        var auth = config.GetSection("Auth").Get<AuthOptions>() ?? new();
        if (!auth.Open && !string.Equals(auth.Mode, "ApiKeys", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Fulfillment:Auth:Mode is '{auth.Mode}'. Use ApiKeys, or Open for a demo.");
        if (!auth.Open && (auth.AdminKey is null || auth.AdminKey.Length < 32))
            throw new InvalidOperationException("Set Fulfillment__Auth__AdminKey to a random secret of at least 32 characters (it creates tenants and their API keys), or Fulfillment__Auth__Mode=Open for a single-tenant demo with no keys.");
        services.AddSingleton(auth);
        // Demo data: on by default in open mode, off for real tenants, who start with an empty catalog.
        var seed = config.GetValue("SeedCatalog", auth.Open);

        // Where data lives: PostgreSQL with a connection string, otherwise memory (demos and tests).
#if NUGET
        if (builder.Configuration.GetConnectionString("Fulfillment") is { Length: > 0 } connection)
        {
            var storeOptions = new Fulfillment.Postgres.PostgresStoreOptions { SeedCatalog = seed };
            if (auth.Open) services.TryAddSingleton<IFulfillmentStore>(_ => new Fulfillment.Postgres.PostgresStore(connection, storeOptions));
            else services.TryAddSingleton<ITenantDirectory>(sp => new Fulfillment.Postgres.PostgresTenantDirectory(connection, sp.GetRequiredService<TimeProvider>(), storeOptions));
        }
#endif
        if (auth.Open)
        {
            services.TryAddSingleton<IFulfillmentStore>(_ => seed ? Catalog.Seeded() : new InMemoryStore());
            services.TryAddSingleton<ITenantDirectory>(sp => new SingleTenantDirectory(sp.GetRequiredService<IFulfillmentStore>(), sp.GetRequiredService<TimeProvider>()));
        }
        else services.TryAddSingleton<ITenantDirectory>(sp => new InMemoryTenantDirectory(sp.GetRequiredService<TimeProvider>(), seed ? () => Catalog.Seeded() : null));

        // Each request works on its tenant's store, which TenantAuth looks up from the key.
        services.AddScoped<TenantContext>();
        services.AddHttpContextAccessor();
        services.TryAddScoped(sp => new FulfillmentService(
            sp.GetRequiredService<TenantContext>().Store ?? throw new InvalidOperationException("No tenant for this request."), sp.GetRequiredService<TimeProvider>())
        {
            Actor = sp.GetService<IHttpContextAccessor>()?.HttpContext is { } http ? ClientOf(http) : null,
        });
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
                RateLimitPartition.GetTokenBucketLimiter((ctx.Items[typeof(Tenant)] is Tenant t ? t.Id + "/" : "") + ClientOf(ctx), _ => new TokenBucketRateLimiterOptions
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
        services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info.Title = "Fulfillment API";
            doc.Info.Version = (System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(FulfillmentApp).Assembly)?.InformationalVersion ?? "0").Split('+')[0];
            doc.Info.Description = ApiIntro;
            return Task.CompletedTask;
        }));
#endif

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseCors();
        app.UseTenantAuth(auth);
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
            storage = app.Services.GetRequiredService<ITenantDirectory>().Storage,
            auth = auth.Open ? "open (demo: no keys, one tenant)" : "API keys",
            endpoints = Endpoints,
        })).ExcludeFromDescription();

        var v1 = app.MapGroup("/v1");
        MapOrders(v1.MapGroup("/orders").WithTags("Orders"));
        MapInventory(v1.MapGroup("/inventory").WithTags("Inventory"));
        MapWebhooks(v1);
        if (!auth.Open) app.MapAdmin(Problem);
        return app;
    }

    /* ---------- Orders ---------- */

    static void MapOrders(RouteGroupBuilder g)
    {
        g.MapPost("/", async Task<IResult> (HttpContext http, [FromBody] PlaceOrderBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var key = http.Request.Headers[IdempotencyHeader].ToString();
            var r = await svc.PlaceOrder(ClientOf(http), key, new OrderRequest(body.Lines ?? [], body.Reference, body.ShipTo), ct);
            if (!r.Ok) return Problem(r.Error!);
            var (order, replayed, _) = r.Value!;
            if (replayed) http.Response.Headers["Idempotent-Replayed"] = "true";
            http.Response.Headers.ETag = ETag(order);
            return TypedResults.Created($"/v1/orders/{order.Id}", order);
        })
        .WithSummary("Place an order")
        .WithDescription("Reserves stock for every line, or backorders the whole order if any line is short. Send an Idempotency-Key header: retrying with the same key returns the original response instead of creating a second order. Optionally send your own reference for the order (a Shopify order number, say) and a shipTo address.");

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

        g.MapPost("/{id}/{action}", async Task<IResult> (string id, string action, HttpContext http, [FromBody] ShipmentDetails? shipment, FulfillmentService svc, CancellationToken ct) =>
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
            var r = await svc.Act(id, act, expected, shipment, ct);
            if (!r.Ok) return Problem(r.Error!);
            http.Response.Headers.ETag = ETag(r.Value!);
            return TypedResults.Ok(r.Value);
        })
        .WithSummary("Pick, pack, ship or cancel an order")
        .WithDescription("Moves the order one step. Invalid moves (shipping before packing, anything after shipping) are refused with 409 and an explanation. With If-Match, a stale version is refused with 412. Ship can take a JSON body with the carrier, trackingNumber, service, trackingUrl and packages (weights in grams, sizes in millimetres); it's stored on the order and sent in the webhook.");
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

        g.MapGet("/{sku}/movements", async (string sku, int? limit, FulfillmentService svc, CancellationToken ct) =>
            TypedResults.Ok(await svc.Store.ListMovements(sku, Math.Clamp(limit ?? 100, 1, 1000), ct)))
        .WithSummary("A SKU's stock history, newest first")
        .WithDescription("Every change to on-hand and reserved stock: allocations, releases, shipments, restocks and adjustments, each with the order or reason, the client that made it, and the stock after it. Entries are written in the same transaction as the change and never edited.");

        g.MapPut("/{sku}", async Task<IResult> (string sku, [FromBody] ProductBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var r = await svc.UpsertProduct(sku, body.Name ?? "", ct);
            if (!r.Ok) return Problem(r.Error!);
            var (item, created) = r.Value;
            return created ? TypedResults.Created($"/v1/inventory/{item.Sku}", item) : TypedResults.Ok(item);
        })
        .WithSummary("Add a SKU, or rename one")
        .WithDescription("Creates the SKU with no stock (201), or renames it (200). SKUs are stored in upper case. Stock arrives through restock.");

        g.MapPost("/{sku}/adjust", async Task<IResult> (string sku, [FromBody] AdjustBody body, FulfillmentService svc, CancellationToken ct) =>
        {
            var r = await svc.Adjust(sku, body.Delta, body.Reason ?? "", ct);
            return r.Ok ? TypedResults.Ok(r.Value) : Problem(r.Error!);
        })
        .WithSummary("Correct on-hand stock")
        .WithDescription("For cycle counts, damage and loss: delta is the change in units, up or down, and a reason is required. Units promised to orders can't be taken away (409). Found units go to waiting backorders.");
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

    /// <summary>
    /// Which client a request belongs to, for idempotency keys, rate limits and the stock history: its
    /// X-Client-Id header, or else the visible prefix of its API key, or else (open mode) its IP address.
    /// </summary>
    public static string ClientOf(HttpContext ctx)
    {
        var id = ctx.Request.Headers[ClientHeader].ToString();
        if (id.Length is > 0 and <= 64) return id;
        if (ctx.Items[TenantAuth.KeyPrefixItem] is string prefix) return prefix;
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
