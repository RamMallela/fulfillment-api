using Fulfillment.Core;
using Microsoft.AspNetCore.Mvc;

namespace Fulfillment.Api;

public sealed class AuthOptions
{
    /// <summary>
    /// "ApiKeys" (the default): every /v1 request needs a tenant's key, and /admin needs the admin key.
    /// "Open": one tenant, no keys, for demos and local development only.
    /// </summary>
    public string Mode { get; set; } = "ApiKeys";

    /// <summary>The operator's key for /admin: creating tenants and issuing their keys. At least 32 characters.</summary>
    public string? AdminKey { get; set; }

    public bool Open => string.Equals(Mode, "Open", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The tenant this request acts for, set by <see cref="TenantAuth"/> before any endpoint runs.</summary>
public sealed class TenantContext
{
    public Tenant? Tenant { get; set; }
    public IFulfillmentStore? Store { get; set; }
}

public sealed record CreateTenantBody(string Id, string Name);
public sealed record CreateKeyBody(string Name);

/// <summary>
/// Works out which tenant a request belongs to. /v1 requests carry a tenant's key as
/// <c>Authorization: Bearer fk_...</c> (or an <c>X-Api-Key</c> header); /admin requests carry the admin key.
/// Anything else (the front page, health checks, the OpenAPI document) is public.
/// </summary>
public static class TenantAuth
{
    public const string ApiKeyHeader = "X-Api-Key";
    public const string KeyPrefixItem = "fulfillment.key-prefix";
    const string ErrorDocs = "https://github.com/RamMallela/fulfillment-api/blob/main/docs/errors.md#";

    public static IApplicationBuilder UseTenantAuth(this IApplicationBuilder app, AuthOptions auth) => app.Use(async (http, next) =>
    {
        var path = http.Request.Path;
        if (HttpMethods.IsOptions(http.Request.Method)) { await next(http); return; }

        if (path.StartsWithSegments("/admin"))
        {
            if (auth.Open) { await Deny(http, 404, "not-found", "Not found", "Open mode has a single tenant and no admin API."); return; }
            if (KeyFrom(http) is not { } given || !Tenancy.SameSecret(given, auth.AdminKey!))
            {
                await Deny(http, 401, "unauthorized", "Admin key required", "Send the admin key as 'Authorization: Bearer <key>'. It's the Fulfillment__Auth__AdminKey the API was started with.");
                return;
            }
            await next(http);
            return;
        }

        if (path.StartsWithSegments("/v1"))
        {
            var directory = http.RequestServices.GetRequiredService<ITenantDirectory>();
            Tenant? tenant;
            if (auth.Open) tenant = ((SingleTenantDirectory)directory).Only;
            else if (KeyFrom(http) is not { } key)
            {
                await Deny(http, 401, "unauthorized", "API key required", "Send your API key as 'Authorization: Bearer fk_...'. Keys are issued per tenant by the operator through /admin.");
                return;
            }
            else if ((tenant = await directory.Authenticate(key, http.RequestAborted)) is null)
            {
                await Deny(http, 401, "unauthorized", "API key not recognized", "This key doesn't exist or has been revoked. Ask your operator for a new one.");
                return;
            }
            if (!auth.Open) http.Items[KeyPrefixItem] = Tenancy.PrefixOf(KeyFrom(http)!);
            var ctx = http.RequestServices.GetRequiredService<TenantContext>();
            ctx.Tenant = tenant;
            ctx.Store = directory.StoreFor(tenant!.Id);
            http.Items[typeof(Tenant)] = tenant;
        }
        await next(http);
    });

    static string? KeyFrom(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return header[7..].Trim() is { Length: > 0 } k ? k : null;
        return http.Request.Headers[ApiKeyHeader].ToString() is { Length: > 0 } x ? x.Trim() : null;
    }

    static Task Deny(HttpContext http, int status, string slug, string title, string detail)
    {
        if (status == 401) http.Response.Headers.WWWAuthenticate = "Bearer";
        return Results.Problem(title: title, detail: detail, statusCode: status, type: ErrorDocs + slug).ExecuteAsync(http);
    }

    /// <summary>The operator's API for tenants and keys.</summary>
    public static void MapAdmin(this IEndpointRouteBuilder app, Func<Error, IResult> problem)
    {
        var g = app.MapGroup("/admin").WithTags("Admin");

        g.MapPost("/tenants", async Task<IResult> ([FromBody] CreateTenantBody body, ITenantDirectory dir, CancellationToken ct) =>
        {
            var r = await dir.CreateTenant(body.Id ?? "", body.Name ?? "", ct);
            return r.Ok ? TypedResults.Created($"/admin/tenants/{r.Value!.Id}", r.Value) : problem(r.Error!);
        })
        .WithSummary("Create a tenant")
        .WithDescription("A tenant is one business whose stock and orders are kept apart from everyone else's, such as one brand a 3PL fulfills for. Its tables are created straight away. Admin key required.");

        g.MapGet("/tenants", async (ITenantDirectory dir, CancellationToken ct) => TypedResults.Ok(await dir.ListTenants(ct)))
            .WithSummary("List tenants");

        g.MapGet("/tenants/{id}", async Task<IResult> (string id, ITenantDirectory dir, CancellationToken ct) =>
            await dir.GetTenant(id, ct) is { } t ? TypedResults.Ok(t) : problem(new Error(ErrorKind.NotFound, $"There's no tenant '{id}'.")))
            .WithSummary("Get a tenant");

        g.MapPost("/tenants/{id}/keys", async Task<IResult> (string id, [FromBody] CreateKeyBody body, ITenantDirectory dir, CancellationToken ct) =>
        {
            var r = await dir.CreateKey(id, body.Name ?? "", ct);
            return r.Ok ? TypedResults.Created($"/admin/tenants/{id}/keys/{r.Value!.Key.Id}", r.Value) : problem(r.Error!);
        })
        .WithSummary("Issue an API key for a tenant")
        .WithDescription("Returns the key in 'secret'. It's shown only in this response: store it in the client's secret manager. Name each key after what uses it, so one integration's key can be revoked without breaking the others.");

        g.MapGet("/tenants/{id}/keys", async (string id, ITenantDirectory dir, CancellationToken ct) => TypedResults.Ok(await dir.ListKeys(id, ct)))
            .WithSummary("List a tenant's keys (prefixes only, never the secrets)");

        g.MapDelete("/tenants/{id}/keys/{keyId}", async Task<IResult> (string id, string keyId, ITenantDirectory dir, CancellationToken ct) =>
            await dir.RevokeKey(id, keyId, ct) ? TypedResults.NoContent() : problem(new Error(ErrorKind.NotFound, $"Tenant '{id}' has no key '{keyId}'.")))
            .WithSummary("Revoke a key")
            .WithDescription("The key stops working at once on the instance that handled this, and on every instance within 30 seconds.");
    }
}
