using System.Diagnostics;
using System.Text;
using ApimLocal.Configuration;
using ApimLocal.Diagnostics;

namespace ApimLocal.Context;

/// <summary>
/// The object exposed to policy expressions as <c>context</c>. Public members mirror the
/// APIM <c>IProxyRequestContext</c> surface; internal members are gateway state that
/// expressions can't see.
/// </summary>
public sealed class GatewayContext
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    internal GatewayContext(HttpContext httpContext, GatewayRequest request, ApiDefinition api, OperationDefinition operation, GatewaySnapshot snapshot)
    {
        HttpContext = httpContext;
        Request = request;
        Api = new ApiInfo(api);
        Operation = new OperationInfo(operation);
        ApiDefinition = api;
        OperationDefinition = operation;
        Snapshot = snapshot;
        BackendBaseUrl = api.ServiceUrl ?? string.Empty;
    }

    public Guid RequestId { get; } = Guid.NewGuid();
    public DateTime Timestamp { get; } = DateTime.UtcNow;
    public TimeSpan Elapsed => _stopwatch.Elapsed;
    public GatewayRequest Request { get; }
    public GatewayResponse Response { get; internal set; } = new();
    public VariableCollection Variables { get; } = new();
    public ApiInfo Api { get; }
    public OperationInfo Operation { get; }
    public SubscriptionInfo? Subscription { get; internal set; }
    public UserInfo? User { get; internal set; }
    public ProductInfo? Product { get; internal set; }
    public DeploymentInfo Deployment { get; } = new();
    public LastErrorInfo? LastError { get; internal set; }
    public bool Tracing => true;

    // ---- Gateway-internal state (not visible to expressions) ----
    internal HttpContext HttpContext { get; }
    internal ApiDefinition ApiDefinition { get; }
    internal OperationDefinition OperationDefinition { get; }
    internal GatewaySnapshot Snapshot { get; }
    internal string BackendBaseUrl { get; set; }
    internal string BackendRelativePath { get; set; } = "/";
    internal BackendDefinition? SelectedBackend { get; set; }
    internal bool Terminated { get; set; }
    internal List<Func<GatewayContext, Task>> AfterResponse { get; } = new();
    internal List<string> Trace { get; } = new();
    internal RequestRecord Record { get; set; } = new();
    internal int Depth { get; set; }
    internal TraceStep? CurrentStep { get; set; }

    internal Uri BuildBackendUri()
    {
        if (string.IsNullOrWhiteSpace(BackendBaseUrl))
            throw new PolicyErrorException("forward-request", "BackendNotConfigured",
                "No backend is configured. Set serviceUrl on the API or use set-backend-service.", 500);

        var baseUrl = BackendBaseUrl.TrimEnd('/');
        var path = BackendRelativePath.StartsWith('/') ? BackendRelativePath : "/" + BackendRelativePath;
        if (path == "/") path = string.Empty;
        return new Uri(baseUrl + path + Request.Url.QueryString);
    }
}

/// <summary>Mirrors APIM <c>IUrl</c>.</summary>
public sealed class GatewayUrl
{
    public string Scheme { get; internal set; } = "http";
    public string Host { get; internal set; } = "localhost";
    public int Port { get; internal set; } = 80;
    public string Path { get; internal set; } = "/";
    public HeaderCollection Query { get; internal set; } = new();

    public string QueryString
    {
        get
        {
            if (Query.Count == 0) return string.Empty;
            var sb = new StringBuilder("?");
            foreach (var (key, values) in Query)
            {
                foreach (var value in values.Length == 0 ? new[] { string.Empty } : values)
                {
                    if (sb.Length > 1) sb.Append('&');
                    sb.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
                }
            }
            return sb.ToString();
        }
    }

    public override string ToString()
    {
        var isDefaultPort = (Scheme == "http" && Port == 80) || (Scheme == "https" && Port == 443);
        return $"{Scheme}://{Host}{(isDefaultPort ? string.Empty : ":" + Port)}{Path}{QueryString}";
    }

    internal static GatewayUrl FromRequest(HttpRequest request)
    {
        var query = new HeaderCollection();
        foreach (var (key, values) in request.Query) query.Set(key, values.Select(v => v ?? string.Empty).ToArray());
        return new GatewayUrl
        {
            Scheme = request.Scheme,
            Host = request.Host.Host,
            Port = request.Host.Port ?? (request.IsHttps ? 443 : 80),
            Path = request.Path.HasValue ? request.Path.Value! : "/",
            Query = query,
        };
    }

    internal GatewayUrl Clone() => new()
    {
        Scheme = Scheme, Host = Host, Port = Port, Path = Path, Query = Query.Clone(),
    };
}

/// <summary>Mirrors APIM <c>IRequest</c>.</summary>
public sealed class GatewayRequest
{
    internal GatewayRequest(string method, GatewayUrl url, HeaderCollection headers, byte[] body, string ipAddress, ParameterCollection matched)
    {
        Method = method;
        Url = url;
        OriginalUrl = url.Clone();
        Headers = headers;
        Body = new MessageBody(body);
        IpAddress = ipAddress;
        MatchedParameters = matched;
    }

    public string Method { get; internal set; }
    public GatewayUrl Url { get; }
    public GatewayUrl OriginalUrl { get; }
    public HeaderCollection Headers { get; }
    public MessageBody Body { get; }
    public string IpAddress { get; }
    public ParameterCollection MatchedParameters { get; }
}

/// <summary>Mirrors APIM <c>IResponse</c>.</summary>
public interface IResponse
{
    int StatusCode { get; }
    string? StatusReason { get; }
    HeaderCollection Headers { get; }
    MessageBody Body { get; }
}

public sealed class GatewayResponse : IResponse
{
    public int StatusCode { get; internal set; } = 200;
    public string? StatusReason { get; internal set; }
    public HeaderCollection Headers { get; } = new();
    public MessageBody Body { get; } = new(null);
}

public sealed class ApiInfo
{
    internal ApiInfo(ApiDefinition api)
    {
        Id = api.Name;
        Name = api.DisplayName ?? api.Name;
        Path = api.Path;
        ServiceUrl = api.ServiceUrl;
        Version = api.Version;
        Revision = api.Revision;
        IsCurrentRevision = api.IsCurrent;
        SubscriptionKeyParameterNames = new SubscriptionKeyParameterNames(api.SubscriptionKeyHeaderName, api.SubscriptionKeyQueryName);
    }

    public string Id { get; }
    public string Name { get; }
    public string Path { get; }
    public string? ServiceUrl { get; }
    public string? Version { get; }
    public string Revision { get; }
    public bool IsCurrentRevision { get; }
    public IEnumerable<string> Protocols { get; } = new[] { "http", "https" };
    public SubscriptionKeyParameterNames SubscriptionKeyParameterNames { get; }
}

public sealed record SubscriptionKeyParameterNames(string Header, string Query);

public sealed class OperationInfo
{
    internal OperationInfo(OperationDefinition op)
    {
        Id = op.Id;
        Name = op.DisplayName ?? op.Id;
        Method = op.Method;
        UrlTemplate = op.UrlTemplate;
    }

    public string Id { get; }
    public string Name { get; }
    public string Method { get; }
    public string UrlTemplate { get; }
}

public sealed class SubscriptionInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Key { get; init; } = string.Empty;
    public string PrimaryKey { get; init; } = string.Empty;
    public string? SecondaryKey { get; init; }
    public DateTime CreatedDate { get; init; } = DateTime.UtcNow;
    public DateTime? StartDate { get; init; }
    public DateTime? EndDate { get; init; }
}

public sealed class UserInfo
{
    public string Id { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string? Note { get; init; }
    public DateTime RegistrationDate { get; init; }
    public IReadOnlyList<GroupInfo> Groups { get; init; } = Array.Empty<GroupInfo>();
    public IReadOnlyList<UserIdentityInfo> Identities { get; init; } = Array.Empty<UserIdentityInfo>();
}

public sealed record GroupInfo(string Id, string Name);
public sealed record UserIdentityInfo(string Id, string Provider);

public sealed class ProductInfo
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
}

public sealed class DeploymentInfo
{
    public string Region => "local";
    public string ServiceName => "apim-local";
    public string ServiceId => "apim-local";
    public string GatewayId => "local";
}

/// <summary>Mirrors APIM <c>context.LastError</c>.</summary>
public sealed class LastErrorInfo
{
    public string Source { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string Scope { get; init; } = string.Empty;
    public string Section { get; init; } = string.Empty;
    public string Path { get; init; } = string.Empty;
    public string PolicyId { get; init; } = string.Empty;
}

/// <summary>
/// A policy failure that APIM would surface through the on-error section, such as a failed
/// validate-jwt or an exceeded rate limit.
/// </summary>
public sealed class PolicyErrorException : Exception
{
    public PolicyErrorException(string source, string reason, string message, int statusCode,
        IDictionary<string, string>? headers = null, Exception? inner = null)
        : base(message, inner)
    {
        Source = source;
        Reason = reason;
        StatusCode = statusCode;
        ResponseHeaders = headers ?? new Dictionary<string, string>();
    }

    public new string Source { get; }
    public string Reason { get; }
    public int StatusCode { get; }
    public IDictionary<string, string> ResponseHeaders { get; }
}
