using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Configuration;

public enum VersioningScheme
{
    None,
    Segment,
    Header,
    Query,
}

/// <summary>An API (one revision) loaded from <c>apis/&lt;name&gt;/apiInformation.json</c>.</summary>
public sealed class ApiDefinition
{
    /// <summary>Folder name, for example <c>orders</c> or <c>orders;rev=2</c>.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>API name without the revision suffix. Subscriptions and products refer to this.</summary>
    public string Name { get; set; } = string.Empty;

    public string? DisplayName { get; set; }
    public string Path { get; set; } = string.Empty;
    public string? ServiceUrl { get; set; }
    public string? ApiType { get; set; }
    public bool SubscriptionRequired { get; set; } = true;
    public string SubscriptionKeyHeaderName { get; set; } = "Ocp-Apim-Subscription-Key";
    public string SubscriptionKeyQueryName { get; set; } = "subscription-key";

    public string Revision { get; set; } = "1";
    public bool IsCurrent { get; set; } = true;

    public string? Version { get; set; }
    public VersioningScheme VersioningScheme { get; set; }
    public string? VersionHeaderName { get; set; }
    public string? VersionQueryName { get; set; }

    /// <summary>The path prefix this API answers on, including a version segment and <c>;rev=N</c> when they apply.</summary>
    public string RoutePrefix { get; set; } = string.Empty;

    public List<OperationDefinition> Operations { get; set; } = new();

    /// <summary>The operations, most specific URL template first. Built once at load so routing doesn't sort per request.</summary>
    internal IReadOnlyList<OperationDefinition> MatchOrder { get; set; } = Array.Empty<OperationDefinition>();
}

public sealed class OperationDefinition
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string Method { get; set; } = "GET";
    public string UrlTemplate { get; set; } = "/";

    /// <summary>Examples keyed by status code, from the OpenAPI spec. Used by mock-response.</summary>
    public Dictionary<string, MockResponseDefinition>? MockResponses { get; set; }

    internal UrlTemplateMatcher? Matcher { get; set; }
}

public sealed class MockResponseDefinition
{
    public string? ContentType { get; set; }
    public JToken? Example { get; set; }
}

public sealed class BackendDefinition
{
    public string Url { get; set; } = string.Empty;

    /// <summary>Credential headers from the backend definition, added when set-backend-service selects it.</summary>
    public Dictionary<string, string[]> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Credential query parameters from the backend definition.</summary>
    public Dictionary<string, string[]> Query { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ProductDefinition
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string State { get; set; } = "published";
    public HashSet<string> ApiNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class GroupDefinition
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
}

public sealed class UserDefinition
{
    public string Id { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Note { get; set; }
    public DateTime? RegistrationDate { get; set; }
    public List<string> GroupIds { get; set; } = new();
    public List<UserIdentityDefinition> Identities { get; set; } = new();
}

public sealed record UserIdentityDefinition(string Id, string Provider);

public sealed record OAuthClientDefinition(string ClientId, string ClientSecret, IReadOnlySet<string> Audiences, IReadOnlySet<string> Scopes);

/// <summary>A subscription with a key. Scope is <c>all</c>, <c>apis/&lt;name&gt;</c>, or <c>products/&lt;name&gt;</c>.</summary>
public sealed class SubscriptionDefinition
{
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string Key { get; set; } = string.Empty;
    public string? SecondaryKey { get; set; }
    public string Scope { get; set; } = "all";
    public string State { get; set; } = "active";
    public string? OwnerId { get; set; }

    /// <summary>Converts an ARM scope such as <c>/products/starter</c>, <c>/apis/orders</c>, or <c>/apis</c> to the short form.</summary>
    public static string NormalizeScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return "all";
        var s = scope.Trim();
        var idx = s.IndexOf("/products/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return "products/" + s[(idx + 10)..].Trim('/');
        idx = s.IndexOf("/apis/", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return "apis/" + s[(idx + 6)..].Trim('/');
        if (s.TrimEnd('/').EndsWith("/apis", StringComparison.OrdinalIgnoreCase) || s.Equals("all", StringComparison.OrdinalIgnoreCase)) return "all";
        return s.Trim('/');
    }
}

/// <summary>Compiles an APIM URL template such as <c>/orders/{id}/items/{*rest}</c> to a regex.</summary>
internal sealed class UrlTemplateMatcher
{
    private readonly Regex _regex;
    private readonly List<string> _parameterNames = new();

    public UrlTemplateMatcher(string template)
    {
        var path = template.Split('?', 2)[0];
        if (!path.StartsWith('/')) path = "/" + path;

        var pattern = new System.Text.StringBuilder("^");
        var literalLength = 0;
        var index = 0;
        foreach (Match m in Regex.Matches(path, @"\{(\*?)([^{}]+)\}|/\*$"))
        {
            var literal = path[index..m.Index];
            pattern.Append(Regex.Escape(literal));
            literalLength += literal.Replace("/", string.Empty).Length;

            if (m.Value == "/*")
            {
                pattern.Append("(?:/.*)?");
            }
            else
            {
                var group = "p" + _parameterNames.Count;
                _parameterNames.Add(m.Groups[2].Value);
                pattern.Append(m.Groups[1].Value == "*" ? $"(?<{group}>.*)" : $"(?<{group}>[^/]+)");
            }
            index = m.Index + m.Length;
        }
        var tail = path[index..];
        pattern.Append(Regex.Escape(tail.TrimEnd('/')));
        literalLength += tail.Replace("/", string.Empty).Length;
        pattern.Append("/?$");

        _regex = new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        Specificity = literalLength * 10 - _parameterNames.Count;
    }

    /// <summary>Higher is more specific: more literal text wins, then fewer parameters.</summary>
    public int Specificity { get; }

    public bool TryMatch(string path, out Dictionary<string, string> parameters)
    {
        parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var m = _regex.Match(path);
        if (!m.Success) return false;
        for (var i = 0; i < _parameterNames.Count; i++)
        {
            var g = m.Groups["p" + i];
            if (g.Success) parameters[_parameterNames[i]] = Uri.UnescapeDataString(g.Value);
        }
        return true;
    }
}
