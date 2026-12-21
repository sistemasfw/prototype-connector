# Getting started

## Prerequisites

- .NET 8 SDK
- PostgreSQL 13+ with the legacy FAW tables and `sql/03_faw_adapter.sql` installed in `faw_replica`
- A running HTTP API implementing the [multistore sync contract](03-api-contract.md)

## Node configuration

Configure the PostgreSQL connection and API URL in `appsettings.json`. Supply the API key via `PROTOTYPE_CONNECTOR_API_KEY` (or `Api:ApiKey` for local development). Before starting, apply `02_create_tables.sql` and `sql/03_faw_adapter.sql` to `faw_replica`. Select the same role as the database's `faw_replica.node_config` row:

- `hub`: `Node:StoreId` must be empty.
- `store`: `Node:StoreId` must match `faw_replica.node_config.local_store_id`.

The connector validates the role and store ID at startup. The database row remains authoritative for node identity.

## Run

```powershell
dotnet restore .\prototype-connector.csproj
dotnet run --project .\prototype-connector.csproj
```

The first successful run creates `faw_replica.connector_sync_state` and `faw_replica.connector_pull_state`. The migration adds trigger-maintained `sync_created_at`, `sync_updated_at`, and `sync_deleted_at` columns to the legacy tables. Each completed resource batch advances its own cursor. Re-delivery is safe: mutable rows use `sync_updated_at` last-write-wins upserts, and inventory movements use their immutable `movement_id` as an idempotency key.
