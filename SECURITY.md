# Security

## Reporting a vulnerability

Please don't open a public issue. Report it privately through GitHub: the repository's **Security** tab, then **Report a vulnerability**. You'll get a reply within 3 working days, and a fix or a plan within 14 days for anything serious. Reporters are credited in the changelog unless they'd rather not be.

## Supported versions

Security fixes go into the latest release. Until 1.0, upgrade to the newest version to get them.

## How the API protects data

- **Tenant isolation.** Each tenant's stock, orders and webhooks live in a PostgreSQL schema of its own, and every database connection is pointed at the requesting tenant's schema before it runs a query. A request authenticated as one tenant can't name another tenant's data.
- **API keys** are 238-bit random secrets, shown once when issued. Only their SHA-256 hash is stored. They can be revoked individually, and a revoked key stops working within 30 seconds on every instance.
- **The admin key** is compared in constant time and never stored by the API. The API refuses to start in API-key mode without one.
- **Webhooks** are signed with HMAC-SHA256 and a timestamp, so receivers can reject forged or replayed events.
- **Inputs** are validated before they reach the database, and every SQL value is sent as a parameter, never pasted into the query text.
- **The container** runs as a non-root user.

## What the operator is responsible for

- Serving the API over HTTPS only.
- Keeping the admin key and database credentials in a secret manager.
- Backing up the database and restricting network access to it.
- Keeping the image up to date.
