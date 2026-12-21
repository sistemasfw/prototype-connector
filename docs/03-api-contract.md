# Multistore API contract

The connector uses the existing `orders-connector` HTTP conventions (API-key header and internal-origin header), but the current Ventura server does not expose these resources. A server implementing this contract is a prerequisite; this repository does not change or deploy server code.

All paths are relative to the configured `Api:BaseUrl`, which should end in `/api/`. Requests include `apiKey: <key>`, `X-Internal-Origin: prototype-connector`, `X-Connector-Node-Role: hub|store`, and `X-Connector-Store-Id: <uuid>` for store nodes. The server must authenticate these identity headers against the API key before accepting writes.

## Pull a page

```http
GET /api/prototype-sync/{table}?limit=500
GET /api/prototype-sync/{table}?cursor=<opaque-cursor>&limit=500
```

The server-issued cursor must represent a durable change-feed position for this node and resource, not an `updated_at` timestamp. Independent store clocks can make timestamp-only pull cursors skip later-arriving older rows. The API must return changes after the supplied cursor in feed order. The sample item below is abbreviated; production items must include all sync columns:

```json
{
  "items": [
    { "store_id": "50000000-0000-0000-0000-000000000001", "updated_at": "2026-01-01T00:00:00Z" }
  ],
  "nextCursor": "opaque-cursor",
  "hasMore": false
}
```

The server must return `nextCursor` even for an empty page and advance it past changes filtered out for the requesting node. On the first request, establish a consistent initial snapshot and a cursor boundary so changes committed during pagination are not lost. Each item must contain every column listed for the table in `SyncTableDefinitions`; generated columns may be present but are ignored. The connector includes `storeId` on pulls of `store_prices` and `store_product_settings` for a store node; the API must verify that this matches the authenticated store identity.

## Push a page

```http
POST /api/prototype-sync/{table}/multiple
Content-Type: application/json

[
  { "store_id": "50000000-0000-0000-0000-000000000001", "updated_at": "2026-01-01T00:00:00Z" }
]
```

Return a successful 2xx response only after the complete request is committed. Reject writes that violate ownership: hub-owned data can be written only by the hub; store-owned data only by the store identified in each row; customers may be written by either node.

The API must apply mutable resources with `INSERT ... ON CONFLICT ... DO UPDATE` only when the incoming `updated_at` is newer. Apply `inventory_movements` with `ON CONFLICT (movement_id) DO NOTHING`. Preserve supplied timestamps and `deleted_at` values. Foreign keys should be deferred across a page/batch where needed.

The API cursor is bound to the authenticated connector identity and resource. The connector checkpoints after successful pushes and atomically with applied pull pages. If the connector crashes after the API commits but before its push cursor is saved, the API must safely accept redelivery.
