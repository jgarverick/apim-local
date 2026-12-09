using System.Text;
using System.Xml.Linq;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Expressions;
using Microsoft.Extensions.Caching.Memory;

namespace ApimLocal.Policies;

/// <summary>Local bounded, process-wide value cache. Entries expire after the policy duration.</summary>
public sealed class ValueCache : IDisposable
{
    internal sealed record Key(GatewaySnapshot Snapshot, string Value);
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 1024 });

    internal bool TryGet(Key key, out object? value) => _cache.TryGetValue(key, out value);
    internal void Set(Key key, object value, TimeSpan duration)
        => _cache.Set(key, value, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = duration });
    internal void Remove(Key key) => _cache.Remove(key);
    public void Dispose() => _cache.Dispose();
}

public abstract class ValueCachePolicy : Policy
{
    private readonly PolicyValue _key;

    protected ValueCachePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _key = pc.Required(element, "key");
        var type = element.Attribute("caching-type")?.Value ?? "prefer-external";
        if (type is not ("internal" or "prefer-external"))
            throw new PolicyParseException($"{Name}: caching-type '{type}' isn't supported locally.");
    }

    private protected async Task<ValueCache.Key> KeyAsync(GatewayContext context)
    {
        var key = await _key.EvaluateStringAsync(context);
        if (string.IsNullOrEmpty(key))
            throw new PolicyErrorException(Name, "InvalidCacheKey", "Cache key must not be empty.", 500);
        return new ValueCache.Key(context.Snapshot, key);
    }
}

public sealed class CacheLookupValuePolicy : ValueCachePolicy
{
    private readonly string _variable;
    private readonly PolicyValue? _default;

    public CacheLookupValuePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _variable = element.Attribute("variable-name")?.Value ?? throw new PolicyParseException("cache-lookup-value requires variable-name.");
        if (string.IsNullOrWhiteSpace(_variable)) throw new PolicyParseException("cache-lookup-value requires a nonempty variable-name.");
        _default = pc.Attribute(element, "default-value");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var key = await KeyAsync(context);
        if (runtime.ValueCache.TryGet(key, out var value)) context.Variables.Set(_variable, value);
        else if (_default is not null) context.Variables.Set(_variable, await _default.EvaluateAsync(context));
    }
}

public sealed class CacheStoreValuePolicy : ValueCachePolicy
{
    private readonly PolicyValue _value;
    private readonly PolicyValue _duration;

    public CacheStoreValuePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _value = pc.Required(element, "value");
        _duration = pc.Required(element, "duration");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var key = await KeyAsync(context);
        var value = await _value.EvaluateAsync(context);
        var duration = await _duration.EvaluateIntAsync(context, 0);
        if (value is null || duration <= 0)
            throw new PolicyErrorException(Name, "InvalidCacheEntry", "Cache value must not be null and duration must be positive.", 500);
        runtime.ValueCache.Set(key, value, TimeSpan.FromSeconds(duration));
    }
}

public sealed class CacheRemoveValuePolicy : ValueCachePolicy
{
    public CacheRemoveValuePolicy(XElement element, PolicyParseContext pc) : base(element, pc) { }
    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
        => runtime.ValueCache.Remove(await KeyAsync(context));
}

/// <summary>A shared HTTP client for send-request. Redirects and cookies are disabled.</summary>
public sealed class PolicyHttpClient : IDisposable
{
    public HttpClient Client { get; } = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public void Dispose() => Client.Dispose();
}

public sealed class SendRequestPolicy : Policy
{
    private readonly PolicyValue _mode;
    private readonly PolicyValue _variable;
    private readonly PolicyValue _timeout;
    private readonly bool _ignoreError;
    private readonly PolicyValue? _url;
    private readonly PolicyValue? _method;
    private readonly PolicyValue? _body;
    private readonly List<(PolicyValue Name, string Action, IReadOnlyList<PolicyValue> Values)> _headers = new();

    public SendRequestPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _mode = pc.Attribute(element, "mode") ?? PolicyValue.Literal("new");
        _variable = pc.Required(element, "response-variable-name");
        _timeout = pc.Attribute(element, "timeout") ?? PolicyValue.Literal("60");
        var ignore = element.Attribute("ignore-error")?.Value ?? "false";
        if (!bool.TryParse(ignore, out _ignoreError)) throw new PolicyParseException("send-request: ignore-error must be true or false.");
        _url = pc.Element(element, "set-url");
        _method = pc.Element(element, "set-method");
        if (element.Element("set-body") is { } body)
        {
            if (body.Attribute("template") is not null)
                throw new PolicyParseException("send-request: body templates aren't supported locally.");
            _body = body.HasElements
                ? PolicyValue.Literal(string.Concat(body.Nodes().Select(n => n.ToString())))
                : pc.Value(body.Value, body);
        }
        foreach (var child in element.Elements())
        {
            if (child.Name.LocalName is "set-url" or "set-method" or "set-body") continue;
            if (child.Name.LocalName != "set-header")
                throw new PolicyParseException($"send-request: child '{child.Name.LocalName}' isn't supported locally.");
            _headers.Add((pc.Required(child, "name"), child.Attribute("exists-action")?.Value ?? "override",
                child.Elements("value").Select(v => pc.Value(v.Value, v)).ToList()));
        }
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var mode = await _mode.EvaluateStringAsync(context);
        var variable = await _variable.EvaluateStringAsync(context);
        var seconds = await _timeout.EvaluateIntAsync(context, 0);
        if (mode is not ("new" or "copy") || string.IsNullOrWhiteSpace(variable) || seconds <= 0)
            throw new PolicyErrorException(Name, "InvalidRequest", "send-request requires a valid mode, response variable, and positive timeout.", 500);
        var url = _url is null ? (mode == "copy" ? context.Request.Url.ToString() : null) : await _url.EvaluateStringAsync(context);
        var method = _method is null ? (mode == "copy" ? context.Request.Method : null) : await _method.EvaluateStringAsync(context);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(method))
            throw new PolicyErrorException(Name, "InvalidRequest", "send-request requires an HTTP(S) URL and method.", 500);

        var headers = mode == "copy" ? context.Request.Headers.Clone() : new HeaderCollection();
        foreach (var header in _headers)
        {
            var name = await header.Name.EvaluateStringAsync(context);
            if (string.IsNullOrWhiteSpace(name)) throw new PolicyErrorException(Name, "InvalidRequest", "Header name must not be empty.", 500);
            await MultiValueSetter.ApplyAsync(headers, name, header.Action, header.Values, context);
        }
        var body = _body is not null
            ? await _body.EvaluateAsync(context)
            : mode == "copy" && Section != PolicySection.Outbound ? context.Request.Body.Raw : null;
        var bytes = body is byte[] data ? data : body is null ? null : Encoding.UTF8.GetBytes(PolicyValue.ToText(body) ?? string.Empty);

        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (bytes is not null || headers.Keys.Any(k => k.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)))
                request.Content = new ByteArrayContent(bytes ?? Array.Empty<byte>());
            foreach (var (name, values) in headers)
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
                if (!request.Headers.TryAddWithoutValidation(name, values) &&
                    (request.Content is null || !request.Content.Headers.TryAddWithoutValidation(name, values)))
                    throw new PolicyErrorException(Name, "InvalidRequest", $"Could not set request header '{name}'.", 500);
            }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
            cancel.CancelAfter(TimeSpan.FromSeconds(seconds));
            using var response = await runtime.HttpClient.Client.SendAsync(request, cancel.Token);
            var result = new GatewayResponse { StatusCode = (int)response.StatusCode, StatusReason = response.ReasonPhrase };
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
                result.Headers.Set(name, values.ToArray());
            result.Body.Replace(await response.Content.ReadAsByteArrayAsync(cancel.Token));
            context.Variables.Set(variable, result);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (_ignoreError) { context.Variables.SetNull(variable); return; }
            throw new PolicyErrorException(Name, "RequestFailed", "send-request failed or timed out.", 502, inner: ex);
        }
    }
}
