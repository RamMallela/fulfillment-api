-- Migration 1: the tables for one tenant. Applied in that tenant schema by PostgresStore.
-- Every statement is safe to run again, so databases created before migrations existed upgrade cleanly.
-- Concurrency is handled by version columns checked in UPDATE ... WHERE version = expected, so
-- transactions run at the default READ COMMITTED level and never hold locks across a request.

CREATE TABLE IF NOT EXISTS inventory (
    sku       text    PRIMARY KEY,
    name      text    NOT NULL,
    on_hand   integer NOT NULL CHECK (on_hand >= 0),
    -- The database refuses to promise more stock than it has, whatever the application does.
    reserved  integer NOT NULL CHECK (reserved >= 0 AND reserved <= on_hand),
    version   bigint  NOT NULL
);

CREATE SEQUENCE IF NOT EXISTS order_number START 10001;

CREATE TABLE IF NOT EXISTS orders (
    id          text        PRIMARY KEY,
    client_id   text        NOT NULL,
    status      text        NOT NULL,
    version     bigint      NOT NULL,
    created_at  timestamptz NOT NULL,
    lines       jsonb       NOT NULL,   -- [{"sku": "MUG-CER-12", "quantity": 2}, ...]
    history     jsonb       NOT NULL    -- [{"status": "Allocated", "at": "...", "note": null}, ...]
);
CREATE INDEX IF NOT EXISTS orders_by_status ON orders (status, created_at DESC, id DESC);
-- Restocking looks for backordered orders containing a SKU, and this keeps that lookup off a full scan.
CREATE INDEX IF NOT EXISTS orders_backordered_lines ON orders USING gin (lines jsonb_path_ops)
    WHERE status = 'Backordered';

CREATE TABLE IF NOT EXISTS idempotency (
    client_id     text        NOT NULL,
    key           text        NOT NULL,
    request_hash  text        NOT NULL,
    response      jsonb       NOT NULL,
    created_at    timestamptz NOT NULL,
    PRIMARY KEY (client_id, key)
);

CREATE TABLE IF NOT EXISTS subscriptions (
    id          text        PRIMARY KEY,
    url         text        NOT NULL,
    secret      text        NOT NULL,
    created_at  timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS events (
    seq            bigserial   PRIMARY KEY,
    id             text        NOT NULL UNIQUE,
    type           text        NOT NULL,
    order_id       text        NOT NULL REFERENCES orders (id),
    status         text        NOT NULL,
    order_version  bigint      NOT NULL,
    at             timestamptz NOT NULL
);

-- The outbox: one row per event per subscriber, written in the same transaction as the change.
CREATE TABLE IF NOT EXISTS deliveries (
    id               text        PRIMARY KEY,
    event_id         text        NOT NULL REFERENCES events (id),
    subscription_id  text        NOT NULL,
    state            text        NOT NULL,
    attempts         integer     NOT NULL,
    next_attempt_at  timestamptz NOT NULL,
    delivered_at     timestamptz,
    last_error       text,
    -- Set while a dispatcher is sending this row, so another instance skips it until the claim expires.
    claimed_until    timestamptz
);
CREATE INDEX IF NOT EXISTS deliveries_due ON deliveries (next_attempt_at, id) WHERE state = 'Pending';
