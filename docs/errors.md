# Errors

Every error is an [RFC 9457](https://www.rfc-editor.org/rfc/rfc9457) problem details document (`application/problem+json`) with a `type` that links to a section here, a human `detail`, and a `traceId` to find the request in the logs.

## validation

**400.** The request is malformed: a missing `Idempotency-Key`, no lines, a quantity outside 1 to 1,000, or an unknown SKU. The `errors` object names each field and what's wrong with it.

## not-found

**404.** The order or SKU doesn't exist, or the action isn't one of `pick`, `pack`, `ship`, `cancel`.

## invalid-transition

**409.** The order can't make that move from where it is, for example shipping an order that hasn't been packed, or anything after it has shipped or been cancelled. The `detail` says what is possible instead.

## stale-version

**412.** You sent `If-Match` with an ETag, and the order has changed since. Read the order again and decide on the fresh version.

## idempotency-key-reused

**422.** You used an `Idempotency-Key` that was already used for a *different* order. A retry must send the same body; a new order needs a new key.

## contention

**503**, with `Retry-After`. The change kept losing races with other requests for the same stock and gave up after several fresh attempts. Retry with the same `Idempotency-Key`; it can't create a duplicate.

## rate-limited

**429**, with `Retry-After`. This client (by `X-Client-Id`, or IP address) has used its burst allowance. Wait the given number of seconds.
