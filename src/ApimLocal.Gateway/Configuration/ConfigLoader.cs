using System.Security;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ApimLocal.Expressions;
using ApimLocal.Policies;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Readers;
using Microsoft.OpenApi.Writers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.Serialization;

namespace ApimLocal.Configuration;

public sealed class ConfigLoadException : Exception
{
    public ConfigLoadException(IReadOnlyList<string> errors, IReadOnlyList<ConfigDiagnostic>? warningDiagnostics = null)
        : base($"Configuration failed to load with {errors.Count} error(s).")
    {
        Errors = errors;
        Diagnostics = errors.ToDiagnostics("error");
        WarningDiagnostics = warningDiagnostics ?? Array.Empty<ConfigDiagnostic>();
    }

    public IReadOnlyList<string> Errors { get; }

    /// <summary>The errors with their locations, for tools such as the VS Code extension.</summary>
    public IReadOnlyList<ConfigDiagnostic> Diagnostics { get; }
    public IReadOnlyList<ConfigDiagnostic> WarningDiagnostics { get; }
}

/// <summary>What to load: the APIOps artifacts folder plus optional override and overlay files.</summary>
/// <param name="Settings">Local settings from .NET configuration (<c>ApimLocal__*</c>), layered over the local settings file.</param>
public sealed record ConfigSources(string ArtifactsRoot, string? OverridesPath, string? LocalSettingsPath, JObject? Settings = null, bool StrictValidation = false);

/// <summary>
/// Loads an APIOps extractor artifacts folder:
/// <code>
/// policy.xml                                       global (All APIs) policy
/// named values/&lt;name&gt;/namedValueInformation.json
/// backends/&lt;name&gt;/backendInformation.json
/// policy fragments/&lt;name&gt;/policy.xml
/// version sets/&lt;name&gt;/versionSetInformation.json
/// products/&lt;name&gt;/productInformation.json, policy.xml, apis/&lt;api&gt;/
/// groups/&lt;name&gt;/groupInformation.json
/// users/&lt;name&gt;/userInformation.json
/// subscriptions/&lt;name&gt;/subscriptionInformation.json
/// apis/&lt;name&gt;[;rev=N]/apiInformation.json, specification.(yaml|json), policy.xml,
///                          operations/&lt;operation&gt;/policy.xml
/// </code>
/// Values are layered in this order, later wins: the extract, an APIOps publisher override file
/// (<c>configuration.&lt;env&gt;.yaml</c>), and the local overlay (<c>apim-local.yaml</c>).
/// </summary>
public sealed class ConfigLoader
{
    private static readonly string[] Sections = { "inbound", "backend", "outbound", "on-error" };

    private static readonly XElement BuiltInDefault = XElement.Parse(
        "<policies><inbound /><backend><forward-request /></backend><outbound /><on-error /></policies>");

    private static readonly XElement BaseOnly = XElement.Parse(
        "<policies><inbound><base /></inbound><backend><base /></backend><outbound><base /></outbound><on-error><base /></on-error></policies>");

    private readonly ExpressionCompiler _compiler;

    public ConfigLoader(ExpressionCompiler compiler) => _compiler = compiler;

    public GatewaySnapshot Load(ConfigSources sources)
    {
        var root = sources.ArtifactsRoot;
        if (!Directory.Exists(root)) throw new ConfigLoadException(new[] { $"Artifacts folder '{Path.GetFullPath(root)}' doesn't exist." });

        var errors = new DiagnosticList();
        var warnings = new DiagnosticList();
        var expressions = new List<CompiledExpression>();
        var applied = new List<string> { Path.GetFullPath(root) };

        var overrides = LoadYaml(sources.OverridesPath, errors, warnings, sources.StrictValidation, substituteTokens: true);
        var local = LoadYaml(sources.LocalSettingsPath, errors, warnings, sources.StrictValidation, substituteTokens: true);
        if (overrides is not null) applied.Add(Path.GetFullPath(sources.OverridesPath!));
        if (local is not null) applied.Add(Path.GetFullPath(sources.LocalSettingsPath!));
        if (sources.Settings is not null)
        {
            local = ConfigurationSettings.Layer(local, sources.Settings);
            applied.Add("configuration (ApimLocal__*)");
        }

        var (namedValues, unresolved) = LoadNamedValues(root, overrides, local, errors);
        var oauthClients = LoadOAuthClients(local, namedValues, errors);
        var backends = LoadBackends(root, overrides, local, errors);
        var versionSets = LoadVersionSets(root, errors);
        var products = LoadProducts(root, errors);
        var groups = LoadGroups(root, local, errors);
        var users = LoadUsers(root, local, groups, errors);
        var subscriptions = LoadSubscriptions(root, local, warnings, errors);
        foreach (var subscription in subscriptions.Where(s => s.OwnerId is not null && !users.ContainsKey(s.OwnerId)))
            warnings.Add($"subscriptions/{subscription.Name}: owner '{subscription.OwnerId}' wasn't found; context.User will be null.");
        var disabled = (local?["disabledPolicies"] as JArray)?.Select(t => t.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase)
                       ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var fragmentsDir = Path.Combine(root, "policy fragments");
        var fragments = Directory.Exists(fragmentsDir)
            ? Directory.GetDirectories(fragmentsDir)
                .Where(d => File.Exists(Path.Combine(d, "policy.xml")))
                .ToDictionary(d => Path.GetFileName(d), d => Path.Combine(d, "policy.xml"), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var reader = new PolicyReader(root, namedValues, unresolved, fragments, warnings, errors, sources.StrictValidation);

        var globalMerged = Merge(reader.Read(Path.Combine(root, "policy.xml")) ?? BuiltInDefault, BuiltInDefault);

        var productPolicies = products.Values.ToDictionary(
            p => p.Id,
            p => reader.Read(Path.Combine(root, "products", p.Id, "policy.xml")) ?? BaseOnly,
            StringComparer.OrdinalIgnoreCase);

        var apis = new List<ApiDefinition>();
        var policies = new Dictionary<(string, string, string), PolicyDocument>();
        var effective = new Dictionary<(string, string, string), string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var apisDir = Path.Combine(root, "apis");

        foreach (var apiDir in Directory.Exists(apisDir) ? Directory.GetDirectories(apisDir).Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            var api = LoadApi(apiDir, versionSets, overrides, local, warnings, errors);
            if (api is null) continue;

            var apiPolicy = reader.Read(Path.Combine(apiDir, "policy.xml")) ?? BaseOnly;
            var opPolicyFiles = FindOperationPolicies(apiDir);

            foreach (var op in api.Operations) op.Matcher = new UrlTemplateMatcher(op.UrlTemplate);
            api.MatchOrder = api.Operations.OrderByDescending(o => o.Matcher!.Specificity).ToArray();

            foreach (var op in api.Operations)
            {
                var opPolicy = opPolicyFiles.TryGetValue(op.Id, out var opFile) ? reader.Read(opFile) ?? BaseOnly : BaseOnly;

                // Without a product: global → API → operation.
                var withoutProduct = Merge(opPolicy, Merge(apiPolicy, globalMerged));
                policies[(api.Id, op.Id, string.Empty)] = ParseDocument(withoutProduct, backends, expressions, warnings, errors, disabled, seen, $"apis/{api.Id}/{op.Id}", sources.StrictValidation);
                effective[(api.Id, op.Id, string.Empty)] = withoutProduct.ToString();

                // For each product that includes the API: global → product → API → operation.
                foreach (var product in products.Values.Where(p => p.ApiNames.Contains(api.Name)))
                {
                    var productMerged = Merge(productPolicies[product.Id], globalMerged);
                    var withProduct = Merge(opPolicy, Merge(apiPolicy, productMerged));
                    policies[(api.Id, op.Id, product.Id)] = ParseDocument(withProduct, backends, expressions, warnings, errors, disabled, seen, $"apis/{api.Id}/{op.Id}", sources.StrictValidation);
                    effective[(api.Id, op.Id, product.Id)] = withProduct.ToString();
                }
            }

            var knownOps = api.Operations.Select(o => o.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, file) in opPolicyFiles.Where(kv => !knownOps.Contains(kv.Key)))
                warnings.Add($"{Relative(root, file)}: the specification has no operation '{name}', so this policy is ignored.");

            apis.Add(api);
        }

        foreach (var dupe in apis.GroupBy(a => (a.RoutePrefix.ToLowerInvariant(), a.VersioningScheme, (a.Version ?? string.Empty).ToLowerInvariant())).Where(g => g.Count() > 1))
            errors.Add($"APIs {string.Join(", ", dupe.Select(a => a.Id))} share the route '{dupe.Key.Item1}'.");

        // Compile errors are reported even when other errors exist, but code is only loaded for a clean configuration.
        var build = _compiler.Build(expressions, emit: errors.Count == 0);
        foreach (var diagnostic in build.Diagnostics) errors.Report(diagnostic);
        if (errors.Count > 0) throw new ConfigLoadException(errors, warnings.ToDiagnostics("warning"));

        return new GatewaySnapshot
        {
            Apis = apis,
            Policies = policies,
            Backends = backends,
            Products = products,
            Groups = groups,
            Users = users,
            OAuthClients = oauthClients,
            Subscriptions = subscriptions,
            NamedValues = namedValues,
            Warnings = warnings.Distinct().ToList(),
            WarningDiagnostics = warnings.ToDiagnostics("warning"),
            Sources = applied,
            EffectivePolicies = effective,
            PolicyNames = seen.Order().ToList(),
            DisabledPolicies = disabled.Order().ToList(),
            ExpressionCount = build.Assembly?.MethodCount ?? 0,
            Expressions = build.Assembly,
            ExpressionsReused = build.Reused,
        };
    }

    // ------------------------------------------------------------------ APIs

    private static ApiDefinition? LoadApi(string apiDir, IReadOnlyDictionary<string, JObject> versionSets, JObject? overrides, JObject? local,
        List<string> warnings, List<string> errors)
    {
        var folder = Path.GetFileName(apiDir);
        var info = ReadProperties(Path.Combine(apiDir, "apiInformation.json"), errors);
        if (info is null)
        {
            warnings.Add($"apis/{folder}: no apiInformation.json, so the folder is skipped.");
            return null;
        }

        var revMatch = Regex.Match(folder, ";rev=(\\d+)$");
        var name = revMatch.Success ? folder[..revMatch.Index] : folder;

        var api = new ApiDefinition
        {
            Id = folder,
            Name = name,
            DisplayName = info.Value<string>("displayName"),
            Path = info.Value<string>("path") ?? string.Empty,
            ServiceUrl = info.Value<string>("serviceUrl"),
            ApiType = info.Value<string>("type") ?? info.Value<string>("apiType"),
            SubscriptionRequired = info.Value<bool?>("subscriptionRequired") ?? true,
            Revision = info.Value<string>("apiRevision") ?? (revMatch.Success ? revMatch.Groups[1].Value : "1"),
            IsCurrent = info.Value<bool?>("isCurrent") ?? !revMatch.Success,
            Version = info.Value<string>("apiVersion"),
        };

        if (info["subscriptionKeyParameterNames"] is JObject keyNames)
        {
            api.SubscriptionKeyHeaderName = keyNames.Value<string>("header") ?? api.SubscriptionKeyHeaderName;
            api.SubscriptionKeyQueryName = keyNames.Value<string>("query") ?? api.SubscriptionKeyQueryName;
        }

        if (info.Value<string>("apiVersionSetId") is { } versionSetId)
        {
            var setName = versionSetId.TrimEnd('/').Split('/').Last();
            if (versionSets.TryGetValue(setName, out var set))
            {
                api.VersioningScheme = Enum.TryParse<VersioningScheme>(set.Value<string>("versioningScheme"), true, out var scheme) ? scheme : VersioningScheme.None;
                api.VersionHeaderName = set.Value<string>("versionHeaderName");
                api.VersionQueryName = set.Value<string>("versionQueryName");
            }
            else
            {
                warnings.Add($"apis/{folder}: version set '{setName}' wasn't found under version sets/.");
            }
        }

        // Override files and the local overlay can point the API at a different backend.
        var overrideUrl = FindNamed(overrides?["apis"], name)?["properties"]?.Value<string>("serviceUrl");
        var localUrl = (local?["apis"]?[name] ?? local?["apis"]?[folder])?.Value<string>("serviceUrl");
        api.ServiceUrl = localUrl ?? overrideUrl ?? api.ServiceUrl;

        var prefix = "/" + api.Path.Trim('/');
        if (prefix == "/") prefix = string.Empty;
        if (api.VersioningScheme == VersioningScheme.Segment && !string.IsNullOrEmpty(api.Version) &&
            !prefix.EndsWith("/" + api.Version, StringComparison.OrdinalIgnoreCase))
        {
            prefix += "/" + api.Version;
        }
        if (!api.IsCurrent) prefix += ";rev=" + api.Revision;
        api.RoutePrefix = prefix;

        api.Operations = LoadOperations(apiDir, api, warnings);
        return api;
    }

    private static List<OperationDefinition> LoadOperations(string apiDir, ApiDefinition api, List<string> warnings)
    {
        var spec = new[] { "specification.yaml", "specification.yml", "specification.json" }
            .Select(f => Path.Combine(apiDir, f)).FirstOrDefault(File.Exists);

        if (spec is not null)
        {
            var ops = ParseOpenApi(spec, api, warnings);
            if (ops.Count > 0) return ops;
        }

        if (string.Equals(api.ApiType, "graphql", StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(apiDir, "specification.graphql")))
        {
            return new List<OperationDefinition>
            {
                new() { Id = "graphql-post", Method = "POST", UrlTemplate = "/" },
                new() { Id = "graphql-get", Method = "GET", UrlTemplate = "/" },
            };
        }

        warnings.Add($"apis/{api.Id}: no OpenAPI specification to read operations from, so every request uses the API-level policy.");
        return new List<OperationDefinition> { new() { Id = "*", Method = "*", UrlTemplate = "/*" } };
    }

    private static List<OperationDefinition> ParseOpenApi(string path, ApiDefinition api, List<string> warnings)
    {
        var result = new List<OperationDefinition>();
        using var stream = File.OpenRead(path);
        var document = new OpenApiStreamReader().Read(stream, out var diagnostic);
        foreach (var error in diagnostic.Errors.Take(3))
            warnings.Add($"apis/{api.Id}/{Path.GetFileName(path)}: {error.Message} ({error.Pointer})");
        if (document?.Paths is null) return result;

        foreach (var (template, item) in document.Paths)
        {
            foreach (var (type, operation) in item.Operations)
            {
                var method = type.ToString().ToUpperInvariant();
                var id = !string.IsNullOrWhiteSpace(operation.OperationId)
                    ? operation.OperationId
                    : (method.ToLowerInvariant() + "-" + Regex.Replace(template, "[^A-Za-z0-9]+", "-").Trim('-')).TrimEnd('-');

                var mocks = new Dictionary<string, MockResponseDefinition>();
                foreach (var (status, response) in operation.Responses)
                {
                    var (contentType, media) = response.Content.FirstOrDefault();
                    if (media is null) continue;
                    var example = media.Example ?? media.Examples?.Values.FirstOrDefault()?.Value ?? media.Schema?.Example;
                    mocks[status] = new MockResponseDefinition { ContentType = contentType, Example = example is null ? null : ToJToken(example) };
                }

                result.Add(new OperationDefinition
                {
                    Id = id,
                    DisplayName = operation.Summary,
                    Method = method,
                    UrlTemplate = template,
                    MockResponses = mocks,
                });
            }
        }
        return result;
    }

    private static JToken? ToJToken(IOpenApiAny value)
    {
        using var writer = new StringWriter();
        var json = new OpenApiJsonWriter(writer);
        value.Write(json, Microsoft.OpenApi.OpenApiSpecVersion.OpenApi3_0);
        json.Flush();
        try { return JToken.Parse(writer.ToString()); }
        catch (JsonException) { return new JValue(writer.ToString()); }
    }

    /// <summary>Maps operation names to policy files. APIOps uses <c>operations/&lt;name&gt;/policy.xml</c>.</summary>
    private static Dictionary<string, string> FindOperationPolicies(string apiDir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var opsDir = Path.Combine(apiDir, "operations");
        if (!Directory.Exists(opsDir)) return result;
        foreach (var dir in Directory.GetDirectories(opsDir))
        {
            var file = Path.Combine(dir, "policy.xml");
            if (File.Exists(file)) result[Path.GetFileName(dir)] = file;
        }
        return result;
    }

    // ------------------------------------------------------------------ Other resources

    private static (Dictionary<string, string> Values, Dictionary<string, string> Unresolved) LoadNamedValues(
        string root, JObject? overrides, JObject? local, List<string> errors)
    {
        // Policies reference named values by display name; folders and override files use the resource name.
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dir in SubDirs(root, "named values"))
        {
            var name = Path.GetFileName(dir);
            var info = ReadProperties(Path.Combine(dir, "namedValueInformation.json"), errors);
            if (info is null) continue;
            var display = info.Value<string>("displayName") ?? name;
            displayNames[name] = display;

            if (info.Value<string>("value") is { } value) values[display] = value;
            else unresolved[display] = info["keyVault"] is not null ? "a Key Vault reference" : "a secret";
        }

        foreach (var entry in (overrides?["namedValues"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var name = entry.Value<string>("name");
            if (name is null) continue;
            var display = entry["properties"]?.Value<string>("displayName") ?? displayNames.GetValueOrDefault(name, name);
            if (entry["properties"]?.Value<string>("value") is { } value)
            {
                values[display] = value;
                unresolved.Remove(display);
            }
            else if (entry["properties"]?["keyVault"] is not null && !values.ContainsKey(display))
            {
                unresolved[display] = "a Key Vault reference";
            }
        }

        foreach (var (key, token) in (local?["namedValues"] as JObject) ?? new JObject())
        {
            var display = displayNames.GetValueOrDefault(key, key);
            values[display] = token?.ToString() ?? string.Empty;
            unresolved.Remove(display);
        }

        return (values, unresolved);
    }

    private static Dictionary<string, BackendDefinition> LoadBackends(string root, JObject? overrides, JObject? local, List<string> errors)
    {
        var backends = new Dictionary<string, BackendDefinition>(StringComparer.OrdinalIgnoreCase);

        void Apply(string name, JToken? props)
        {
            if (props is null) return;
            var backend = backends.TryGetValue(name, out var existing) ? existing : backends[name] = new BackendDefinition();
            if (props.Value<string>("url") is { } url) backend.Url = url;
            if (props["credentials"]?["header"] is JObject headers)
                foreach (var (h, v) in headers) backend.Headers[h] = ToArray(v);
            if (props["credentials"]?["query"] is JObject query)
                foreach (var (q, v) in query) backend.Query[q] = ToArray(v);
            if (props["headers"] is JObject localHeaders)
                foreach (var (h, v) in localHeaders) backend.Headers[h] = ToArray(v);
        }

        foreach (var dir in SubDirs(root, "backends"))
            Apply(Path.GetFileName(dir), ReadProperties(Path.Combine(dir, "backendInformation.json"), errors));

        foreach (var entry in (overrides?["backends"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            if (entry.Value<string>("name") is { } name) Apply(name, entry["properties"]);

        // Local overlay: either "name: url" or "name: { url, headers }".
        foreach (var (name, token) in (local?["backends"] as JObject) ?? new JObject())
            Apply(name, token is JValue ? new JObject { ["url"] = token.ToString() } : token);

        return backends;
    }

    private static Dictionary<string, JObject> LoadVersionSets(string root, List<string> errors)
    {
        var result = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in SubDirs(root, "version sets"))
            if (ReadProperties(Path.Combine(dir, "versionSetInformation.json"), errors) is { } info) result[Path.GetFileName(dir)] = info;
        return result;
    }

    private static Dictionary<string, ProductDefinition> LoadProducts(string root, List<string> errors)
    {
        var result = new Dictionary<string, ProductDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in SubDirs(root, "products"))
        {
            var info = ReadProperties(Path.Combine(dir, "productInformation.json"), errors);
            if (info is null) continue;

            var product = new ProductDefinition
            {
                Id = Path.GetFileName(dir),
                DisplayName = info.Value<string>("displayName"),
                State = info.Value<string>("state") ?? "published",
            };

            // Current extractor: products/<name>/apis/<api>/. Older extractor: products/<name>/apis.json.
            foreach (var apiDir in SubDirs(dir, "apis")) product.ApiNames.Add(Path.GetFileName(apiDir));
            var apisJson = Path.Combine(dir, "apis.json");
            if (File.Exists(apisJson))
            {
                try
                {
                    foreach (var token in JArray.Parse(File.ReadAllText(apisJson)))
                        if ((token is JObject o ? o.Value<string>("name") : token.ToString()) is { } apiName) product.ApiNames.Add(apiName);
                }
                catch (JsonException ex) { errors.Add($"{apisJson}: {ex.Message}"); }
            }

            result[product.Id] = product;
        }
        return result;
    }

    private static Dictionary<string, GroupDefinition> LoadGroups(string root, JObject? local, List<string> errors)
    {
        var result = new Dictionary<string, GroupDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in SubDirs(root, "groups"))
            if (ReadProperties(Path.Combine(dir, "groupInformation.json"), errors) is { } info)
            {
                var id = Path.GetFileName(dir);
                result[id] = new GroupDefinition { Id = id, DisplayName = info.Value<string>("displayName") };
            }

        if (local?["groups"] is { } groupEntries && groupEntries is not JArray)
            errors.Add("apim-local.yaml: groups must be a list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (local?["groups"] as JArray) ?? new JArray())
        {
            if (entry is not JObject group || string.IsNullOrWhiteSpace(group.Value<string>("name")))
            {
                errors.Add("apim-local.yaml: each group needs a name.");
                continue;
            }
            var id = group.Value<string>("name")!;
            if (!seen.Add(id))
            {
                errors.Add($"apim-local.yaml: duplicate group '{id}'.");
                continue;
            }
            if (!result.TryGetValue(id, out var existing)) result[id] = existing = new GroupDefinition { Id = id };
            existing.DisplayName = group.Value<string>("displayName") ?? existing.DisplayName;
        }
        return result;
    }

    private static Dictionary<string, UserDefinition> LoadUsers(string root, JObject? local,
        IReadOnlyDictionary<string, GroupDefinition> groups, List<string> errors)
    {
        var result = new Dictionary<string, UserDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in SubDirs(root, "users"))
            if (ReadProperties(Path.Combine(dir, "userInformation.json"), errors) is { } info)
            {
                var id = Path.GetFileName(dir);
                var user = new UserDefinition { Id = id };
                ApplyUser(user, info, $"users/{id}/userInformation.json", errors);
                result[id] = user;
            }

        if (local?["users"] is { } userEntries && userEntries is not JArray)
            errors.Add("apim-local.yaml: users must be a list.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (local?["users"] as JArray) ?? new JArray())
        {
            if (entry is not JObject info || string.IsNullOrWhiteSpace(info.Value<string>("name")))
            {
                errors.Add("apim-local.yaml: each user needs a name.");
                continue;
            }
            var id = info.Value<string>("name")!;
            if (!seen.Add(id))
            {
                errors.Add($"apim-local.yaml: duplicate user '{id}'.");
                continue;
            }
            if (!result.TryGetValue(id, out var user)) result[id] = user = new UserDefinition { Id = id };
            ApplyUser(user, info, $"apim-local.yaml: user '{id}'", errors);
        }
        foreach (var user in result.Values)
            foreach (var group in user.GroupIds.Where(g => !groups.ContainsKey(g)))
                errors.Add($"user '{user.Id}': group '{group}' wasn't found.");
        return result;
    }

    private static void ApplyUser(UserDefinition user, JObject info, string source, List<string> errors)
    {
        user.Email = info.Value<string>("email") ?? user.Email;
        user.FirstName = info.Value<string>("firstName") ?? user.FirstName;
        user.LastName = info.Value<string>("lastName") ?? user.LastName;
        user.Note = info.Value<string>("note") ?? user.Note;
        if (info["registrationDate"] is { Type: not JTokenType.Null } date)
        {
            if (DateTime.TryParse(date.ToString(), out var parsed)) user.RegistrationDate = parsed;
            else errors.Add($"{source}: invalid registrationDate.");
        }
        if (info["groups"] is { Type: not JTokenType.Null } groupToken)
        {
            if (groupToken is JArray groupArray && groupArray.All(g => g.Type == JTokenType.String && !string.IsNullOrWhiteSpace(g.Value<string>())))
                user.GroupIds = groupArray.Select(g => g.Value<string>()!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            else errors.Add($"{source}: groups must be a list of group names.");
        }
        if (info["identities"] is { Type: not JTokenType.Null } identityToken)
        {
            if (identityToken is JArray identityArray && identityArray.All(i => i is JObject o &&
                !string.IsNullOrWhiteSpace(o.Value<string>("id")) && !string.IsNullOrWhiteSpace(o.Value<string>("provider"))))
                user.Identities = identityArray.Select(i => new UserIdentityDefinition(i.Value<string>("id")!, i.Value<string>("provider")!)).ToList();
            else errors.Add($"{source}: identities must be a list of objects with id and provider.");
        }
    }

    private static Dictionary<string, OAuthClientDefinition> LoadOAuthClients(JObject? local,
        IReadOnlyDictionary<string, string> namedValues, List<string> errors)
    {
        var clients = new Dictionary<string, OAuthClientDefinition>(StringComparer.Ordinal);
        if (local?["oauthEmulator"] is not { } config) return clients;
        if (config is not JObject oauth || oauth["clients"] is not JArray entries || entries.Count == 0)
        {
            errors.Add("apim-local.yaml: oauthEmulator.clients must be a nonempty list.");
            return clients;
        }
        if (!namedValues.TryGetValue("jwt-signing-key", out var signingKey))
            errors.Add("apim-local.yaml: oauthEmulator requires the jwt-signing-key named value.");
        else
        {
            try
            {
                if (Convert.FromBase64String(signingKey).Length < 32)
                    errors.Add("apim-local.yaml: oauthEmulator requires a signing key of at least 32 bytes.");
            }
            catch (FormatException) { errors.Add("apim-local.yaml: jwt-signing-key must be base64 encoded."); }
        }
        foreach (var entry in entries)
        {
            if (entry is not JObject item || string.IsNullOrWhiteSpace(item.Value<string>("clientId")) ||
                string.IsNullOrWhiteSpace(item.Value<string>("clientSecret")) ||
                item["audiences"] is not JArray audiences || audiences.Count == 0 ||
                audiences.Any(a => a.Type != JTokenType.String || string.IsNullOrWhiteSpace(a.Value<string>())))
            {
                errors.Add("apim-local.yaml: each oauthEmulator client needs a clientId, clientSecret, and nonempty audiences list.");
                continue;
            }
            if (item["scopes"] is { } scopeToken &&
                (scopeToken is not JArray scopeArray || scopeArray.Any(s => s.Type != JTokenType.String || string.IsNullOrWhiteSpace(s.Value<string>()) || s.Value<string>()!.Any(char.IsWhiteSpace))))
            {
                errors.Add("apim-local.yaml: oauthEmulator client scopes must be a list of nonempty scope strings.");
                continue;
            }
            var id = item.Value<string>("clientId")!;
            if (Regex.IsMatch(item.Value<string>("clientSecret")!, @"\{#[^#]+#\}"))
            {
                errors.Add($"apim-local.yaml: oauthEmulator client '{id}' has an unresolved clientSecret token.");
                continue;
            }
            var client = new OAuthClientDefinition(id, item.Value<string>("clientSecret")!,
                audiences.Select(a => a.Value<string>()!).ToHashSet(StringComparer.Ordinal),
                ((JArray?)item["scopes"] ?? new JArray()).Select(s => s.Value<string>()!).ToHashSet(StringComparer.Ordinal));
            if (!clients.TryAdd(id, client)) errors.Add($"apim-local.yaml: duplicate oauthEmulator client '{id}'.");
        }
        return clients;
    }

    /// <summary>
    /// Extracts don't contain subscription keys, so keys come from the local overlay. An overlay entry whose
    /// name matches an extracted subscription inherits its scope; other entries need their own scope.
    /// </summary>
    private static List<SubscriptionDefinition> LoadSubscriptions(string root, JObject? local, List<string> warnings, List<string> errors)
    {
        var extracted = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in SubDirs(root, "subscriptions"))
            if (ReadProperties(Path.Combine(dir, "subscriptionInformation.json"), errors) is { } info) extracted[Path.GetFileName(dir)] = info;

        var result = new List<SubscriptionDefinition>();
        var keyed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in (local?["subscriptions"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
        {
            var name = entry.Value<string>("name") ?? string.Empty;
            var key = entry.Value<string>("key");
            if (string.IsNullOrEmpty(key))
            {
                errors.Add($"apim-local.yaml: subscription '{name}' needs a key.");
                continue;
            }

            extracted.TryGetValue(name, out var info);
            var scope = entry.Value<string>("scope") ?? info?.Value<string>("scope");
            if (scope is null && info is null)
                warnings.Add($"apim-local.yaml: subscription '{name}' isn't in the extract and has no scope, so it applies to all APIs.");

            result.Add(new SubscriptionDefinition
            {
                Name = name,
                DisplayName = info?.Value<string>("displayName") ?? name,
                Key = key,
                SecondaryKey = entry.Value<string>("secondaryKey"),
                Scope = SubscriptionDefinition.NormalizeScope(scope),
                State = info?.Value<string>("state") ?? "active",
                OwnerId = NormalizeOwnerId(entry.Value<string>("ownerId") ?? info?.Value<string>("ownerId")),
            });
            keyed.Add(name);
        }

        var withoutKeys = extracted.Keys.Where(k => !keyed.Contains(k)).ToList();
        if (withoutKeys.Count > 0)
            warnings.Add($"Subscriptions without a local key can't be used: {string.Join(", ", withoutKeys)}. Add keys under subscriptions in apim-local.yaml.");

        return result;
    }

    private static string? NormalizeOwnerId(string? ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return null;
        return ownerId.Trim().TrimEnd('/').Split('/').Last();
    }

    // ------------------------------------------------------------------ Policy merging and parsing

    /// <summary>Replaces each <c>&lt;base /&gt;</c> in <paramref name="child"/> with the matching section of <paramref name="parent"/>.</summary>
    internal static XElement Merge(XElement child, XElement? parent)
    {
        var result = new XElement("policies");
        foreach (var name in Sections)
        {
            var section = child.Element(name) is { } existing ? new XElement(existing) : new XElement(name, new XElement("base"));
            foreach (var placeholder in section.Elements("base").ToList())
            {
                if (parent?.Element(name) is { } parentSection) placeholder.ReplaceWith(parentSection.Nodes());
                else placeholder.Remove();
            }
            result.Add(section);
        }
        return result;
    }

    private PolicyDocument ParseDocument(XElement merged, IReadOnlyDictionary<string, BackendDefinition> backends,
        List<CompiledExpression> expressions, List<string> warnings, List<string> errors, IReadOnlySet<string> disabled, HashSet<string> seen,
        string source, bool strictValidation)
    {
        IReadOnlyList<Policy> ParseSection(string name, PolicySection section)
            => PolicyFactory.ParseList(merged.Element(name)!.Elements(),
                new PolicyParseContext(_compiler, backends, expressions, warnings, source, section, disabled, errors, strictValidation) { SeenPolicies = seen });

        return new PolicyDocument
        {
            Inbound = ParseSection("inbound", PolicySection.Inbound),
            Backend = ParseSection("backend", PolicySection.Backend),
            Outbound = ParseSection("outbound", PolicySection.Outbound),
            OnError = ParseSection("on-error", PolicySection.OnError),
        };
    }

    // ------------------------------------------------------------------ Helpers

    private static IEnumerable<string> SubDirs(string root, string folder)
    {
        var dir = Path.Combine(root, folder);
        return Directory.Exists(dir) ? Directory.GetDirectories(dir).Order(StringComparer.Ordinal) : Enumerable.Empty<string>();
    }

    /// <summary>Reads an APIOps information file and returns its <c>properties</c> object.</summary>
    private static JObject? ReadProperties(string path, List<string> errors)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var json = JObject.Parse(File.ReadAllText(path));
            return json["properties"] as JObject ?? json;
        }
        catch (JsonException ex)
        {
            errors.Add($"{path}: {ex.Message}");
            return null;
        }
    }

    private static JObject? LoadYaml(string? path, List<string> errors, List<string> warnings, bool strictValidation, bool substituteTokens)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (!File.Exists(path))
        {
            if (!strictValidation) return null;
            var fullPath = Path.GetFullPath(path);
            errors.Report(new ConfigDiagnostic
            {
                Code = "config",
                File = fullPath,
                Message = $"Configured file '{fullPath}' doesn't exist.",
                Text = $"Configured file '{fullPath}' doesn't exist.",
            });
            return null;
        }
        try
        {
            var yaml = new DeserializerBuilder().Build().Deserialize<object>(File.ReadAllText(path));
            if (yaml is null) return new JObject();
            var json = JObject.Parse(new SerializerBuilder().JsonCompatible().Build().Serialize(yaml));
            if (substituteTokens) SubstituteTokens(json, Path.GetFullPath(path), warnings);
            return json;
        }
        catch (Exception ex)
        {
            errors.Add($"{path}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Replaces APIOps <c>{#token#}</c> placeholders with environment variables of the same name.</summary>
    private static void SubstituteTokens(JToken token, string file, List<string> warnings)
    {
        foreach (var value in token.SelectTokens("$..*").OfType<JValue>().Where(v => v.Type == JTokenType.String).ToList())
        {
            value.Value = Regex.Replace((string)value.Value!, @"\{#([^#]+)#\}", m =>
            {
                var env = Environment.GetEnvironmentVariable(m.Groups[1].Value);
                if (env is null) warnings.Add($"{file}: token {m.Value} has no environment variable named '{m.Groups[1].Value}'.");
                return env ?? m.Value;
            });
        }
    }

    private static JToken? FindNamed(JToken? list, string name)
        => (list as JArray)?.OfType<JObject>().FirstOrDefault(o => string.Equals(o.Value<string>("name"), name, StringComparison.OrdinalIgnoreCase));

    private static string[] ToArray(JToken? token) => token switch
    {
        JArray array => array.Select(t => t.ToString()).ToArray(),
        null => Array.Empty<string>(),
        _ => new[] { token.ToString() },
    };

    internal static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>Reads one policy file: named values, expression escaping, source tagging, and fragments.</summary>
    private sealed class PolicyReader
    {
        private static readonly Regex NamedValuePattern = new(@"\{\{([^{}]+)\}\}", RegexOptions.Compiled);

        private readonly string _root;
        private readonly IReadOnlyDictionary<string, string> _namedValues;
        private readonly IReadOnlyDictionary<string, string> _unresolved;
        private readonly IReadOnlyDictionary<string, string> _fragments;
        private readonly List<string> _warnings;
        private readonly List<string> _errors;
        private readonly bool _strictValidation;
        private readonly Dictionary<string, XElement?> _cache = new(StringComparer.Ordinal);

        public PolicyReader(string root, IReadOnlyDictionary<string, string> namedValues, IReadOnlyDictionary<string, string> unresolved,
            IReadOnlyDictionary<string, string> fragments, List<string> warnings, List<string> errors, bool strictValidation)
        {
            _root = root;
            _namedValues = namedValues;
            _unresolved = unresolved;
            _fragments = fragments;
            _warnings = warnings;
            _errors = errors;
            _strictValidation = strictValidation;
        }

        public XElement? Read(string path)
        {
            if (_cache.TryGetValue(path, out var cached)) return cached;
            if (!File.Exists(path)) return _cache[path] = null;

            var label = Relative(_root, path);
            var root = Parse(path, label);
            if (root is not null)
            {
                foreach (var element in root.Elements().SelectMany(s => s.Descendants())) Tag(element, label);
                InlineFragments(root, depth: 0);
            }
            return _cache[path] = root;
        }

        private XElement? Parse(string path, string label)
        {
            var raw = File.ReadAllText(path);
            raw = NamedValuePattern.Replace(raw, m =>
            {
                var name = m.Groups[1].Value.Trim();
                if (_namedValues.TryGetValue(name, out var value))
                    return value.TrimStart().StartsWith('@') ? value : SecurityElement.Escape(value);

                var unresolved = _unresolved.TryGetValue(name, out var kind);
                var message = unresolved
                    ? $"named value '{name}' is {kind} with no value in the extract. Set it under namedValues in apim-local.yaml."
                    : $"named value '{name}' isn't defined.";
                (_strictValidation ? _errors : _warnings).Report(new ConfigDiagnostic
                {
                    Severity = _strictValidation ? "error" : "warning",
                    Code = "named-value",
                    File = label,
                    Line = raw[..m.Index].Count(c => c == '\n') + 1,
                    Column = m.Index - raw.LastIndexOf('\n', m.Index),
                    Message = message,
                    Text = $"{label}: {message}",
                });
                return m.Value;
            });

            try
            {
                return XElement.Parse(ExpressionPreprocessor.Process(raw), LoadOptions.SetLineInfo);
            }
            catch (XmlException ex)
            {
                _errors.Report(new ConfigDiagnostic
                {
                    Code = "xml-invalid",
                    File = label,
                    Line = ex.LineNumber,
                    Column = ex.LinePosition,
                    Message = ex.Message,
                    Text = $"{label}: invalid XML at line {ex.LineNumber}, position {ex.LinePosition}: {ex.Message}",
                });
                return null;
            }
        }

        private static void Tag(XElement element, string label)
        {
            if (element.Attribute(PolicyParseContext.SourceAttribute) is null)
            {
                var line = ((IXmlLineInfo)element).HasLineInfo() ? $":{((IXmlLineInfo)element).LineNumber}" : string.Empty;
                element.SetAttributeValue(PolicyParseContext.SourceAttribute, label + line);
            }
        }

        private void InlineFragments(XElement root, int depth)
        {
            foreach (var include in root.Descendants("include-fragment").ToList())
            {
                var id = include.Attribute("fragment-id")?.Value ?? string.Empty;
                if (depth > 10)
                {
                    _errors.Add($"Fragment '{id}': include depth exceeded; check for a cycle.");
                    include.Remove();
                    continue;
                }
                if (!_fragments.TryGetValue(id, out var path))
                {
                    var source = include.Attribute(PolicyParseContext.SourceAttribute)?.Value;
                    var at = source is null ? null : System.Text.RegularExpressions.Regex.Match(source, @"^(.*?)(?::(\d+))?$");
                    _errors.Report(new ConfigDiagnostic
                    {
                        Code = "fragment",
                        File = at?.Groups[1].Value,
                        Line = at is { Success: true } && at.Groups[2].Success ? int.Parse(at.Groups[2].Value) : null,
                        Message = $"fragment '{id}' wasn't found under policy fragments/.",
                        Text = $"{source}: fragment '{id}' wasn't found under policy fragments/.",
                    });
                    include.Remove();
                    continue;
                }

                var label = Relative(_root, path);
                var fragment = Parse(path, label);
                if (fragment is null)
                {
                    include.Remove();
                    continue;
                }
                foreach (var element in fragment.Descendants()) Tag(element, label);
                InlineFragments(fragment, depth + 1);
                include.ReplaceWith(fragment.Nodes());
            }
        }
    }
}
