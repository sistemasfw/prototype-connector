using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using PrototypeConnector.Data;
using PrototypeConnector.Services;

namespace PrototypeConnector.ConnectionHelpers;

internal sealed class SyncApiClient(HttpClient httpClient)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<SyncPage> GetChangesAsync(
        SyncTableDefinition definition,
        string? cursor,
        NodeIdentity node,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var query = new List<string> { $"limit={batchSize.ToString(CultureInfo.InvariantCulture)}" };
        if (cursor is not null)
            query.Add($"cursor={Uri.EscapeDataString(cursor)}");
        if (definition.FilterToLocalStore && node.Role == NodeRole.Store)
            query.Add($"storeId={Uri.EscapeDataString(node.StoreId!.Value.ToString())}");

        using var response = await httpClient.GetAsync(
            $"prototype-sync/{definition.Name}?{string.Join("&", query)}",
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response, body, definition.Name);

        var page = JsonSerializer.Deserialize<SyncPage>(body, JsonOptions)
            ?? throw new InvalidOperationException($"The API returned an empty change page for '{definition.Name}'.");
        if (page.Items is null)
            throw new InvalidOperationException($"The API change page for '{definition.Name}' is missing 'items'.");
        if (string.IsNullOrWhiteSpace(page.NextCursor))
            throw new InvalidOperationException($"The API change page for '{definition.Name}' is missing 'nextCursor'.");
        return page;
    }

    public async Task PushChangesAsync(
        SyncTableDefinition definition,
        IReadOnlyList<JsonElement> records,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"prototype-sync/{definition.Name}/multiple",
            records,
            JsonOptions,
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        EnsureSuccess(response, body, definition.Name);
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body, string resource)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Prototype API returned {(int)response.StatusCode} ({response.ReasonPhrase}) for '{resource}': {body}",
                null,
                response.StatusCode);
    }
}

internal sealed class SyncPage
{
    [System.Text.Json.Serialization.JsonPropertyName("items")]
    public List<JsonElement>? Items { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("hasMore")]
    public bool HasMore { get; init; }

    [System.Text.Json.Serialization.JsonPropertyName("nextCursor")]
    public string? NextCursor { get; init; }
}
