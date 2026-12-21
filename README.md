# Prototype connector

A PostgreSQL-to-HTTP connector for the FacturWin/FAW legacy database. It exposes the legacy tables as protocol resources and follows the existing orders-connector sync pattern.

## Requirements

- .NET 8 SDK or runtime
- PostgreSQL 13+ with `02_create_tables.sql` and `sql/03_faw_adapter.sql` applied
- A multistore API implementing the contract in [docs/02-api-contract.md](docs/02-api-contract.md)

The current Ventura API may not implement this resource-sync contract. This project is the client; server endpoints must implement the contract in `docs/03-api-contract.md`.

## Configure and run

1. Apply `02_create_tables.sql`, then `sql/03_faw_adapter.sql`, to the `faw_replica` database.
   - For local development, load mock rows with `sql/04_mock_data.sql`.
2. Set `ConnectionStrings:Database`, `Node:Role`, `Node:StoreId`, `Api:BaseUrl`, and `Api:ApiKey` in `appsettings.json`. A hub has an empty `Node:StoreId`; a store's ID must match `faw_replica.node_config.local_store_id`.
3. Keep the API key out of source control. The connector accepts these environment overrides:

   - `PROTOTYPE_CONNECTOR_DATABASE`
   - `PROTOTYPE_CONNECTOR_NODE_ROLE`
   - `PROTOTYPE_CONNECTOR_STORE_ID`
   - `PROTOTYPE_CONNECTOR_API_URL`
   - `PROTOTYPE_CONNECTOR_API_KEY`
   - `PROTOTYPE_CONNECTOR_SYNC_INTERVAL_SECONDS`
   - `PROTOTYPE_CONNECTOR_BATCH_SIZE`

4. Build and run:

   ```powershell
   dotnet build .\prototype-connector.csproj
   dotnet run --project .\prototype-connector.csproj
   ```

The connector polls immediately at startup and then at the configured interval. API or database errors are reported and stop the process; restart it after resolving the underlying issue. Local push cursors and server-issued pull cursors are stored in `faw_replica.connector_sync_state` and `faw_replica.connector_pull_state`, respectively.

## Standalone prototype sync API

The repository includes `prototype-sync-api`, a standalone ASP.NET Core .NET 8 server that persists connector pushes in `store01.retail`.

Run it in one terminal:

```powershell
$env:ASPNETCORE_URLS="http://127.0.0.1:5249"
dotnet run --project .\prototype-sync-api\prototype-sync-api.csproj --no-launch-profile
```

Check it:

```powershell
Invoke-RestMethod -Uri "http://127.0.0.1:5249/health"
```

Run the hub connector in another terminal:

```powershell
dotnet run --project .\prototype-connector.csproj
```

The connector exposes a hub-only change endpoint at `http://127.0.0.1:5250/admin/change/{resource}`. For example:

```powershell
Invoke-RestMethod `
  -Uri "http://127.0.0.1:5250/admin/change/products" `
  -Method Post `
  -Headers @{ apiKey = "test" } `
  -ContentType "application/json" `
  -Body '{"product_id":"9667c791-279e-50a1-05c7-e70bf572d587","name":"Business Laptop 14 - Synced"}'
```

The sync API validates the existing API-key and internal-origin headers, applies mutable resources with timestamp last-write-wins rules, applies inventory movements append-only, and stores a durable change-feed sequence in `retail.connector_change_feed`.

## Replication behavior

See [docs/01-architecture.md](docs/01-architecture.md) and [docs/03-data.md](docs/03-data.md) for node direction, entity coverage, cursor handling, and derived data.
