using PrototypeConnector.ConnectionHelpers;
using PrototypeConnector.Data;

namespace PrototypeConnector.Services;

internal sealed class SyncCoordinator(
    ConnectorDatabase database,
    SyncApiClient apiClient,
    Data.Settings.ConnectorOptions options,
    NodeIdentity node)
{
    public async Task RunCycleAsync(CancellationToken cancellationToken)
    {
        foreach (var definition in SyncTableDefinitions.All)
        {
            if (ShouldPush(definition, node.Role))
                await PushAsync(definition, cancellationToken);

            if (ShouldPull(definition, node.Role))
                await PullAsync(definition, cancellationToken);
        }
    }

    private async Task PushAsync(SyncTableDefinition definition, CancellationToken cancellationToken)
    {
        while (true)
        {
            var cursor = await database.GetPushCursorAsync(definition.Name, cancellationToken);
            var batch = await database.ReadLocalBatchAsync(
                definition, node, cursor, options.BatchSize, cancellationToken);
            if (batch.Records.Count == 0)
                return;

            await apiClient.PushChangesAsync(definition, batch.Records, cancellationToken);
            var lastCursor = batch.LastCursor
                ?? throw new InvalidOperationException($"No push cursor was produced for '{definition.Name}'.");
            await database.SavePushCursorAsync(definition.Name, lastCursor, cancellationToken);
            Console.WriteLine($"Pushed {batch.Records.Count} {definition.Name} record(s).");
        }
    }

    private async Task PullAsync(SyncTableDefinition definition, CancellationToken cancellationToken)
    {
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            var cursor = await database.GetPullCursorAsync(definition.Name, cancellationToken);
            if (cursor is not null)
                seenCursors.Add(cursor);
            var page = await apiClient.GetChangesAsync(
                definition, cursor, node, options.BatchSize, cancellationToken);
            var items = page.Items
                ?? throw new InvalidOperationException($"The API change page for '{definition.Name}' is missing 'items'.");
            var nextCursor = page.NextCursor
                ?? throw new InvalidOperationException($"The API change page for '{definition.Name}' is missing 'nextCursor'.");

            if (page.HasMore && string.Equals(cursor, nextCursor, StringComparison.Ordinal))
                throw new InvalidOperationException($"The API cursor for '{definition.Name}' did not advance while more pages remain.");
            if (items.Count > 0 && string.Equals(cursor, nextCursor, StringComparison.Ordinal))
                throw new InvalidOperationException($"The API cursor for '{definition.Name}' did not advance after returning records.");
            if ((page.HasMore || items.Count > 0) && !seenCursors.Add(nextCursor))
                throw new InvalidOperationException($"The API repeated a previously used cursor for '{definition.Name}'.");

            if (!string.Equals(cursor, nextCursor, StringComparison.Ordinal) || items.Count > 0)
                await database.ApplyRemoteBatchAsync(definition, items, nextCursor, cancellationToken);
            Console.WriteLine($"Pulled {items.Count} {definition.Name} record(s).");
            if (!page.HasMore)
                return;
        }
    }

    private static bool ShouldPush(SyncTableDefinition definition, NodeRole role) =>
        definition.Owner == DataOwner.AnyNode
        || definition.Owner == DataOwner.Hub && role == NodeRole.Hub
        || definition.Owner == DataOwner.Store && role == NodeRole.Store;

    private static bool ShouldPull(SyncTableDefinition definition, NodeRole role) =>
        definition.Owner == DataOwner.AnyNode
        || definition.Owner == DataOwner.Store && role == NodeRole.Hub
        || definition.Owner == DataOwner.Hub && role == NodeRole.Store;
}
