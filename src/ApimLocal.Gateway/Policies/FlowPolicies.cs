using System.Xml.Linq;
using ApimLocal.Context;
using ApimLocal.Expressions;

namespace ApimLocal.Policies;

/// <summary><c>choose</c> with <c>when</c> and <c>otherwise</c>.</summary>
public sealed class ChoosePolicy : Policy
{
    private readonly List<(PolicyValue Condition, IReadOnlyList<Policy> Policies)> _whens = new();
    private readonly IReadOnlyList<Policy> _otherwise;

    public ChoosePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        foreach (var when in element.Elements("when"))
        {
            var condition = pc.Attribute(when, "condition") ?? throw new PolicyParseException("when requires the 'condition' attribute.");
            _whens.Add((condition, PolicyFactory.ParseList(when.Elements(), pc)));
        }

        _otherwise = element.Element("otherwise") is { } otherwise
            ? PolicyFactory.ParseList(otherwise.Elements(), pc)
            : Array.Empty<Policy>();
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        foreach (var (condition, policies) in _whens)
        {
            if (await condition.EvaluateBoolAsync(context))
            {
                await runtime.RunAsync(policies, context);
                return;
            }
        }
        await runtime.RunAsync(_otherwise, context);
    }
}

/// <summary><c>return-response</c>: builds a new response from its children and ends the pipeline.</summary>
public sealed class ReturnResponsePolicy : Policy
{
    private readonly IReadOnlyList<Policy> _children;

    public ReturnResponsePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        if (element.Attribute("response-variable-name") is not null)
            pc.Warn(element, "response-variable-name isn't supported; a new response is built from child policies.");

        // Child set-header/set-body policies act on the response regardless of the enclosing section.
        _children = PolicyFactory.ParseList(element.Elements(), pc.WithSection(PolicySection.Outbound));
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        context.Response = new GatewayResponse();
        await runtime.RunAsync(_children, context);
        context.Terminated = true;
    }
}

/// <summary><c>mock-response</c>: returns the example defined for the operation in api.json.</summary>
public sealed class MockResponsePolicy : Policy
{
    private readonly int _statusCode;
    private readonly string _contentType;

    public MockResponsePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _statusCode = int.TryParse(element.Attribute("status-code")?.Value, out var code) ? code : 200;
        _contentType = element.Attribute("content-type")?.Value ?? "application/json";
    }

    public override Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var response = new GatewayResponse { StatusCode = _statusCode };
        var examples = context.OperationDefinition.MockResponses;
        if (examples is not null && examples.TryGetValue(_statusCode.ToString(), out var example) && example.Example is not null)
        {
            response.Headers.Set("Content-Type", example.ContentType ?? _contentType);
            response.Body.Replace(System.Text.Encoding.UTF8.GetBytes(example.Example.ToString(Newtonsoft.Json.Formatting.Indented)));
        }
        context.Response = response;
        context.Terminated = true;
        return Task.CompletedTask;
    }
}

/// <summary><c>forward-request</c>: sends the request to the backend through YARP.</summary>
public sealed class ForwardRequestPolicy : Policy
{
    private readonly TimeSpan _timeout;

    public ForwardRequestPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _timeout = TimeSpan.FromSeconds(int.TryParse(element.Attribute("timeout")?.Value, out var seconds) ? seconds : 300);
    }

    public override Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
        => runtime.Forwarder.ForwardAsync(context, _timeout);
}

/// <summary><c>trace</c>: writes the message to the gateway log.</summary>
public sealed class TracePolicy : Policy
{
    private readonly string _source;
    private readonly string _severity;
    private readonly PolicyValue? _message;

    public TracePolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _source = element.Attribute("source")?.Value ?? "trace";
        _severity = element.Attribute("severity")?.Value ?? "verbose";
        _message = pc.Element(element, "message") ?? (element.HasElements ? null : pc.Value(element.Value, element));
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var message = _message is null ? string.Empty : await _message.EvaluateStringAsync(context);
        var level = _severity.ToLowerInvariant() switch
        {
            "error" => LogLevel.Error,
            "information" => LogLevel.Information,
            _ => LogLevel.Debug,
        };
        runtime.Logger.Log(level, "[trace:{Source}] {RequestId} {Message}", _source, context.RequestId, message);
        context.Trace.Add($"trace[{_source}]: {message}");
        if (context.CurrentStep is { } step) step.Note = $"[{_source}] {message}";
    }
}

/// <summary><c>cors</c>: answers preflight requests and adds CORS headers to responses.</summary>
public sealed class CorsPolicy : Policy
{
    private readonly HashSet<string> _origins;
    private readonly string[] _methods;
    private readonly string[] _headers;
    private readonly string[] _exposeHeaders;
    private readonly bool _allowCredentials;
    private readonly string? _maxAge;

    public CorsPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _origins = element.Element("allowed-origins")?.Elements("origin").Select(o => o.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
        _methods = element.Element("allowed-methods")?.Elements("method").Select(m => m.Value.Trim()).ToArray() ?? new[] { "GET", "POST" };
        _headers = element.Element("allowed-headers")?.Elements("header").Select(h => h.Value.Trim()).ToArray() ?? Array.Empty<string>();
        _exposeHeaders = element.Element("expose-headers")?.Elements("header").Select(h => h.Value.Trim()).ToArray() ?? Array.Empty<string>();
        _allowCredentials = string.Equals(element.Attribute("allow-credentials")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        _maxAge = element.Element("allowed-methods")?.Attribute("preflight-result-max-age")?.Value;
    }

    public override Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var origin = context.Request.Headers.GetValueOrDefault("Origin");
        if (origin is null) return Task.CompletedTask;

        var allowed = _origins.Contains("*") || _origins.Contains(origin);
        var isPreflight = context.Request.Method == "OPTIONS" && context.Request.Headers.ContainsKey("Access-Control-Request-Method");

        if (isPreflight)
        {
            var response = new GatewayResponse { StatusCode = 200 };
            if (allowed)
            {
                response.Headers.Set("Access-Control-Allow-Origin", AllowOriginValue(origin));
                response.Headers.Set("Access-Control-Allow-Methods", string.Join(",", _methods));
                var requested = context.Request.Headers.GetValueOrDefault("Access-Control-Request-Headers");
                var allowHeaders = _headers.Contains("*") ? requested : string.Join(",", _headers);
                if (!string.IsNullOrEmpty(allowHeaders)) response.Headers.Set("Access-Control-Allow-Headers", allowHeaders);
                if (_allowCredentials) response.Headers.Set("Access-Control-Allow-Credentials", "true");
                if (_maxAge is not null) response.Headers.Set("Access-Control-Max-Age", _maxAge);
            }
            context.Response = response;
            context.Terminated = true;
            return Task.CompletedTask;
        }

        if (allowed)
        {
            context.AfterResponse.Add(c =>
            {
                c.Response.Headers.Set("Access-Control-Allow-Origin", AllowOriginValue(origin));
                if (_allowCredentials) c.Response.Headers.Set("Access-Control-Allow-Credentials", "true");
                if (_exposeHeaders.Length > 0) c.Response.Headers.Set("Access-Control-Expose-Headers", string.Join(",", _exposeHeaders));
                return Task.CompletedTask;
            });
        }
        return Task.CompletedTask;
    }

    private string AllowOriginValue(string origin) => _origins.Contains("*") && !_allowCredentials ? "*" : origin;
}
