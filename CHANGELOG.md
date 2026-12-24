# Changelog

Versions follow [semantic versioning](https://semver.org). Until 1.0, a minor version (0.x.0) may change behavior; anything that does is marked **Breaking** with what to do.

## 0.4.1

- Publishing the image uses the standard Docker actions.

## 0.4.0

Ready for a pilot: tenants, API keys and the operations around them.

- **Breaking: API keys are required by default.** Start the API with `Fulfillment__Auth__AdminKey` set, create tenants and their keys through `/admin`, and send a tenant's key as `Authorization: Bearer fk_...`. To run the old way, with no keys and one shared store, set `Fulfillment__Auth__Mode=Open` (demos only).
- **Tenants.** Each tenant (for a 3PL, each brand it fulfills for) gets its own PostgreSQL schema, keys and webhooks. The admin API creates tenants, issues and lists keys, and revokes them.
- **Products.** `PUT /v1/inventory/{sku}` adds a SKU or renames it. New tenants start with an empty catalog.
- **Stock corrections.** `POST /v1/inventory/{sku}/adjust` changes on-hand stock with a required reason, and can't take away units promised to orders.
- **Order details.** Orders take an optional `reference` (your own id for the order) and a `shipTo` address. Both count toward the idempotency check.
- **Versioned migrations.** Schema changes are numbered SQL files applied once each, in order, at startup, and recorded in `schema_migrations`.
- **Published image.** `ghcr.io/rammallela/fulfillment-api`, tagged `latest` and with each version. The image has a Docker health check.
- **Docs.** A getting-started guide, a configuration reference, a security policy, and an API reference page.

## 0.3.x

- Orders stored in PostgreSQL, with version-checked transactions, a `CHECK` constraint against overselling, and `FOR UPDATE SKIP LOCKED` so several instances can share the webhook outbox.
- One set of store tests run against memory and PostgreSQL. A load test runs in CI.
- Retry backoff with full jitter, after the load test found retries piling up on a hot SKU.

## 0.2.x

- The control room: a live page that runs the engine in the browser (WebAssembly) and lets you break each guarantee.

## 0.1.x

- The order engine and HTTP API: optimistic concurrency, idempotency keys, a transactional outbox with signed webhooks, ETags, problem details, rate limiting and health checks.
