-- Migration 3: how each order shipped, and a permanent history of every stock change.
ALTER TABLE orders ADD COLUMN IF NOT EXISTS shipment jsonb;

-- Written in the same transaction as the stock change it describes, never updated or deleted.
CREATE TABLE IF NOT EXISTS stock_movements (
    seq              bigserial   PRIMARY KEY,
    id               text        NOT NULL UNIQUE,
    sku              text        NOT NULL,
    kind             text        NOT NULL,   -- allocate, release, ship, restock, adjust
    on_hand_change   integer     NOT NULL,
    reserved_change  integer     NOT NULL,
    on_hand_after    integer     NOT NULL,
    reserved_after   integer     NOT NULL,
    order_id         text,
    note             text,
    actor            text,
    at               timestamptz NOT NULL
);
CREATE INDEX IF NOT EXISTS stock_movements_by_sku ON stock_movements (sku, seq DESC);
