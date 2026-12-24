-- Control migration 1: tenants and their API keys, in the fulfillment schema shared by all tenants.
CREATE TABLE IF NOT EXISTS tenants (
    id          text        PRIMARY KEY,
    name        text        NOT NULL,
    created_at  timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS api_keys (
    id          text        PRIMARY KEY,
    tenant_id   text        NOT NULL REFERENCES tenants (id),
    name        text        NOT NULL,
    prefix      text        NOT NULL,
    -- SHA-256 of the key. The key itself is shown once when created and never stored.
    hash        text        NOT NULL UNIQUE,
    created_at  timestamptz NOT NULL,
    revoked_at  timestamptz
);
CREATE INDEX IF NOT EXISTS api_keys_by_tenant ON api_keys (tenant_id);
