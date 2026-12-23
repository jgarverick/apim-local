using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using ApimLocal.Contract;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// The commands that need input. Each declares its arguments, so the dashboard asks for them in a dialog, and
/// the Aspire CLI and MCP tools pass them directly.
/// </summary>
internal static partial class ApimLocalCommands
{
    public const string MintTokenCommand = "apim-local-mint-token";
    public const string EffectivePolicyCommand = "apim-local-effective-policy";
    public const string TogglePolicyCommand = "apim-local-toggle-policy";

    private const string On = "on";
    private const string Off = "off";
    private const string DefaultSubject = "local-dev";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>The gateway replaces its whole list of disabled policies at once, so toggles run one at a time.</summary>
    private static readonly SemaphoreSlim ToggleLock = new(1, 1);

    private static void AddPrompting<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        var gateway = builder.Resource;

        builder.WithCommand(MintTokenCommand, "Mint dev token", context => RunAsync(() => MintTokenAsync(gateway, context)),
            new CommandOptions
            {
                Description = "Mints a JWT signed with the jwt-signing-key named value, for calling APIs that validate tokens.",
                IconName = "Key",
                UpdateState = EnabledWhenHealthy,
                Arguments =
                [
                    new InteractionInput { Name = "subject", Label = "Subject", Description = "The token's sub claim.", InputType = InputType.Text, Value = DefaultSubject },
                    new InteractionInput { Name = "roles", Label = "Roles", Description = "Separated by commas, or empty for none.", InputType = InputType.Text },
                ],
            });

        builder.WithCommand(EffectivePolicyCommand, "Show effective policy", context => RunAsync(() => EffectivePolicyAsync(gateway, context)),
            new CommandOptions
            {
                Description = "Shows an operation's policy with the global, product, API, and operation policies and fragments merged.",
                IconName = "DocumentText",
                UpdateState = EnabledWhenHealthy,
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "operation", Label = "Operation", Description = "An API and one of its operations, such as shop/get-order.",
                        InputType = InputType.Choice, Required = true, AllowCustomChoice = true,
                        DynamicLoading = new InputLoadOptions
                        {
                            AlwaysLoadOnStart = true,
                            LoadCallback = async context => context.Input.Options = OperationOptions(await GetAsync(gateway, GatewayContract.Endpoints.Config, context.CancellationToken)),
                        },
                    },
                    new InteractionInput
                    {
                        Name = "product", Label = "Product", Description = "Includes this product's policy. Leave it empty for the policy without a product.",
                        InputType = InputType.Text,
                    },
                ],
            });

        builder.WithCommand(TogglePolicyCommand, "Toggle policy", context => RunAsync(() => TogglePolicyAsync(gateway, context)),
            new CommandOptions
            {
                Description = "Turns a policy statement off, or back on, everywhere it's used, until the gateway restarts.",
                IconName = "ToggleLeft",
                UpdateState = EnabledWhenHealthy,
                Arguments =
                [
                    new InteractionInput
                    {
                        Name = "policy", Label = "Policy", Description = "A statement your policies use, such as validate-jwt.",
                        InputType = InputType.Choice, Required = true, AllowCustomChoice = true,
                        DynamicLoading = new InputLoadOptions
                        {
                            AlwaysLoadOnStart = true,
                            LoadCallback = async context => context.Input.Options = PolicyOptions(
                                await GetAsync(gateway, GatewayContract.Endpoints.Config, context.CancellationToken),
                                await GetAsync(gateway, GatewayContract.Endpoints.Toggles, context.CancellationToken)),
                        },
                    },
                    new InteractionInput
                    {
                        Name = "state", Label = "State", InputType = InputType.Choice, Required = true, Value = Off,
                        Options = [KeyValuePair.Create(Off, "Off"), KeyValuePair.Create(On, "On")],
                    },
                ],
            });
    }

    private static async Task<ExecuteCommandResult> MintTokenAsync(IApimLocalResource gateway, ExecuteCommandContext context)
    {
        var subject = Argument(context, "subject") ?? DefaultSubject;
        var roles = (Argument(context, "roles") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        object claims = roles.Length > 0 ? new { roles } : new { };

        var response = await SendAsync(gateway, HttpMethod.Post, GatewayContract.Endpoints.Token, new { sub = subject, claims }, context.CancellationToken);
        return TokenResult(response, subject, roles);
    }

    internal static ExecuteCommandResult TokenResult((bool Ok, int Status, JsonElement? Body) response, string subject, IReadOnlyList<string> roles)
    {
        if (!response.Ok) return Failed(response);
        if (Text(response.Body, "access_token") is not { } token) return CommandResults.Failure("The gateway's response had no token.");

        var with = roles.Count > 0 ? $" with roles {string.Join(", ", roles)}" : string.Empty;
        return CommandResults.Success($"Minted a dev token for {subject}{with}. It expires in an hour.", token, CommandResultFormat.Text, displayImmediately: true);
    }

    private static async Task<ExecuteCommandResult> EffectivePolicyAsync(IApimLocalResource gateway, ExecuteCommandContext context)
    {
        if (Argument(context, "operation") is not { } operation || SplitOperation(operation) is not { } target)
            return CommandResults.Failure("Name an operation as <api>/<operation>, such as shop/get-order.");

        var query = $"?api={Uri.EscapeDataString(target.Api)}&op={Uri.EscapeDataString(target.Operation)}";
        if (Argument(context, "product") is { } product) query += $"&product={Uri.EscapeDataString(product)}";

        var response = await SendAsync(gateway, HttpMethod.Get, GatewayContract.Endpoints.EffectivePolicy + query, body: null, context.CancellationToken);
        if (!response.Ok) return Failed(response);
        if (Text(response.Body, "xml") is not { } xml) return CommandResults.Failure("The gateway's response had no policy.");
        return CommandResults.Success($"The effective policy for {operation}.", WithoutSources(xml), CommandResultFormat.Text, displayImmediately: true);
    }

    private static async Task<ExecuteCommandResult> TogglePolicyAsync(IApimLocalResource gateway, ExecuteCommandContext context)
    {
        if (Argument(context, "policy") is not { } requested) return CommandResults.Failure("Name a policy, such as validate-jwt.");
        var state = Argument(context, "state")?.ToLowerInvariant();
        if (state is not (On or Off)) return CommandResults.Failure("The state must be on or off.");

        var config = await GetAsync(gateway, GatewayContract.Endpoints.Config, context.CancellationToken);
        var known = Strings(config, "policyNames");
        if (known.FirstOrDefault(p => string.Equals(p, requested, StringComparison.OrdinalIgnoreCase)) is not { } policy)
            return CommandResults.Failure($"No policy uses {requested}. The policies in use are {string.Join(", ", known)}.");

        await ToggleLock.WaitAsync(context.CancellationToken);
        try
        {
            var disabled = Strings(await GetAsync(gateway, GatewayContract.Endpoints.Toggles, context.CancellationToken), "disabled")
                .Where(p => !string.Equals(p, policy, StringComparison.OrdinalIgnoreCase)).ToList();
            if (state == Off) disabled.Add(policy);

            var response = await SendAsync(gateway, HttpMethod.Put, GatewayContract.Endpoints.Toggles, new { disabled }, context.CancellationToken);
            return ToggleResult(response, policy, state, Strings(config, "disabledInSettings"));
        }
        finally
        {
            ToggleLock.Release();
        }
    }

    internal static ExecuteCommandResult ToggleResult((bool Ok, int Status, JsonElement? Body) response, string policy, string state, IReadOnlyList<string> disabledInSettings)
    {
        if (!response.Ok) return Failed(response);
        if (state == On && disabledInSettings.Contains(policy, StringComparer.OrdinalIgnoreCase))
            return CommandResults.Failure($"{policy} is still off, because the local settings file turns it off.");

        var off = (response.Body is { } body ? Strings(body, "disabled") : []).Union(disabledInSettings, StringComparer.OrdinalIgnoreCase).ToList();
        return CommandResults.Success($"{policy} is {state}. {(off.Count > 0 ? $"Turned off now: {string.Join(", ", off)}." : "No policies are turned off.")}");
    }

    /// <summary>Every operation as <c>api/operation</c>, labeled with its method and URL.</summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> OperationOptions(JsonElement config)
        => Items(config, "apis").SelectMany(api => Items(api, "operations").Select(operation => KeyValuePair.Create(
            $"{Text(api, "id")}/{Text(operation, "id")}",
            $"{Text(operation, "method")} {Text(api, "route")?.TrimEnd('/')}{Text(operation, "urlTemplate")} ({Text(api, "displayName")}{Revision(api)})"))).ToList();

    private static string Revision(JsonElement api)
        => api.TryGetProperty("isCurrent", out var current) && current.ValueKind == JsonValueKind.False ? $", revision {Text(api, "revision")}" : string.Empty;

    /// <summary>Every statement the policies use, labeled with whether it's off.</summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> PolicyOptions(JsonElement config, JsonElement toggles)
    {
        var off = Strings(toggles, "disabled").Concat(Strings(config, "disabledInSettings")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Strings(config, "policyNames").Select(name => KeyValuePair.Create(name, off.Contains(name) ? $"{name} (off)" : name)).ToList();
    }

    /// <summary>Splits <c>api/operation</c>. APIM names can't contain a slash, so there's exactly one.</summary>
    internal static (string Api, string Operation)? SplitOperation(string value)
    {
        var parts = value.Split('/');
        return parts is [{ Length: > 0 } api, { Length: > 0 } operation] ? (api, operation) : null;
    }

    /// <summary>The policy without the <c>__source</c> attributes that editors use to link each element to its file.</summary>
    internal static string WithoutSources(string xml)
    {
        var root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        foreach (var element in root.DescendantsAndSelf()) element.Attribute("__source")?.Remove();
        // XElement.ToString() changes the policy's line endings to the machine's; this keeps them as they are.
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { OmitXmlDeclaration = true, NewLineHandling = NewLineHandling.None }))
            root.WriteTo(writer);
        return text.ToString();
    }

    /// <summary>Reports a gateway that stopped or answered with something unexpected as the command's result.</summary>
    private static async Task<ExecuteCommandResult> RunAsync(Func<Task<ExecuteCommandResult>> command)
    {
        try { return await command(); }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException { InnerException: TimeoutException })
        {
            return CommandResults.Failure($"Couldn't reach the gateway: {exception.Message}");
        }
    }

    private static async Task<JsonElement> GetAsync(IApimLocalResource gateway, string path, CancellationToken cancellationToken)
    {
        var response = await SendAsync(gateway, HttpMethod.Get, path, body: null, cancellationToken);
        return response is { Ok: true, Body: { } json } ? json : throw new HttpRequestException($"{path} returned {response.Status}.");
    }

    /// <summary>Calls the management API with the key the AppHost generated.</summary>
    internal static async Task<(bool Ok, int Status, JsonElement? Body)> SendAsync(IApimLocalResource gateway, HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var address = await gateway.HttpEndpoint.GetValueAsync(cancellationToken)
            ?? throw new HttpRequestException("The gateway's HTTP endpoint has no address yet.");
        using var request = new HttpRequestMessage(method, address.TrimEnd('/') + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        await AddKeyAsync(request, gateway.ManagementKey, cancellationToken);
        using var response = await Client.SendAsync(request, cancellationToken);
        return await ReadAsync(response, cancellationToken);
    }

    /// <summary>The gateway's own message when it sent one, such as how to set a signing key, and its status otherwise.</summary>
    private static ExecuteCommandResult Failed((bool Ok, int Status, JsonElement? Body) response)
        => CommandResults.Failure(Text(response.Body, "message") ?? $"The gateway returned {response.Status}.");

    private static string? Argument(ExecuteCommandContext context, string name)
        => context.Arguments.TryGetByName(name, out var input) && !string.IsNullOrWhiteSpace(input.Value) ? input.Value.Trim() : null;

    private static string? Text(JsonElement? json, string name)
        => json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static IEnumerable<JsonElement> Items(JsonElement json, string name)
        => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static List<string> Strings(JsonElement json, string name)
        => Items(json, name).Select(item => item.GetString()).OfType<string>().ToList();
}
