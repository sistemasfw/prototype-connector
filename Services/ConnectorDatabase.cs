using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using PrototypeConnector.Data;

namespace PrototypeConnector.Services;

internal sealed record NodeIdentity(NodeRole Role, Guid? StoreId);
internal sealed record SyncCursor(DateTime SyncedAtUtc, string Key);
internal sealed record LocalSyncBatch(IReadOnlyList<JsonElement> Records, SyncCursor? LastCursor);

internal sealed class ConnectorDatabase(string connectionString)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<NodeIdentity> GetNodeIdentityAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string query = """
            SELECT node_role, local_store_id
            FROM faw_replica.node_config
            WHERE singleton = TRUE;
            """;

        await using var command = new NpgsqlCommand(query, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("faw_replica.node_config must contain its singleton node row.");

        var roleText = reader.GetString(0);
        if (!Enum.TryParse<NodeRole>(roleText, ignoreCase: true, out var role))
            throw new InvalidOperationException($"Unknown node role '{roleText}' in faw_replica.node_config.");

        Guid? storeId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        return new NodeIdentity(role, storeId);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string query = """
            CREATE TABLE IF NOT EXISTS faw_replica.connector_sync_state (
                resource          TEXT NOT NULL,
                direction         TEXT NOT NULL CHECK (direction = 'push'),
                last_synced_at    TIMESTAMPTZ NOT NULL,
                last_synced_key   TEXT NOT NULL,
                PRIMARY KEY (resource, direction)
            );
            CREATE TABLE IF NOT EXISTS faw_replica.connector_pull_state (
                resource          TEXT PRIMARY KEY,
                api_cursor        TEXT NOT NULL
            );
            """;
        await using var command = new NpgsqlCommand(query, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<SyncCursor?> GetPushCursorAsync(string resource, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string query = """
            SELECT last_synced_at, last_synced_key
            FROM faw_replica.connector_sync_state
            WHERE resource = @resource AND direction = 'push';
            """;
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddWithValue("resource", resource);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new SyncCursor(reader.GetDateTime(0), reader.GetString(1));
    }

    public async Task<string?> GetPullCursorAsync(string resource, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        const string query = """
            SELECT api_cursor
            FROM faw_replica.connector_pull_state
            WHERE resource = @resource;
            """;
        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.AddWithValue("resource", resource);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<LocalSyncBatch> ReadLocalBatchAsync(
        SyncTableDefinition definition,
        NodeIdentity node,
        SyncCursor? cursor,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        var selectedColumns = string.Join(", ", definition.Columns.Select(column => $"t.{column}"));
        var keyExpression = definition.KeyExpression.Replace(
            definition.KeyColumns[0], $"t.{definition.KeyColumns[0]}", StringComparison.Ordinal);
        var query = $"""
            SELECT {selectedColumns}, {keyExpression} AS __sync_key
            FROM faw_replica.{definition.Name} AS t
            WHERE (
                @last_synced_at IS NULL
                OR (t.{definition.SyncColumn}, {keyExpression})
                    > (@last_synced_at, @last_synced_key)
            )
            {BuildStoreFilter(definition, node)}
            ORDER BY t.{definition.SyncColumn}, __sync_key
            LIMIT @batch_size;
            """;

        await using var command = new NpgsqlCommand(query, connection);
        command.Parameters.Add("last_synced_at", NpgsqlDbType.TimestampTz)
            .Value = cursor is null ? DBNull.Value : cursor.SyncedAtUtc;
        command.Parameters.Add("last_synced_key", NpgsqlDbType.Text)
            .Value = cursor is null ? DBNull.Value : cursor.Key;
        command.Parameters.Add("batch_size", NpgsqlDbType.Integer).Value = batchSize;
        AddStoreParameter(command, definition, node);

        var records = new List<JsonElement>();
        SyncCursor? lastCursor = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var timestampOrdinal = reader.GetOrdinal(definition.SyncColumn);
        var keyOrdinal = reader.GetOrdinal("__sync_key");
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new Dictionary<string, object?>(definition.Columns.Length, StringComparer.Ordinal);
            foreach (var column in definition.Columns)
                row.Add(column, reader.IsDBNull(reader.GetOrdinal(column)) ? null : reader.GetValue(reader.GetOrdinal(column)));

            records.Add(JsonSerializer.SerializeToElement(row, JsonOptions));
            lastCursor = new SyncCursor(
                DateTime.SpecifyKind(reader.GetDateTime(timestampOrdinal), DateTimeKind.Utc),
                reader.GetString(keyOrdinal));
        }

        return new LocalSyncBatch(records, lastCursor);
    }

    public async Task ApplyRemoteBatchAsync(
        SyncTableDefinition definition,
        IReadOnlyList<JsonElement> records,
        string nextApiCursor,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var deferConstraints = new NpgsqlCommand("SET CONSTRAINTS ALL DEFERRED;", connection, transaction))
            await deferConstraints.ExecuteNonQueryAsync(cancellationToken);

        foreach (var record in records)
        {
            ValidateRecord(definition, record);
            await UpsertRecordAsync(definition, record, connection, transaction, cancellationToken);
        }

        await SavePullCursorAsync(definition.Name, nextApiCursor, connection, transaction, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task SavePushCursorAsync(
        string resource,
        SyncCursor cursor,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await SaveCursorAsync(resource, "push", cursor, connection, transaction: null, cancellationToken: cancellationToken);
    }

    private static string BuildStoreFilter(SyncTableDefinition definition, NodeIdentity node) =>
        node.Role == NodeRole.Store
            && (definition.Owner == DataOwner.Store || definition.FilterToLocalStore)
            ? "AND t.store_id = @local_store_id"
            : string.Empty;

    private static void AddStoreParameter(NpgsqlCommand command, SyncTableDefinition definition, NodeIdentity node)
    {
        if (node.Role == NodeRole.Store
            && (definition.Owner == DataOwner.Store || definition.FilterToLocalStore))
        {
            command.Parameters.Add("local_store_id", NpgsqlDbType.Uuid)
                .Value = node.StoreId ?? throw new InvalidOperationException("Store node is missing its store ID.");
        }
    }

    private static void ValidateRecord(SyncTableDefinition definition, JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"The API returned a non-object record for '{definition.Name}'.");

        foreach (var column in definition.Columns)
        {
            if (!record.TryGetProperty(column, out _))
                throw new InvalidOperationException($"The API record for '{definition.Name}' is missing '{column}'.");
        }
    }

    private static async Task UpsertRecordAsync(
        SyncTableDefinition definition,
        JsonElement record,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        if (SyncTableDefinitions.All.Contains(definition))
        {
            await using var adapterCommand = new NpgsqlCommand(
                "SELECT faw_replica.apply_sync_record(@resource::text, @record::jsonb);",
                connection,
                transaction);
            adapterCommand.Parameters.AddWithValue("resource", definition.Name);
            adapterCommand.Parameters.Add("record", NpgsqlDbType.Jsonb).Value = record.GetRawText();
            await adapterCommand.ExecuteScalarAsync(cancellationToken);
            return;
        }

        var columns = string.Join(", ", definition.Columns);
        var values = string.Join(", ", definition.Columns.Select(column => $"row_data.{column}"));
        var keys = string.Join(", ", definition.KeyColumns);
        var query = definition.AppendOnly
            ? $"""
                INSERT INTO faw_replica.{definition.Name} ({columns})
                SELECT {values}
                FROM jsonb_populate_record(NULL::faw_replica.{definition.Name}, @record::jsonb) AS row_data
                ON CONFLICT ({keys}) DO NOTHING;
                """
            : $"""
                INSERT INTO faw_replica.{definition.Name} ({columns})
                SELECT {values}
                FROM jsonb_populate_record(NULL::faw_replica.{definition.Name}, @record::jsonb) AS row_data
                ON CONFLICT ({keys}) DO UPDATE SET
                    {string.Join(", ", definition.Columns.Except(definition.KeyColumns).Select(column => $"{column} = EXCLUDED.{column}"))}
                WHERE EXCLUDED.{definition.SyncColumn} > faw_replica.{definition.Name}.{definition.SyncColumn};
                """;

        await using var command = new NpgsqlCommand(query, connection, transaction);
        command.Parameters.Add("record", NpgsqlDbType.Jsonb).Value = record.GetRawText();
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveCursorAsync(
        string resource,
        string direction,
        SyncCursor cursor,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        CancellationToken cancellationToken)
    {
        const string query = """
            INSERT INTO faw_replica.connector_sync_state (resource, direction, last_synced_at, last_synced_key)
            VALUES (@resource, @direction, @last_synced_at, @last_synced_key)
            ON CONFLICT (resource, direction) DO UPDATE
            SET last_synced_at = EXCLUDED.last_synced_at,
                last_synced_key = EXCLUDED.last_synced_key;
            """;

        await using var command = new NpgsqlCommand(query, connection, transaction);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("direction", direction);
        command.Parameters.Add("last_synced_at", NpgsqlDbType.TimestampTz).Value = cursor.SyncedAtUtc;
        command.Parameters.AddWithValue("last_synced_key", cursor.Key);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SavePullCursorAsync(
        string resource,
        string apiCursor,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        const string query = """
            INSERT INTO faw_replica.connector_pull_state (resource, api_cursor)
            VALUES (@resource, @api_cursor)
            ON CONFLICT (resource) DO UPDATE SET api_cursor = EXCLUDED.api_cursor;
            """;
        await using var command = new NpgsqlCommand(query, connection, transaction);
        command.Parameters.AddWithValue("resource", resource);
        command.Parameters.AddWithValue("api_cursor", apiCursor);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

}
