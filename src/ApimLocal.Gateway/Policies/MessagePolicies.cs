using System.Text;
using System.Xml.Linq;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Expressions;

namespace ApimLocal.Policies;

/// <summary><c>set-header</c>: acts on the request in inbound/backend and on the response in outbound/on-error.</summary>
public sealed class SetHeaderPolicy : Policy
{
    private readonly PolicyValue _name;
    private readonly string _action;
    private readonly IReadOnlyList<PolicyValue> _values;

    public SetHeaderPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _name = pc.Required(element, "name");
        _action = element.Attribute("exists-action")?.Value ?? "override";
        _values = element.Elements("value").Select(v => pc.Value(v.Value, v)).ToList();
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var headers = TargetsRequest ? context.Request.Headers : context.Response.Headers;
        var name = await _name.EvaluateStringAsync(context) ?? string.Empty;
        await MultiValueSetter.ApplyAsync(headers, name, _action, _values, context);
    }
}

/// <summary><c>set-query-parameter</c>.</summary>
public sealed class SetQueryParameterPolicy : Policy
{
    private readonly PolicyValue _name;
    private readonly string _action;
    private readonly IReadOnlyList<PolicyValue> _values;

    public SetQueryParameterPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _name = pc.Required(element, "name");
        _action = element.Attribute("exists-action")?.Value ?? "override";
        _values = element.Elements("value").Select(v => pc.Value(v.Value, v)).ToList();
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var name = await _name.EvaluateStringAsync(context) ?? string.Empty;
        await MultiValueSetter.ApplyAsync(context.Request.Url.Query, name, _action, _values, context);
    }
}

internal static class MultiValueSetter
{
    public static async Task ApplyAsync(HeaderCollection target, string name, string action, IReadOnlyList<PolicyValue> values, GatewayContext context)
    {
        if (string.Equals(action, "delete", StringComparison.OrdinalIgnoreCase))
        {
            target.Remove(name);
            return;
        }

        // Like APIM, a value that evaluates to null isn't added.
        var evaluated = new List<string>();
        foreach (var value in values)
        {
            var text = await value.EvaluateStringAsync(context);
            if (text is not null) evaluated.Add(text);
        }

        switch (action.ToLowerInvariant())
        {
            case "skip":
                if (!target.ContainsKey(name) && evaluated.Count > 0) target.Set(name, evaluated.ToArray());
                break;
            case "append":
                if (evaluated.Count > 0) target.Append(name, evaluated.ToArray());
                break;
            default: // override
                if (evaluated.Count > 0) target.Set(name, evaluated.ToArray());
                else target.Remove(name);
                break;
        }
    }
}

/// <summary><c>set-body</c>. Liquid templates aren't supported; the template text is used as a literal.</summary>
public sealed class SetBodyPolicy : Policy
{
    private readonly PolicyValue _value;

    public SetBodyPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        if (element.Attribute("template")?.Value is { } template)
            pc.Warn(element, $"template=\"{template}\" isn't supported; the body is sent as literal text.");

        // A literal XML body is kept as markup rather than flattened to text.
        _value = element.HasElements
            ? PolicyValue.Literal(string.Concat(element.Nodes().Select(n => n.ToString())))
            : pc.Value(element.Value, element);
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var result = await _value.EvaluateAsync(context);
        var bytes = result is byte[] raw ? raw : Encoding.UTF8.GetBytes(PolicyValue.ToText(result) ?? string.Empty);
        var body = TargetsRequest ? context.Request.Body : context.Response.Body;
        body.Replace(bytes);
    }
}

/// <summary><c>set-status</c>.</summary>
public sealed class SetStatusPolicy : Policy
{
    private readonly PolicyValue _code;
    private readonly PolicyValue? _reason;

    public SetStatusPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _code = pc.Required(element, "code");
        _reason = pc.Attribute(element, "reason");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        context.Response.StatusCode = await _code.EvaluateIntAsync(context, 200);
        context.Response.StatusReason = _reason is null ? null : await _reason.EvaluateStringAsync(context);
    }
}

/// <summary><c>set-method</c>.</summary>
public sealed class SetMethodPolicy : Policy
{
    private readonly PolicyValue _method;

    public SetMethodPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
        => _method = pc.Value(element.Value, element);

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
        => context.Request.Method = (await _method.EvaluateStringAsync(context) ?? "GET").Trim().ToUpperInvariant();
}

/// <summary><c>set-variable</c>. Expression results keep their type; literals are strings.</summary>
public sealed class SetVariablePolicy : Policy
{
    private readonly string _name;
    private readonly PolicyValue _value;

    public SetVariablePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _name = element.Attribute("name")?.Value ?? throw new PolicyParseException("set-variable requires the 'name' attribute.");
        _value = pc.Required(element, "value");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
        => context.Variables.Set(_name, await _value.EvaluateAsync(context));
}

/// <summary>
/// <c>rewrite-uri</c>. Changes the backend path (relative to the backend base URL) and query string.
/// <c>{param}</c> placeholders resolve from template parameters, then from query parameters.
/// </summary>
public sealed class RewriteUriPolicy : Policy
{
    private readonly PolicyValue _template;
    private readonly bool _copyUnmatchedParams;

    public RewriteUriPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _template = pc.Required(element, "template");
        _copyUnmatchedParams = !string.Equals(element.Attribute("copy-unmatched-params")?.Value, "false", StringComparison.OrdinalIgnoreCase);
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var template = await _template.EvaluateStringAsync(context) ?? "/";
        var usedParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var originalQuery = context.Request.Url.Query.Clone();

        var resolved = System.Text.RegularExpressions.Regex.Replace(template, @"\{\*?([A-Za-z0-9_\-]+)\}", m =>
        {
            var name = m.Groups[1].Value;
            usedParams.Add(name);
            if (context.Request.MatchedParameters.TryGetValue(name, out var value)) return Uri.EscapeDataString(value);
            return originalQuery.GetValueOrDefault(name) is { } queryValue ? Uri.EscapeDataString(queryValue) : string.Empty;
        });

        var parts = resolved.Split('?', 2);
        context.BackendRelativePath = parts[0].StartsWith('/') ? parts[0] : "/" + parts[0];

        var newQuery = new HeaderCollection();
        if (parts.Length > 1)
        {
            foreach (var pair in parts[1].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                newQuery.Append(Uri.UnescapeDataString(kv[0]), kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : string.Empty);
            }
        }

        if (_copyUnmatchedParams)
        {
            foreach (var (key, values) in originalQuery)
            {
                if (!newQuery.ContainsKey(key) && !usedParams.Contains(key)) newQuery.Set(key, values);
            }
        }

        context.Request.Url.Query = newQuery;
    }
}

/// <summary><c>set-backend-service</c> with <c>base-url</c> or <c>backend-id</c>.</summary>
public sealed class SetBackendServicePolicy : Policy
{
    private readonly PolicyValue? _baseUrl;
    private readonly PolicyValue? _backendId;
    private readonly IReadOnlyDictionary<string, BackendDefinition> _backends;

    public SetBackendServicePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _baseUrl = pc.Attribute(element, "base-url");
        _backendId = pc.Attribute(element, "backend-id");
        _backends = pc.Backends;

        if (_baseUrl is null && _backendId is null)
            throw new PolicyParseException("set-backend-service requires 'base-url' or 'backend-id'.");
        if (_backendId is { IsExpression: false } id && !_backends.ContainsKey(id.ToString()))
        {
            var message = $"backend-id '{id}' isn't defined in backends.json.";
            if (pc.StrictValidation) pc.Error(element, message);
            else pc.Warn(element, message);
        }
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        if (_baseUrl is not null)
        {
            context.BackendBaseUrl = await _baseUrl.EvaluateStringAsync(context) ?? string.Empty;
            context.SelectedBackend = null;
            return;
        }

        var id = await _backendId!.EvaluateStringAsync(context) ?? string.Empty;
        if (!_backends.TryGetValue(id, out var backend))
            throw new PolicyErrorException("set-backend-service", "BackendNotFound", $"Backend '{id}' isn't defined in backends.json.", 500);
        context.BackendBaseUrl = backend.Url;
        context.SelectedBackend = backend;
    }
}

/// <summary><c>find-and-replace</c>: replaces text in the request or response body.</summary>
public sealed class FindAndReplacePolicy : Policy
{
    private readonly PolicyValue _from;
    private readonly PolicyValue _to;

    public FindAndReplacePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _from = pc.Required(element, "from");
        _to = pc.Attribute(element, "to") ?? PolicyValue.Literal(string.Empty);
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var from = await _from.EvaluateStringAsync(context);
        if (string.IsNullOrEmpty(from)) return;
        var to = await _to.EvaluateStringAsync(context) ?? string.Empty;

        var body = TargetsRequest ? context.Request.Body : context.Response.Body;
        var text = Encoding.UTF8.GetString(body.Raw);
        body.Replace(Encoding.UTF8.GetBytes(text.Replace(from, to, StringComparison.Ordinal)));
    }
}
