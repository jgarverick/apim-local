using ApimLocal.Policies;

namespace ApimLocal.Configuration;

public sealed record RouteMatch(ApiDefinition Api, OperationDefinition Operation, Dictionary<string, string> Parameters);

/// <summary>An immutable, fully compiled view of the artifacts. Swapped atomically on reload.</summary>
public sealed class GatewaySnapshot
{
    public static readonly GatewaySnapshot Empty = new()
    {
        Apis = Array.Empty<ApiDefinition>(),
        Policies = new Dictionary<(string, string, string), PolicyDocument>(),
        Backends = new Dictionary<string, BackendDefinition>(),
        Products = new Dictionary<string, ProductDefinition>(),
        Groups = new Dictionary<string, GroupDefinition>(),
        Users = new Dictionary<string, UserDefinition>(),
        OAuthClients = new Dictionary<string, OAuthClientDefinition>(),
        Subscriptions = Array.Empty<SubscriptionDefinition>(),
        NamedValues = new Dictionary<string, string>(),
        Warnings = Array.Empty<string>(),
        Sources = Array.Empty<string>(),
        EffectivePolicies = new Dictionary<(string, string, string), string>(),
        PolicyNames = Array.Empty<string>(),
        DisabledPolicies = Array.Empty<string>(),
    };

    public required IReadOnlyList<ApiDefinition> Apis { get; init; }

    /// <summary>Merged policy per (API id, operation id, product id). Product id is empty when no product applies.</summary>
    public required IReadOnlyDictionary<(string ApiId, string OperationId, string ProductId), PolicyDocument> Policies { get; init; }

    public required IReadOnlyDictionary<string, BackendDefinition> Backends { get; init; }
    public required IReadOnlyDictionary<string, ProductDefinition> Products { get; init; }
    public required IReadOnlyDictionary<string, GroupDefinition> Groups { get; init; }
    public required IReadOnlyDictionary<string, UserDefinition> Users { get; init; }
    public required IReadOnlyDictionary<string, OAuthClientDefinition> OAuthClients { get; init; }
    public required IReadOnlyList<SubscriptionDefinition> Subscriptions { get; init; }
    public required IReadOnlyDictionary<string, string> NamedValues { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>The warnings with their locations, for tools such as the VS Code extension.</summary>
    public IReadOnlyList<ConfigDiagnostic> WarningDiagnostics { get; init; } = Array.Empty<ConfigDiagnostic>();

    /// <summary>The artifact folder and any override and overlay files that were applied.</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>Merged policy XML per (API, operation, product), with a <c>__source</c> attribute on each element.</summary>
    public required IReadOnlyDictionary<(string ApiId, string OperationId, string ProductId), string> EffectivePolicies { get; init; }

    /// <summary>Distinct policy element names used anywhere in the configuration.</summary>
    public required IReadOnlyList<string> PolicyNames { get; init; }

    /// <summary>Policies turned off by disabledPolicies in apim-local.yaml.</summary>
    public required IReadOnlyList<string> DisabledPolicies { get; init; }

    public DateTime LoadedAt { get; init; } = DateTime.UtcNow;
    public int ExpressionCount { get; init; }

    /// <summary>The compiled expressions for this snapshot. Unloaded when a newer snapshot replaces it.</summary>
    public ApimLocal.Expressions.ExpressionAssembly? Expressions { get; init; }

    /// <summary>True when the expressions hadn't changed and the previous assembly was reused.</summary>
    public bool ExpressionsReused { get; init; }

    /// <summary>
    /// Finds the API by longest route prefix (which includes version segments and <c>;rev=N</c>),
    /// picks the header- or query-versioned API that matches the request, then finds the most specific
    /// operation. For OPTIONS requests with no OPTIONS operation, falls back to any operation on the same
    /// path so a cors policy can answer the preflight.
    /// </summary>
    public (ApiDefinition? Api, RouteMatch? Match) Match(string method, string path, Func<string, string?> header, Func<string, string?> query)
    {
        var candidates = Apis
            .Where(a => a.RoutePrefix.Length == 0 ||
                        path.Equals(a.RoutePrefix, StringComparison.OrdinalIgnoreCase) ||
                        path.StartsWith(a.RoutePrefix + "/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => a.RoutePrefix.Length)
            .OrderByDescending(g => g.Key)
            .FirstOrDefault()?
            .ToList();

        if (candidates is null || candidates.Count == 0) return (null, null);

        var api = candidates.FirstOrDefault(a => a.VersioningScheme switch
                  {
                      VersioningScheme.Header => string.Equals(header(a.VersionHeaderName ?? "Api-Version"), a.Version, StringComparison.OrdinalIgnoreCase),
                      VersioningScheme.Query => string.Equals(query(a.VersionQueryName ?? "api-version"), a.Version, StringComparison.OrdinalIgnoreCase),
                      _ => false,
                  })
                  ?? candidates.FirstOrDefault(a => a.VersioningScheme is VersioningScheme.None or VersioningScheme.Segment);

        if (api is null) return (candidates[0], null);

        var remainder = path.Length > api.RoutePrefix.Length ? path[api.RoutePrefix.Length..] : "/";

        RouteMatch? pathOnlyMatch = null;
        foreach (var op in api.Operations.OrderByDescending(o => o.Matcher!.Specificity))
        {
            if (!op.Matcher!.TryMatch(remainder, out var parameters)) continue;
            if (op.Method == "*" || op.Method.Equals(method, StringComparison.OrdinalIgnoreCase))
                return (api, new RouteMatch(api, op, parameters));
            pathOnlyMatch ??= new RouteMatch(api, op, parameters);
        }

        if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase) && pathOnlyMatch is not null)
            return (api, pathOnlyMatch);

        return (api, null);
    }
}
