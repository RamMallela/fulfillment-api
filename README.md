# Fulfillment API

An order-fulfillment service for warehouses and 3PLs, in ASP.NET Core on .NET 10 and PostgreSQL. It takes orders, reserves stock, moves each order through picking, packing and shipping, and tells client systems about every change by signed webhook. A 3PL can run it for many brands at once: each brand is a tenant with its own data and API keys.

**[Getting started](docs/getting-started.md)** · **[API reference](https://rammallela.github.io/fulfillment-api/api/)** · **[Configuration](docs/configuration.md)** · **[Security](SECURITY.md)** · **[Support and pilots](SUPPORT.md)** · **[Changelog](CHANGELOG.md)**

**[Open the control room](https://rammallela.github.io/fulfillment-api/)**, a live page that runs this engine in your browser (compiled to WebAssembly) and lets you break it: send 50 orders at once for 10 lamps, lose a response and retry, crash the process mid-change, take the webhook receiver down. Each experiment has a switch that turns its safeguard off, so you can watch what goes wrong without it.

<a href="https://rammallela.github.io/fulfillment-api/"><img src="assets/control-room.jpg" alt="The control room: 50 simultaneous orders for 10 desk lamps; exactly 10 are allocated, 40 backordered, and 177 commits lost a race and retried" width="100%"></a>

What it's really about is staying correct when things go wrong, which is where real backends usually break:

| Guarantee | How | Proved by |
|---|---|---|
| **No overselling.** 50 orders arriving at once for the last 10 units: exactly 10 get stock, 40 are backordered. | Every change is one atomic commit that checks the versions it read (optimistic concurrency). A request that loses the race starts over from fresh stock. | `Fifty_simultaneous_orders_for_ten_units_allocate_exactly_ten`, in memory and on PostgreSQL, and over HTTP `Fifty_concurrent_http_orders_never_oversell`. The control test turns version checks off and watches the same race oversell. On PostgreSQL a `CHECK` constraint also refuses to reserve more than is on hand. |
| **Retries can't duplicate.** A client whose request timed out can send it again safely. | Clients send an `Idempotency-Key`. The key is stored in the same commit as the order, so the retry gets the original response back, marked `Idempotent-Replayed: true`. Reusing a key for a different order is refused. | `Twenty_simultaneous_retries_of_one_request_create_one_order` and four more |
| **No lost or phantom events.** An order can't end up shipped without a "shipped" webhook, or the other way round. | Transactional outbox: the event and its deliveries are written in the same commit as the change; a background dispatcher sends them, retrying with exponential backoff and jitter. | `Pending_deliveries_survive_a_crash_and_the_next_dispatcher_sends_them`, and end to end, a real receiver that's down for the first two posts still gets every event, each with a valid signature. On PostgreSQL, `Two_dispatchers_never_claim_the_same_delivery`. |
| **No acting on stale data.** Two people looking at the same order can't both act on it. | Responses carry an `ETag` with the order's version; send it as `If-Match` and a stale action gets `412`. | `If_match_protects_against_acting_on_a_stale_read...` |
| **Clear refusals.** Shipping before packing, cancelling after shipping. | The lifecycle is a table, and every refusal explains what's possible instead, as RFC 9457 problem details. | `Nothing_moves_out_of_a_final_status_and_every_refusal_is_explained` |

87 tests run on every push in GitHub Actions, the database ones against a real PostgreSQL 16. CI also runs a [load test](#load-test) against the API on PostgreSQL, smoke-tests the container and the `docker compose` stack by following the getting-started guide, and publishes the image.

## Run it

For a real deployment, with PostgreSQL, tenants and API keys, follow **[getting started](docs/getting-started.md)**. In short:

```bash
cp .env.example .env        # set FULFILLMENT_ADMIN_KEY and the database password
docker compose up -d        # API on http://localhost:8080, image ghcr.io/rammallela/fulfillment-api
```

Then create a tenant and a key with the admin API, add products, receive stock and place orders.

To just try it, run a single-tenant demo with no keys and a small sample catalog (data is kept in memory):

```bash
docker run -p 8080:8080 -e Fulfillment__Auth__Mode=Open ghcr.io/rammallela/fulfillment-api
```

Or, with the [.NET 10 SDK](https://dotnet.microsoft.com/download): `Fulfillment__Auth__Mode=Open dotnet run --project src/Fulfillment.Api`. Then place an order. The desk lamp has only 10 units.

```bash
curl -i -X POST localhost:8080/v1/orders \
  -H 'Content-Type: application/json' -H 'Idempotency-Key: 7f3c2a90' \
  -d '{"lines":[{"sku":"LAMP-DESK-LED","quantity":2}]}'
```

Send the same request again and you get the same order back, with `Idempotent-Replayed: true`. Try `POST /v1/orders/{id}/ship` before packing and you get a `409` that says why. The OpenAPI document is at `/openapi/v1.json`.

## API

| Method | Path | What it does |
|---|---|---|
| `POST` | `/v1/orders` | Place an order. Requires `Idempotency-Key`. Allocates every line, or backorders the whole order. |
| `GET` | `/v1/orders`, `/v1/orders/{id}` | List (filter with `?status=`) or read one, with an `ETag`. |
| `POST` | `/v1/orders/{id}/pick`, `pack`, `ship`, `cancel` | Move the order one step. Optional `If-Match`. Ship can record the carrier, tracking number and packages. Cancelling releases stock to the oldest waiting backorders. |
| `GET` | `/v1/inventory`, `/v1/inventory/{sku}` | On hand, reserved and available. |
| `PUT` | `/v1/inventory/{sku}` | Add a SKU, or rename one. |
| `GET` | `/v1/inventory/{sku}/movements` | The SKU's stock history: every allocation, release, shipment, restock and adjustment, with who made it and the stock after it. |
| `POST` | `/v1/inventory/{sku}/restock` | Receive stock and allocate waiting backorders, oldest first. |
| `POST` | `/v1/inventory/{sku}/adjust` | Correct on-hand stock after a count, damage or loss, with a reason. Can't take away units promised to orders. |
| `POST` | `/v1/webhooks` | Subscribe a URL to order events, signed with HMAC-SHA256. |
| `GET` | `/v1/events`, `/v1/deliveries` | The event log, and each delivery's attempts and last error. |
| `GET` | `/v1/stats` | Orders by status, races retried, retries replayed, webhook outcomes. |
| `GET` | `/health/live`, `/health/ready` | Liveness, and readiness (fails if the database stops answering or the outbox dispatcher stalls). |
| `POST`, `GET` | `/admin/tenants`, `/admin/tenants/{id}/keys` | The operator's API, with the admin key: create tenants, issue keys (shown once), list them, and revoke them with `DELETE`. |

Every `/v1` request carries a tenant's key as `Authorization: Bearer fk_...`. Orders take an optional `reference` (your own id for the order) and a `shipTo` address.

The lifecycle:

```
received ──> allocated ──> picking ──> packed ──> shipped
    │            │            │           │
    └──> backordered          └───────────┴──> cancelled
           (allocated when stock arrives)
```

Every error is a problem details document; [docs/errors.md](docs/errors.md) explains each type. Each client (`X-Client-Id`, or its IP address) has a token-bucket rate limit, and gets `429` with `Retry-After` when it runs out.

Webhook bodies are signed like Stripe's: `Fulfillment-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256 of "t.body">`. Receivers should check it with a tolerance on `t`, and use the event id (`Fulfillment-Event-Id`) to ignore duplicates, because delivery is at least once.

## How it's built

```
src/Fulfillment.Core    the engine: lifecycle rules, reservation, idempotency, outbox, dispatcher.
                        Plain .NET, no packages, so it can run anywhere, including in a browser.
src/Fulfillment.Api     ASP.NET Core minimal APIs over the engine: problem details, ETags,
                        rate limiting, health checks, a background dispatcher, OpenAPI
src/Fulfillment.Lab     the experiments behind the control room: the same engine with each safeguard
                        switchable, a simulated clock, and a webhook receiver you can break
src/Fulfillment.Browser the control room page, with the engine and lab compiled to WebAssembly
                        (published to GitHub Pages by .github/workflows/pages.yml)
tools/Fulfillment.DevHost  serves the page and the lab over HTTP, for working on the page
                        without a WebAssembly build: open http://127.0.0.1:5090/?engine=http
src/Fulfillment.Postgres  the store and tenant directory on PostgreSQL: Npgsql, plain SQL, numbered migrations
tools/Fulfillment.LoadTest  drives a running API over HTTP and checks the guarantees under load
tests/                  xUnit: unit tests on the engine, one set of store tests run against both
                        stores, and end-to-end tests that start the real API and call it over HTTP
```

Some choices, and why:

- **Optimistic concurrency, not locks.** Commits check versions instead of holding locks across a request. Most requests don't collide, so they never wait; the ones that do retry. It works the same way in memory and in the database, where each write is `UPDATE ... WHERE version = @expected` and a write that touches no row rolls the whole transaction back.
- **Backoff found by the load test.** The first PostgreSQL load test had 11 of 200 buyers of a hot SKU fail: every loser retried at the same moment, so each round let one through and some ran out of attempts. Retries now wait a random time up to an exponentially growing ceiling ("full jitter"), and the same test passes with no errors.
- **Plain SQL through Npgsql, not an ORM.** The store is a handful of statements whose exact shape matters (version checks, `ON CONFLICT DO NOTHING` for idempotency keys, a fixed lock order so commits can't deadlock), so they're written out in [PostgresStore.cs](src/Fulfillment.Postgres/PostgresStore.cs) where they can be read and reviewed.
- **One schema per tenant, one connection pool.** Each tenant's tables live in a PostgreSQL schema of its own, and every connection is pointed at the requesting tenant's schema as it's opened. That makes isolation structural: no query can forget a `WHERE tenant_id = ...`. A tenant can be backed up, restored or deleted on its own, and the shared pool keeps connection counts flat as tenants are added. Tenants and API keys live in a separate `fulfillment` schema, and keys are stored only as SHA-256 hashes.
- **Migrations are numbered SQL files**, applied once each, in order, inside a transaction, and recorded per schema. Upgrading is just starting the new version.
- **Several API instances can share one database.** Each dispatcher claims due webhook deliveries with `FOR UPDATE SKIP LOCKED`, so no delivery is sent twice at once, and a claim expires if its instance dies. Schema setup takes an advisory lock, so instances starting together don't collide.
- **Whole-order allocation.** An order is allocated completely or backordered completely, so a warehouse never starts picking an order it can't finish.
- **The outbox over "send after save".** Sending a webhook right after saving fails silently if the process dies between the two. Writing the delivery in the same commit makes the send retryable forever.
- **The control room runs the real engine.** The page doesn't animate a script: every button calls the C# lab, and the animations replay what came back (how many times each request retried, which delivery attempt got through). The lab has its own tests, so what the page shows is checked on every push too.
- **Telemetry through `System.Diagnostics`.** Spans (`ActivitySource`) and counters (`Meter`) named `Fulfillment`, which OpenTelemetry or `dotnet-counters` can collect, without the engine depending on either.

Both stores sit behind one interface, and one set of tests (`StoreContractTests.cs`) pins down what every store must do: atomic commits, version checks, keys that can't be used twice. Take the version check out of the SQL and the 50-order test fails with all 50 lamps allocated. The `CHECK` constraint doesn't catch that, because each request writes a stale count instead of an impossible one, which is why the version check is the real guarantee.

## Load test

[`tools/Fulfillment.LoadTest`](tools/Fulfillment.LoadTest/Program.cs) runs against the API in every CI run, on PostgreSQL and in memory, and writes its results to the run's summary in the Actions tab. It runs three phases:

1. **Sustained traffic:** 32 clients place orders and read them back as fast as they can for 30 seconds, reporting requests per second and p50, p95 and p99 latency.
2. **Hot SKU:** 200 simultaneous orders for the last 50 lamps. Exactly 50 must be allocated and stock must match.
3. **Retry storm:** 50 simultaneous copies of one request with one `Idempotency-Key`. Exactly one order may be created.

It behaves like a well-written client: when the API answers `503` with `Retry-After` (a request lost the race for a stock row too many times), it waits and retries with the same `Idempotency-Key`, which can't create a duplicate, and the summary counts how often that happened. It fails the build if anything was oversold, duplicated or went negative, or if any request still failed.

From one run on a standard GitHub-hosted runner, with the API and PostgreSQL 16 on the same machine:

| Request (PostgreSQL) | Count in 30 s | Per second | p50 | p95 | p99 |
|---|---:|---:|---:|---:|---:|
| `POST /v1/orders` | 15,214 | 506 | 25.9 ms | 250.4 ms | 519.6 ms |
| `GET /v1/orders/{id}` | 15,213 | 506 | 1.9 ms | 9.4 ms | 15.3 ms |

Hot SKU: 200 simultaneous orders for the last 50 lamps gave exactly 50 allocated and 150 backordered, and the lamp's row showed 50 reserved, 0 available. The retry storm created 1 order. Reads are fast, and orders pay for contention: every order in this test competes for one of 7 stock rows, so their tail latency is mostly losing races and retrying. With a realistic catalog of thousands of SKUs, collisions would be rare. The figures for every run, in memory too, are in its summary in the Actions tab.

To run it yourself, start the stack with the rate limit raised (otherwise you'd be measuring the limiter), then point the tool at it:

```bash
RATE_LIMIT=1000000 docker compose up --build -d
dotnet run --project tools/Fulfillment.LoadTest -- --url http://localhost:8080
```

## How I built it

I worked for a year as a software engineer at a warehouse fulfillment company, on a different, private codebase. This project is written from scratch from public patterns (Stripe's idempotency keys, the transactional outbox, RFC 9457 problem details) and uses none of that company's code or data. I use Claude and ChatGPT as coding assistants, and I review and test what they write.
