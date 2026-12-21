# Architecture

```text
Listeners/
  SyncPollingListener.cs       Runs synchronization cycles at a configured interval
MessageHandlers/
  SyncCoordinator.cs           Applies table ownership and dependency order
ConnectionHelpers/
  SyncApiClient.cs             HTTP sync API client
Services/
  ConnectorDatabase.cs         PostgreSQL reads, upserts, and local cursors
Data/
  SyncTableDefinition.cs       Table allowlist, keys, timestamps, and owners
  Models/                      Typed schema records and enum values
  Settings/
    ConnectorOptions.cs        Configuration and node identity validation
```

Each polling cycle visits resources in dependency order. A node pushes rows it owns and pulls rows owned by the other node. Customers are bidirectional. The hub/store identity is read from `faw_replica.node_config`; a configured role/store ID is checked against that row before any synchronization begins.

The 12 protocol resources are projected from FacturWin tables by SQL views in `faw_replica`. Local push pages are ordered by `sync_updated_at` or `sync_created_at` and a stable protocol UUID key. Push cursors advance only after an HTTP success. Pulls use an opaque, server-issued change-feed cursor, stored per resource in `faw_replica.connector_pull_state`; incoming rows and their cursor are committed together in one local transaction. Server-issued cursors avoid missing rows when independent stores have skewed legacy clocks.

Run one connector process per node database because the push/pull cursors are shared in that database.

Failures are not converted to successful outcomes: an unsuccessful HTTP response or database operation stops the process with an error so the service supervisor can report/restart it.

## Ordering

The processing order is `stores`, `categories`, `suppliers`, `products`, store-specific master settings, `customers`, buy-order headers/lines, sale headers/lines, then inventory movements. This ensures parent rows are applied before their children and movements are applied after transactional rows.
