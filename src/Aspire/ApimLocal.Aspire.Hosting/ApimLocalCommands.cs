using System.Text.Json;
using ApimLocal.Contract;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Aspire.Hosting;

/// <summary>Dashboard commands that call the gateway's management API with the key the AppHost generated.</summary>
internal static partial class ApimLocalCommands
{
    public const string ReloadCommand = "apim-local-reload";
    public const string ResetRateLimitsCommand = "apim-local-reset-rate-limits";

    public static void Add<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        var key = builder.Resource.ManagementKey;

        builder.WithHttpCommand(GatewayContract.Endpoints.Reload, "Reload configuration",
            endpointName: ApimLocalResource.HttpEndpointName,
            commandName: ReloadCommand,
            commandOptions: new HttpCommandOptions
            {
                Description = "Reloads the artifacts and local settings, and reports the first error if the load fails.",
                IconName = "ArrowSync",
                Method = HttpMethod.Post,
                PrepareRequest = context => AddKeyAsync(context.Request, key, context.CancellationToken),
                GetCommandResult = async context => ReloadResult(await ReadAsync(context.Response, context.CancellationToken)),
                UpdateState = EnabledWhenHealthy,
            });

        builder.WithHttpCommand(GatewayContract.Endpoints.RateLimitsReset, "Reset rate limits",
            endpointName: ApimLocalResource.HttpEndpointName,
            commandName: ResetRateLimitsCommand,
            commandOptions: new HttpCommandOptions
            {
                Description = "Clears every rate-limit counter.",
                IconName = "ArrowReset",
                Method = HttpMethod.Post,
                PrepareRequest = context => AddKeyAsync(context.Request, key, context.CancellationToken),
                GetCommandResult = async context => ResetResult(await ReadAsync(context.Response, context.CancellationToken)),
                UpdateState = EnabledWhenHealthy,
            });

        AddPrompting(builder);
    }

    /// <summary>
    /// A degraded gateway still serves its previous configuration and answers commands, and a reload is how
    /// it recovers, so only a gateway that's starting or stopped has the commands turned off.
    /// </summary>
    internal static ResourceCommandState EnabledWhenHealthy(UpdateCommandStateContext context)
        => context.ResourceSnapshot.HealthStatus is HealthStatus.Healthy or HealthStatus.Degraded
            ? ResourceCommandState.Enabled
            : ResourceCommandState.Disabled;

    private static async Task AddKeyAsync(HttpRequestMessage request, ParameterResource key, CancellationToken cancellationToken)
        => request.Headers.Add(GatewayContract.ManagementKeyHeader, await key.GetValueAsync(cancellationToken));

    private static async Task<(bool Ok, int Status, JsonElement? Body)> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        JsonElement? body = null;
        try { body = JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { }
        return (response.IsSuccessStatusCode, (int)response.StatusCode, body);
    }

    /// <summary>Success, or the first load error as the message with every error as the result.</summary>
    internal static ExecuteCommandResult ReloadResult((bool Ok, int Status, JsonElement? Body) response)
    {
        if (!response.Ok) return CommandResults.Failure($"The gateway returned {response.Status}.");
        if (response.Body is not { } body) return CommandResults.Failure("The gateway's response wasn't JSON.");

        var errors = body.TryGetProperty("errors", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(e => e.GetString() ?? string.Empty).Where(e => e.Length > 0).ToList()
            : new List<string>();
        if (errors.Count == 0) return CommandResults.Success("Configuration reloaded.");

        var message = errors.Count == 1 ? errors[0] : $"{errors[0]} (and {errors.Count - 1} more)";
        return CommandResults.Failure(message, string.Join(Environment.NewLine, errors), CommandResultFormat.Text);
    }

    internal static ExecuteCommandResult ResetResult((bool Ok, int Status, JsonElement? Body) response)
    {
        if (!response.Ok) return CommandResults.Failure($"The gateway returned {response.Status}.");
        var count = response.Body is { } body && body.TryGetProperty("reset", out var reset) && reset.TryGetInt32(out var n) ? n : 0;
        return CommandResults.Success(count == 1 ? "Reset 1 rate-limit counter." : $"Reset {count} rate-limit counters.");
    }
}
