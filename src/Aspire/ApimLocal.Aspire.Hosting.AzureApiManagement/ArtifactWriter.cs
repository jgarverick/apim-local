using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Azure.Provisioning;
using Azure.Provisioning.ApiManagement;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;
using YamlDotNet.RepresentationModel;

namespace Aspire.Hosting.ApimLocalBridge;

/// <summary>What the artifacts can't hold: values that exist only while the AppHost runs, and secrets.</summary>
internal sealed class GeneratedArtifacts
{
    /// <summary>Backends whose URL is an Aspire value.</summary>
    public List<ApimLocalBackend> Backends { get; } = [];

    /// <summary>Named values that are secret or come from an Aspire value.</summary>
    public List<ApimLocalNamedValue> NamedValues { get; } = [];

    /// <summary>Key Vault named values, which need a local value.</summary>
    public List<string> KeyVaultNamedValues { get; } = [];

    /// <summary>Subscriptions, which need a local key.</summary>
    public List<string> Subscriptions { get; } = [];

    /// <summary>OpenAPI documents to download from a running service.</summary>
    public List<OpenApiLink> OpenApiLinks { get; } = [];

    /// <summary>Parts of the model that run differently, or not at all, on apim-local.</summary>
    public List<string> Warnings { get; } = [];
}

/// <summary>Writes an API Management model as an APIOps artifacts folder.</summary>
internal sealed class ArtifactWriter(ApiManagementModel model)
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly GeneratedArtifacts _result = new();
    private readonly HashSet<string> _written = new(StringComparer.Ordinal);
    private string _root = string.Empty;

    /// <summary>Writes the folder. Files left from an earlier model are deleted; the folder itself stays, because a container can have it mounted.</summary>
    public GeneratedArtifacts Write(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);

        foreach (var policy in All<ApiManagementPolicy>()) WritePolicy("", policy.Value, "The service policy");
        foreach (var fragment in All<PolicyFragmentContract>()) WriteFragment(fragment);
        foreach (var namedValue in All<ApiManagementNamedValue>()) WriteNamedValue(namedValue);
        foreach (var backend in All<ApiManagementBackend>()) WriteBackend(backend);
        foreach (var api in All<ApiManagementApi>()) WriteApi(api);
        foreach (var product in All<ApiManagementProduct>()) WriteProduct(product);
        foreach (var subscription in All<ApiManagementSubscription>()) WriteSubscription(subscription);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
            if (!_written.Contains(file)) File.Delete(file);
        foreach (var folder in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length).ToList())
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);

        return _result;
    }

    private IEnumerable<T> All<T>() where T : ProvisionableResource => model.Resources.OfType<T>();

    private void WriteFragment(PolicyFragmentContract fragment)
    {
        var folder = $"policy fragments/{Name(fragment.Name, fragment)}";
        WriteInformation($"{folder}/policyFragmentInformation.json", new()
        {
            ["description"] = Text(fragment.Description),
            ["format"] = "rawxml",
        });
        WritePolicy(folder, fragment.Value, $"The fragment '{Name(fragment.Name, fragment)}'");
    }

    private void WriteNamedValue(ApiManagementNamedValue namedValue)
    {
        var name = Name(namedValue.Name, namedValue);
        var information = new JsonObject
        {
            ["displayName"] = Text(namedValue.DisplayName) ?? name,
            ["secret"] = Literal(namedValue.IsSecret) ?? false,
        };

        if (IsSet(namedValue.Value))
        {
            // Secrets reach the gateway only through its environment.
            if (AspireValue(namedValue.Value) is { } value) _result.NamedValues.Add(new ApimLocalNamedValue(name, value));
            else if (Text(namedValue.Value) is not { } text) Warn($"The value of the named value '{name}' is a Bicep expression, which has no local value. Set one with WithNamedValue.");
            else if (Literal(namedValue.IsSecret) == true) _result.NamedValues.Add(new ApimLocalNamedValue(name, text));
            else information["value"] = text;
        }
        else
        {
            information["keyVault"] = new JsonObject();
            _result.KeyVaultNamedValues.Add(name);
        }
        WriteInformation($"named values/{name}/namedValueInformation.json", information);
    }

    private void WriteBackend(ApiManagementBackend backend)
    {
        var name = Name(backend.Name, backend);
        var target = backend;
        if (backend.PoolServices.Count > 0)
        {
            var member = backend.PoolServices.Select(s => s.Value).OfType<BackendPoolItem>().OrderBy(s => Literal(s.Priority) ?? 1)
                .Select(s => Referenced<ApiManagementBackend>(s.Id)).FirstOrDefault(b => b is not null);
            if (member is null)
            {
                Warn($"The backend pool '{name}' has no member that apim-local can call. Set its URL with WithBackend.");
                return;
            }
            target = member;
            if (backend.PoolServices.Count > 1)
                Warn($"apim-local doesn't balance load, so every request to the backend pool '{name}' goes to '{Name(member.Name, member)}'.");
        }
        if (backend.CircuitBreakerRules.Count > 0)
            Warn($"apim-local doesn't run circuit breakers, so the one on the backend '{name}' never opens.");

        var information = new JsonObject
        {
            ["title"] = Text(backend.Title),
            ["description"] = Text(backend.Description),
            ["protocol"] = "http",
        };
        if (AspireValue(target.Uri) is { } url) _result.Backends.Add(new ApimLocalBackend(name, url));
        else if (Literal<Uri>(target.Uri) is { } uri) information["url"] = uri.OriginalString;
        else Warn($"The URL of the backend '{name}' is a Bicep expression, which has no local value. Set one with WithBackend.");
        WriteInformation($"backends/{name}/backendInformation.json", information);
    }

    private void WriteApi(ApiManagementApi api)
    {
        var name = Name(api.Name, api);
        var folder = $"apis/{name}";
        var information = new JsonObject
        {
            ["displayName"] = Text(api.DisplayName) ?? name,
            ["path"] = Text(api.Path) ?? string.Empty,
            ["apiRevision"] = Text(api.ApiRevision) ?? "1",
            ["isCurrent"] = true,
            ["protocols"] = new JsonArray("https"),
            ["subscriptionRequired"] = Literal(api.IsSubscriptionRequired) ?? true,
            ["serviceUrl"] = Text(api.ServiceLink),
        };
        if (Text(api.SubscriptionKeyParameterNames.Header) is { } header)
            information["subscriptionKeyParameterNames"] = new JsonObject { ["header"] = header, ["query"] = Text(api.SubscriptionKeyParameterNames.Query) ?? "subscription-key" };
        WriteInformation($"{folder}/apiInformation.json", information);

        var operations = All<ApiOperation>().Where(o => o.Parent == api).ToList();
        WriteSpecification(api, name, folder, operations);
        foreach (var policy in All<ApiPolicy>().Where(p => p.Parent == api)) WritePolicy(folder, policy.Value, $"The policy of the API '{name}'");
        foreach (var operation in operations)
        {
            var operationName = Name(operation.Name, operation);
            foreach (var policy in All<ApiOperationPolicy>().Where(p => p.Parent == operation))
                WritePolicy($"{folder}/operations/{operationName}", policy.Value, $"The policy of the operation '{name}/{operationName}'");
        }
    }

    private void WriteSpecification(ApiManagementApi api, string name, string folder, List<ApiOperation> operations)
    {
        var declared = operations.Select(o => new DeclaredOperation(Text(o.Method) ?? "GET", Text(o.UriTemplate) ?? "/", Name(o.Name, o), Text(o.DisplayName))).ToList();
        var format = Literal(api.Format);
        switch (format)
        {
            case ContentFormat.OpenApi or ContentFormat.OpenApiJson or ContentFormat.SwaggerJson when Text(api.Value) is { } document:
                try
                {
                    WriteFile($"{folder}/{FileName(format.Value)}", Specification.Merge(document, declared));
                }
                catch (YamlDotNet.Core.YamlException ex)
                {
                    throw new InvalidOperationException($"The OpenAPI document of the API '{name}' isn't valid: {ex.Message}", ex);
                }
                return;
            case ContentFormat.OpenApiLink or ContentFormat.OpenApiJsonLink or ContentFormat.SwaggerLinkJson when AspireValue(api.Value) is ReferenceExpression url:
                _result.OpenApiLinks.Add(new OpenApiLink(name, url, LocalComputeEnvironment.FindOwner(url), $"{folder}/{FileName(format.Value)}", declared));
                return;
            case not null:
                Warn($"apim-local can't import the API '{name}' from this format ({format}), so only its declared operations run.");
                break;
        }
        WriteFile($"{folder}/specification.yaml", Specification.Create(Text(api.DisplayName) ?? name, declared));
    }

    private static string FileName(ContentFormat format)
        => format is ContentFormat.OpenApi or ContentFormat.OpenApiLink ? "specification.yaml" : "specification.json";

    private void WriteProduct(ApiManagementProduct product)
    {
        var name = Name(product.Name, product);
        var folder = $"products/{name}";
        WriteInformation($"{folder}/productInformation.json", new()
        {
            ["displayName"] = Text(product.DisplayName) ?? name,
            ["description"] = Text(product.Description),
            ["subscriptionRequired"] = Literal(product.IsSubscriptionRequired) ?? true,
            ["state"] = Literal(product.State) == ApiManagementProductState.NotPublished ? "notPublished" : "published",
        });
        foreach (var policy in All<ApiManagementProductPolicy>().Where(p => p.Parent == product)) WritePolicy(folder, policy.Value, $"The policy of the product '{name}'");
        foreach (var link in All<ServiceProductApiLink>().Where(l => l.Parent == product))
        {
            if (Referenced<ApiManagementApi>(link.ApiId) is { } api) WriteInformation($"{folder}/apis/{Name(api.Name, api)}/productApiInformation.json", []);
            else Warn($"The product '{name}' includes an API that isn't in the model, so it's left out.");
        }
    }

    private void WriteSubscription(ApiManagementSubscription subscription)
    {
        var name = Name(subscription.Name, subscription);
        var scope = Referenced<ApiManagementProduct>(subscription.Scope) is { } product ? $"/products/{Name(product.Name, product)}"
            : Referenced<ApiManagementApi>(subscription.Scope) is { } api ? $"/apis/{Name(api.Name, api)}"
            : null;
        if (scope is null)
        {
            Warn($"The scope of the subscription '{name}' isn't a product or API in the model, so it's left out. Add it with WithSubscription.");
            return;
        }
        if (Literal(subscription.State) is { } state and not SubscriptionState.Active)
        {
            Warn($"The subscription '{name}' is {state.ToString().ToLowerInvariant()}, so its key doesn't work.");
            return;
        }
        WriteInformation($"subscriptions/{name}/subscriptionInformation.json", new()
        {
            ["displayName"] = Text(subscription.DisplayName) ?? name,
            ["scope"] = scope,
            ["state"] = "active",
        });
        _result.Subscriptions.Add(name);
    }

    // ------------------------------------------------------------------ Values

    private static bool IsSet(IBicepValue value) => value.Kind != BicepValueKind.Unset;

    private static T? Literal<T>(BicepValue<T> value) where T : struct
        => ((IBicepValue)value).Kind == BicepValueKind.Literal ? value.Value : null;

    private static Uri? Literal<T>(BicepValue<Uri> value) => ((IBicepValue)value).Kind == BicepValueKind.Literal ? value.Value : null;

    private static string? Text(BicepValue<string> value) => ((IBicepValue)value).Kind == BicepValueKind.Literal ? value.Value : null;

    private static string Name(BicepValue<string> name, NamedProvisionableConstruct resource) => Text(name) ?? resource.BicepIdentifier;

    /// <summary>The Aspire value, such as an endpoint or a parameter, that a Bicep parameter stands for.</summary>
    private object? AspireValue(IBicepValue value)
        => value.Kind == BicepValueKind.Expression ? AspireValue(value.Compile()) : null;

    private object? AspireValue(BicepExpression expression) => expression switch
    {
        IdentifierExpression identifier => model.Parameters.TryGetValue(identifier.Name, out var value) ? value : null,
        // For an API with an OpenAPI endpoint: the document's server URL, or the compute resource's.
        ConditionalExpression conditional => AspireValue(conditional.Consequent),
        _ => null,
    };

    /// <summary>The modeled resource that an ID such as <c>catalog_api.id</c> refers to.</summary>
    private T? Referenced<T>(IBicepValue id) where T : ProvisionableResource
        => id.Kind != BicepValueKind.Unset && id.Compile() is MemberExpression { Value: IdentifierExpression identifier }
            ? All<T>().FirstOrDefault(r => r.BicepIdentifier == identifier.Name)
            : null;

    private void WritePolicy(string folder, BicepValue<string> policy, string description)
    {
        if (!IsSet(policy)) return;
        var unresolved = false;
        var xml = new StringBuilder();
        Append(((IBicepValue)policy).Compile());
        if (unresolved)
        {
            Warn($"{description} uses a value that only exists in Azure, so apim-local sees 'azure-only' in its place.");
        }
        WriteFile(folder.Length == 0 ? "policy.xml" : $"{folder}/policy.xml", xml.ToString());

        void Append(BicepExpression expression)
        {
            switch (expression)
            {
                case StringLiteralExpression literal:
                    xml.Append(literal.Value);
                    break;
                case InterpolatedStringExpression interpolated:
                    foreach (var part in interpolated.Values) Append(part);
                    break;
                default:
                    // Never write what a parameter resolves to: it could be a secret.
                    xml.Append("azure-only");
                    unresolved = true;
                    break;
            }
        }
    }

    // ------------------------------------------------------------------ Files

    private void Warn(string message) => _result.Warnings.Add(message);

    private void WriteInformation(string path, JsonObject properties)
    {
        foreach (var name in properties.Where(p => p.Value is null).Select(p => p.Key).ToList()) properties.Remove(name);
        WriteFile(path, new JsonObject { ["properties"] = properties }.ToJsonString(Indented));
    }

    private void WriteFile(string path, string text)
    {
        var file = Path.Combine([_root, .. path.Split('/')]);
        _written.Add(file);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }
}

/// <summary>An operation the AppHost declares, or that Microsoft's integration generates.</summary>
internal sealed record DeclaredOperation(string Method, string UrlTemplate, string Name, string? DisplayName);

/// <summary>Writes the OpenAPI documents that the gateway reads operations from.</summary>
internal static class Specification
{
    public static string Create(string title, IEnumerable<DeclaredOperation> operations)
    {
        var root = new YamlMappingNode
        {
            { "openapi", Quoted("3.0.1") },
            { "info", new YamlMappingNode { { "title", Quoted(title) }, { "version", Quoted("1.0") } } },
            { "paths", new YamlMappingNode() },
        };
        return Merge(new YamlStream(new YamlDocument(root)), operations);
    }

    /// <summary>Adds operations to an imported document, as API Management does. JSON is also YAML, so this handles both.</summary>
    public static string Merge(string document, IReadOnlyCollection<DeclaredOperation> operations)
    {
        if (operations.Count == 0) return document;
        var stream = new YamlStream();
        stream.Load(new StringReader(document));
        return Merge(stream, operations);
    }

    private static string Merge(YamlStream stream, IEnumerable<DeclaredOperation> operations)
    {
        if (stream.Documents.FirstOrDefault()?.RootNode is not YamlMappingNode root)
            throw new InvalidOperationException("The OpenAPI document isn't an object.");
        var paths = Child(root, "paths");
        foreach (var operation in operations)
        {
            Child(paths, operation.UrlTemplate).Children[new YamlScalarNode(operation.Method.ToLowerInvariant())] = new YamlMappingNode
            {
                { "operationId", Quoted(operation.Name) },
                { "summary", Quoted(operation.DisplayName ?? operation.Name) },
                { "responses", new YamlMappingNode { { Quoted("200"), new YamlMappingNode { { "description", Quoted("OK") } } } } },
            };
        }
        using var writer = new StringWriter();
        stream.Save(writer, assignAnchors: false);
        return writer.ToString();
    }

    private static YamlMappingNode Child(YamlMappingNode parent, string name)
    {
        var key = parent.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == name) ?? Quoted(name);
        if (parent.Children.TryGetValue(key, out var existing) && existing is YamlMappingNode child) return child;
        child = new YamlMappingNode();
        parent.Children[key] = child;
        return child;
    }

    private static YamlScalarNode Quoted(string value) => new(value) { Style = YamlDotNet.Core.ScalarStyle.DoubleQuoted };
}
