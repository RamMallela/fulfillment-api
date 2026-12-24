# Configuration

Every setting can be given as an environment variable (shown here) or in `appsettings.json` (replace `__` with nesting: `Fulfillment__Auth__AdminKey` is `{"Fulfillment": {"Auth": {"AdminKey": ...}}}`).

## Required

| Variable | What it is |
|---|---|
| `ConnectionStrings__Fulfillment` | PostgreSQL connection string, for example `Host=db;Username=fulfillment;Password=...;Database=fulfillment`. Without it, everything is kept in memory and lost on restart: fine for trying the API out, never for real data. |
| `Fulfillment__Auth__AdminKey` | The operator's key for `/admin`, at least 32 random characters. The API refuses to start without it unless `Fulfillment__Auth__Mode` is `Open`. |

The database user needs to create schemas and tables in its database (the API creates one schema per tenant, plus `fulfillment` for tenants and keys). Making it the owner of the database is simplest.

## Optional

| Variable | Default | What it does |
|---|---|---|
| `Fulfillment__Auth__Mode` | `ApiKeys` | `Open` turns off authentication and uses a single tenant: for demos and local development only. |
| `Fulfillment__SeedCatalog` | `false` (`true` in open mode) | Adds eight sample SKUs with stock to each new tenant. Leave it off for real tenants. |
| `Fulfillment__RateLimit__PerSecond` | `60` | Requests a second each client may send, refilled continuously. A client is a tenant plus its `X-Client-Id` header (or, without one, its IP address). |
| `Fulfillment__RateLimit__Burst` | `120` | How many requests a client may send at once before the per-second rate applies. |
| `Fulfillment__Dispatcher__IntervalMs` | `500` | How often the webhook dispatcher looks for due deliveries. |
| `Fulfillment__Dispatcher__MaxAttempts` | `8` | Delivery attempts before a webhook is marked dead. |
| `Fulfillment__Dispatcher__BaseDelayMs` | `1000` | The first retry delay. Each later one doubles, with ±20% jitter. |
| `POSTGRES_PORT` (docker compose only) | `5432` | The port PostgreSQL is reachable on from the host machine. The API doesn't use it. Change it if 5432 is taken. |
| `ASPNETCORE_HTTP_PORTS` | `8080` | The port the API listens on inside the container. |
| `Logging__LogLevel__Default` | `Information` | `Warning` for quieter logs. |

## Clients

Clients should send an `X-Client-Id` header naming themselves (for example `shopify-sync`). It's recorded on the orders they place and gives each client its own rate limit within the tenant. Without it, the client's IP address is used, which breaks down behind NAT or a proxy.
