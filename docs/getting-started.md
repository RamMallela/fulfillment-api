# Getting started

This guide takes you from nothing to a running Fulfillment API with one brand onboarded, stock received, an order placed and shipped, and webhooks arriving at your system. It takes about 15 minutes. Every command here is also run by CI on every push, so the steps are known to work.

Who does what:

- **The operator** runs the API, usually the warehouse or 3PL. The operator holds the **admin key** and uses it to create tenants and issue their API keys.
- **A tenant** is one business whose stock and orders are kept apart from everyone else's, such as one brand the 3PL fulfills for. Each tenant's data lives in its own PostgreSQL schema. A tenant's systems (its shop, its ERP) call the API with **that tenant's key**.

## 1. Run it

You need Docker. Get the project's `docker-compose.yml` and `.env.example` (clone the repository, or download the two files), then:

```bash
cp .env.example .env
```

Open `.env` and set `FULFILLMENT_ADMIN_KEY` to a long random secret (the file shows how to generate one), and change `POSTGRES_PASSWORD`. Then:

```bash
docker compose up -d
curl http://localhost:8080/health/ready      # Healthy
```

If it fails with "port is already allocated" or "address already in use" for 5432, another PostgreSQL is running on this machine. Set `POSTGRES_PORT=5433` in `.env` and run `docker compose up -d` again.

The API creates its tables on first start. In production, put it behind a reverse proxy that terminates HTTPS (Caddy, nginx, or your load balancer): API keys must never travel over plain HTTP.

The examples below use these shell variables:

```bash
API=http://localhost:8080
ADMIN="Authorization: Bearer <your FULFILLMENT_ADMIN_KEY>"
JSON="Content-Type: application/json"
```

## 2. Onboard a tenant

Create the tenant. The id is permanent and appears in URLs: lowercase letters, digits and dashes.

```bash
curl -X POST $API/admin/tenants -H "$ADMIN" -H "$JSON" \
  -d '{"id": "acme-outdoor", "name": "Acme Outdoor"}'
```

Issue a key for each system that will call the API, named after that system, so one can be revoked without breaking the others:

```bash
curl -X POST $API/admin/tenants/acme-outdoor/keys -H "$ADMIN" -H "$JSON" \
  -d '{"name": "shopify-sync"}'
```

The response's `secret` (starting `fk_`) is shown only once. Give it to the tenant through a secret manager, never by email or chat. The API stores only a hash of it. If a key leaks, revoke it at once:

```bash
curl $API/admin/tenants/acme-outdoor/keys -H "$ADMIN"                    # find its id
curl -X DELETE $API/admin/tenants/acme-outdoor/keys/<key id> -H "$ADMIN"
```

## 3. Set up products and stock (as the tenant)

From here on, requests use the tenant's key:

```bash
KEY="Authorization: Bearer fk_..."
```

Add each SKU. The same call renames an existing one:

```bash
curl -X PUT $API/v1/inventory/TENT-2P -H "$KEY" -H "$JSON" -d '{"name": "Two-person tent"}'
```

Receive stock when it arrives at the dock. Waiting backorders for the SKU are filled first, oldest first:

```bash
curl -X POST $API/v1/inventory/TENT-2P/restock -H "$KEY" -H "$JSON" -d '{"quantity": 40}'
```

Correct counts after a cycle count, damage or loss. A reason is required. Units already promised to orders can't be removed:

```bash
curl -X POST $API/v1/inventory/TENT-2P/adjust -H "$KEY" -H "$JSON" -d '{"delta": -2, "reason": "two damaged in receiving"}'
```

## 4. Get told about every change

Subscribe the endpoint in your system that should receive order events:

```bash
curl -X POST $API/v1/webhooks -H "$KEY" -H "$JSON" -d '{"url": "https://your-system.example.com/fulfillment-events"}'
```

Keep the returned `secret` (starting `whsec_`). Every event is posted as JSON with a `Fulfillment-Signature: t=<unix time>,v1=<hex>` header, where `v1` is HMAC-SHA256 over `"<t>.<raw body>"` with that secret. Check it before trusting the body, and reject timestamps more than a few minutes old.

C#:

```csharp
static bool Valid(string header, string body, string secret)
{
    var parts = header.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
    if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - long.Parse(parts["t"])) > 300) return false;
    var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{parts["t"]}.{body}"));
    return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(parts["v1"]), mac);
}
```

Node.js:

```js
const crypto = require("crypto");
function valid(header, rawBody, secret) {
  const { t, v1 } = Object.fromEntries(header.split(",").map(p => p.split("=")));
  if (Math.abs(Date.now() / 1000 - Number(t)) > 300) return false;
  const mac = crypto.createHmac("sha256", secret).update(`${t}.${rawBody}`).digest();
  return crypto.timingSafeEqual(Buffer.from(v1, "hex"), mac);
}
```

Python:

```python
import hashlib, hmac, time
def valid(header: str, raw_body: bytes, secret: str) -> bool:
    parts = dict(p.split("=", 1) for p in header.split(","))
    if abs(time.time() - int(parts["t"])) > 300:
        return False
    mac = hmac.new(secret.encode(), f"{parts['t']}.".encode() + raw_body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(mac, parts["v1"])
```

Delivery is at least once: if your endpoint is down, the event is retried with growing gaps (1 s, 2 s, 4 s and so on) for up to 8 attempts, then marked dead and listed at `GET /v1/deliveries`. Use the event `id` to ignore a duplicate. Answer with any 2xx quickly and do slow work afterwards.

## 5. Place and fulfill an order

```bash
curl -X POST $API/v1/orders -H "$KEY" -H "$JSON" -H "Idempotency-Key: shopify-1042" \
  -d '{
        "lines": [{"sku": "TENT-2P", "quantity": 2}],
        "reference": "#1042",
        "shipTo": {"name": "Priya Rao", "line1": "1 Market St", "city": "Tempe",
                   "region": "AZ", "postalCode": "85281", "country": "US"}
      }'
```

- **Always send an `Idempotency-Key`**, ideally your own order id. If the request times out, send exactly the same request with the same key: you get the original order back, never a second one. Reusing a key for a different order is refused with 422.
- **`reference`** is your id for the order, kept so either side can find it by the other's id.
- The order comes back `allocated` (stock reserved) or `backordered` (it waits, and is allocated automatically when stock arrives).

The warehouse then moves it along. Each step is one call:

```bash
curl -X POST $API/v1/orders/ORD-10001/pick -H "$KEY"
curl -X POST $API/v1/orders/ORD-10001/pack -H "$KEY"
curl -X POST $API/v1/orders/ORD-10001/ship -H "$KEY" -H "$JSON" \
  -d '{"carrier": "UPS", "service": "Ground", "trackingNumber": "1Z999AA10123456784",
       "trackingUrl": "https://www.ups.com/track?tracknum=1Z999AA10123456784",
       "packages": [{"weightGrams": 1200, "lengthMm": 300, "widthMm": 200, "heightMm": 150}]}'
```

The shipment details are optional, and are stored on the order as `shipment`. The `order.shipped` webhook carries the whole order, tracking number included, so the brand's shop can email the customer straight away.

`cancel` works until the order ships, and releases its stock. Moves that make no sense, like shipping before packing, are refused with 409 and an explanation. To make sure nobody else changed the order since you looked at it, send the `ETag` from `GET /v1/orders/{id}` as `If-Match`: a stale copy is refused with 412.

## 6. Answer "where did those units go?"

Every change to a SKU's stock is recorded the moment it happens, in the same database transaction: allocations to orders, releases from cancelled orders, shipments, restocks and adjustments. Each entry has the order or reason, the client that made it, and the stock afterwards.

```bash
curl "$API/v1/inventory/TENT-2P/movements?limit=20" -H "$KEY"
```

Entries are never edited or deleted, so this is the record to check when counts are disputed.

## 7. When something goes wrong

Every error is a JSON problem document with a `type` that links to [errors.md](errors.md), a plain-language `detail`, and a `traceId` to find the request in the logs. Two to handle in every client:

- **429** (too many requests) and **503** (too much contention on the same stock): wait for the `Retry-After` header, then retry with the same `Idempotency-Key`.
- **401**: the key is missing, wrong or revoked.

## Going to production

- **HTTPS only**, through a reverse proxy or load balancer.
- **Keep the admin key out of reach.** It's only needed for onboarding, so keep it in a secret manager, not in scripts. Anyone with it can create keys for any tenant.
- **Back up PostgreSQL**, for example a nightly `pg_dump` kept off the server, and test restoring it. Each tenant is a schema, so one tenant can be dumped or restored on its own (`pg_dump --schema=t_acme_outdoor`).
- **Run two or more API instances** behind the load balancer for zero-downtime updates. They share the database safely: webhook deliveries are claimed so no two instances send the same one at once.
- **Pin the image version** (`ghcr.io/rammallela/fulfillment-api:0.5.0`, not `latest`) and read [CHANGELOG.md](../CHANGELOG.md) before upgrading. Schema changes are applied automatically at startup as numbered migrations.
- **Watch `/health/ready`** from your monitoring. It fails if the database stops answering or the webhook dispatcher stalls.

Every setting is listed in [configuration.md](configuration.md). The full API reference is at [rammallela.github.io/fulfillment-api/api](https://rammallela.github.io/fulfillment-api/api/).
