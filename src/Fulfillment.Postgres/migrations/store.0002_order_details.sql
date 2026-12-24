-- Migration 2: the client order reference (a Shopify order number, say) and where the order ships.
ALTER TABLE orders ADD COLUMN IF NOT EXISTS reference text;
ALTER TABLE orders ADD COLUMN IF NOT EXISTS ship_to jsonb;
CREATE INDEX IF NOT EXISTS orders_by_reference ON orders (reference) WHERE reference IS NOT NULL;
