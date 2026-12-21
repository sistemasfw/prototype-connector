using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using PrototypeConnector.ConnectionHelpers;
using PrototypeConnector.Data;
using PrototypeConnector.Data.Settings;
using PrototypeConnector.Listeners;
using PrototypeConnector.Services;

var options = ConnectorOptions.Load();
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{options.AdminPort}");

using var httpClient = new HttpClient
{
    BaseAddress = options.ApiBaseUrl,
    Timeout = TimeSpan.FromSeconds(60)
};
httpClient.DefaultRequestHeaders.Add("apiKey", options.ApiKey);
httpClient.DefaultRequestHeaders.Add("X-Internal-Origin", "prototype-connector");

var database = new ConnectorDatabase(options.DatabaseConnectionString);
var node = await database.GetNodeIdentityAsync();
options.ValidateNode(node);
await database.InitializeAsync(CancellationToken.None);
httpClient.DefaultRequestHeaders.Add("X-Connector-Node-Role", node.Role.ToString().ToLowerInvariant());
if (node.StoreId is not null)
    httpClient.DefaultRequestHeaders.Add("X-Connector-Store-Id", node.StoreId.Value.ToString());

var coordinator = new SyncCoordinator(database, new SyncApiClient(httpClient), options, node);
var changeService = new HubChangeService(options.DatabaseConnectionString);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

builder.Services.AddSingleton(changeService);
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    role = node.Role.ToString().ToLowerInvariant(),
    storeId = node.StoreId
}));

app.MapPost("/admin/change/{resource}", async (
    string resource,
    JsonElement payload,
    HttpRequest request,
    HubChangeService changes,
    CancellationToken cancellationToken) =>
{
    var apiKey = request.Headers["apiKey"].ToString();
    if (!string.Equals(apiKey, options.ApiKey, StringComparison.Ordinal))
        return Results.Unauthorized();
    if (node.Role != NodeRole.Hub)
        return Results.StatusCode(StatusCodes.Status403Forbidden);

    try
    {
        var changed = await changes.ApplyChangeAsync(resource, payload, cancellationToken);
        return Results.Ok(new { ok = true, resource, record = changed });
    }
    catch (InvalidOperationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
});

Console.WriteLine($"Prototype connector started as {node.Role}{(node.StoreId is null ? "" : $" for store {node.StoreId}")}.");
Console.WriteLine($"Admin endpoint listening on http://127.0.0.1:{options.AdminPort}/admin/change/{{resource}}.");

var listener = new SyncPollingListener(coordinator, options.SyncInterval);
var syncTask = Task.Run(async () =>
{
    try
    {
        await listener.RunAsync(cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"Synchronization stopped: {exception.Message}");
        cancellation.Cancel();
        await app.StopAsync(CancellationToken.None);
        Environment.ExitCode = 1;
    }
}, CancellationToken.None);

app.Lifetime.ApplicationStopping.Register(cancellation.Cancel);
await app.RunAsync();

await syncTask;
