using System.Xml.Linq;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Diagnostics;
using ApimLocal.Expressions;
using ApimLocal.Pipeline;

namespace ApimLocal.Policies;

public enum PolicySection
{
    Inbound,
    Backend,
    Outbound,
    OnError,
}

/// <summary>Base class for every policy statement.</summary>
public abstract class Policy
{
    protected Policy(XElement element, PolicyParseContext pc)
    {
        Name = element.Name.LocalName;
        Section = pc.Section;
        Source = element.Attribute(PolicyParseContext.SourceAttribute)?.Value ?? pc.DefaultSource;
    }

    public string Name { get; }
    public PolicySection Section { get; }
    public string Source { get; }

    /// <summary>True when the policy acts on the request (inbound and backend), false for the response.</summary>
    protected bool TargetsRequest => Section is PolicySection.Inbound or PolicySection.Backend;

    public abstract Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime);

    public override string ToString() => $"{Name} ({Source})";
}

/// <summary>Services and helpers that policies use at run time.</summary>
public sealed class PolicyRuntime
{
    private readonly RuntimeToggles _toggles;

    public PolicyRuntime(BackendForwarder forwarder, RateLimitStore rateLimits, OpenIdConfigurationCache openId,
        ValueCache valueCache, PolicyHttpClient httpClient, RuntimeToggles toggles, ILogger<PolicyRuntime> logger,
        ILoggerFactory loggerFactory)
    {
        EventHubLogger = loggerFactory.CreateLogger(LogToEventHubPolicy.LoggerCategory);
        _toggles = toggles;
        Forwarder = forwarder;
        RateLimits = rateLimits;
        OpenId = openId;
        ValueCache = valueCache;
        HttpClient = httpClient;
        Logger = logger;
    }

    public BackendForwarder Forwarder { get; }
    public RateLimitStore RateLimits { get; }
    public OpenIdConfigurationCache OpenId { get; }
    public ValueCache ValueCache { get; }
    public PolicyHttpClient HttpClient { get; }
    public ILogger Logger { get; }

    /// <summary>Where log-to-eventhub writes, so its records can be filtered or routed on their own.</summary>
    public ILogger EventHubLogger { get; }

    public async Task RunAsync(IReadOnlyList<Policy> policies, GatewayContext context)
    {
        foreach (var policy in policies)
        {
            if (context.Terminated) return;

            var section = policy.Section switch { PolicySection.OnError => "on-error", var s => s.ToString().ToLowerInvariant() };
            var started = context.Elapsed;
            var step = new TraceStep
            {
                Index = context.Record.Steps.Count,
                Depth = context.Depth,
                Section = section,
                Policy = policy.Name,
                Source = policy.Source,
                StartMs = started.TotalMilliseconds,
            };
            context.Record.Steps.Add(step);

            if (policy is NoOpPolicy noOp)
            {
                step.Status = "skipped";
                step.Note = noOp.Reason;
                continue;
            }
            if (_toggles.IsDisabled(policy.Name))
            {
                step.Status = "disabled";
                step.Note = "Turned off in the control surface.";
                continue;
            }

            var parentStep = context.CurrentStep;
            context.CurrentStep = step;
            context.Depth++;
            // One span per statement. Nested statements (choose, retry, wait) become child spans because
            // Activity.Current flows through their RunAsync calls.
            using var activity = GatewayTelemetry.Source.StartActivity(policy.Name);
            activity?.SetTag("apim_local.policy.name", policy.Name);
            activity?.SetTag("apim_local.policy.section", section);
            activity?.SetTag("apim_local.policy.source", policy.Source);
            var tags = new System.Diagnostics.TagList
            {
                { "apim_local.policy.name", policy.Name },
                { "apim_local.policy.section", section },
            };
            try
            {
                await policy.ExecuteAsync(context, this);
                if (context.Terminated && step.Note is null) step.Note = "Ended the pipeline.";
                if (context.Terminated) activity?.SetTag("apim_local.policy.ended_pipeline", true);
            }
            catch (Exception ex)
            {
                step.Status = "error";
                var reason = GatewayTelemetry.ErrorReason(ex);
                step.Note ??= ex is PolicyErrorException pe ? $"{pe.Reason}: {pe.Message}" : ex.Message;
                activity?.SetTag("apim_local.error.reason", reason);
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, reason);
                activity?.AddEvent(new System.Diagnostics.ActivityEvent("exception", tags: new System.Diagnostics.ActivityTagsCollection
                {
                    { "exception.type", ex.GetType().FullName },
                }));
                tags.Add("apim_local.error.reason", reason);
                GatewayTelemetry.PolicyErrors.Add(1, tags);
                throw;
            }
            finally
            {
                context.Depth--;
                context.CurrentStep = parentStep;
                step.DurationMs = Math.Round((context.Elapsed - started).TotalMilliseconds, 2);
                GatewayTelemetry.PolicyDuration.Record((context.Elapsed - started).TotalSeconds, tags);
            }
            context.Trace.Add($"{section}/{policy.Name} [{policy.Source}] {step.DurationMs:0.0}ms");
        }
    }
}

/// <summary>State used while turning policy XML into <see cref="Policy"/> objects.</summary>
public sealed class PolicyParseContext
{
    public const string SourceAttribute = "__source";

    public PolicyParseContext(ExpressionCompiler compiler, IReadOnlyDictionary<string, BackendDefinition> backends,
        List<CompiledExpression> expressions, List<string> warnings, string defaultSource, PolicySection section,
        IReadOnlySet<string>? disabledPolicies = null, List<string>? errors = null, bool strictValidation = false)
    {
        DisabledPolicies = disabledPolicies ?? new HashSet<string>();
        Compiler = compiler;
        Backends = backends;
        Expressions = expressions;
        Warnings = warnings;
        Errors = errors ?? new List<string>();
        StrictValidation = strictValidation;
        DefaultSource = defaultSource;
        Section = section;
    }

    public ExpressionCompiler Compiler { get; }
    public IReadOnlyDictionary<string, BackendDefinition> Backends { get; }
    public List<CompiledExpression> Expressions { get; }
    public List<string> Warnings { get; }
    public List<string> Errors { get; }
    public bool StrictValidation { get; }
    public string DefaultSource { get; }
    public PolicySection Section { get; }
    public IReadOnlySet<string> DisabledPolicies { get; }

    /// <summary>Every policy element name seen while parsing, for the control surface toggles.</summary>
    public HashSet<string> SeenPolicies { get; init; } = new(StringComparer.Ordinal);

    public PolicyParseContext WithSection(PolicySection section)
        => new(Compiler, Backends, Expressions, Warnings, DefaultSource, section, DisabledPolicies, Errors, StrictValidation) { SeenPolicies = SeenPolicies };

    public PolicyValue Value(string raw, XElement owner)
    {
        var source = owner.AncestorsAndSelf().Select(e => e.Attribute(SourceAttribute)?.Value).FirstOrDefault(s => s is not null) ?? DefaultSource;
        return PolicyValue.Parse(raw, Compiler, $"{source} > {Section.ToString().ToLowerInvariant()} > {owner.Name.LocalName}", Expressions);
    }

    public PolicyValue? Attribute(XElement element, string name)
        => element.Attribute(name) is { } a ? Value(a.Value, element) : null;

    public PolicyValue Required(XElement element, string name)
        => Attribute(element, name) ?? throw new PolicyParseException($"{element.Name.LocalName} requires the '{name}' attribute.");

    public PolicyValue? Element(XElement element, string name)
        => element.Element(name) is { } child ? Value(child.Value, child) : null;

    public void Warn(XElement element, string message)
        => Report(Warnings, element, message);

    public void Error(XElement element, string message)
        => Report(Errors, element, message);

    private void Report(List<string> diagnostics, XElement element, string message)
    {
        var source = element.AncestorsAndSelf().Select(e => e.Attribute(SourceAttribute)?.Value).FirstOrDefault(s => s is not null) ?? DefaultSource;
        var at = System.Text.RegularExpressions.Regex.Match(source, @"^(.*?)(?::(\d+))?$");
        diagnostics.Report(new ConfigDiagnostic
        {
            Code = "policy",
            File = at.Groups[1].Value,
            Line = at.Groups[2].Success ? int.Parse(at.Groups[2].Value) : null,
            Message = $"{element.Name.LocalName}: {message}",
            Text = $"{source} > {Section.ToString().ToLowerInvariant()} > {element.Name.LocalName}: {message}",
        });
    }
}

public sealed class PolicyParseException : Exception
{
    public PolicyParseException(string message) : base(message) { }
}

/// <summary>The four sections of a fully merged policy document for one operation.</summary>
public sealed class PolicyDocument
{
    public required IReadOnlyList<Policy> Inbound { get; init; }
    public required IReadOnlyList<Policy> Backend { get; init; }
    public required IReadOnlyList<Policy> Outbound { get; init; }
    public required IReadOnlyList<Policy> OnError { get; init; }
}

/// <summary>Maps policy element names to implementations.</summary>
public static class PolicyFactory
{
    /// <summary>Policies that parse but do nothing locally, because they depend on Azure-only infrastructure.</summary>
    private static readonly HashSet<string> NoOpPolicies = new(StringComparer.Ordinal)
    {
        "cache-lookup", "cache-store",
        "azure-openai-emit-token-metric", "llm-emit-token-metric",
        "azure-openai-token-limit", "llm-token-limit", "azure-openai-semantic-cache-lookup",
        "azure-openai-semantic-cache-store", "llm-semantic-cache-lookup", "llm-semantic-cache-store",
        "authentication-managed-identity", "limit-concurrency", "proxy",
    };

    public static IReadOnlyList<Policy> ParseList(IEnumerable<XElement> elements, PolicyParseContext pc)
        => elements.Select(e => Parse(e, pc)).ToList();

    public static Policy Parse(XElement element, PolicyParseContext pc)
    {
        pc.SeenPolicies.Add(element.Name.LocalName);
        if (pc.DisabledPolicies.Contains(element.Name.LocalName))
            return new NoOpPolicy(element, pc, null, "Turned off in apim-local.yaml (disabledPolicies).");

        try
        {
            return element.Name.LocalName switch
            {
                "set-header" => new SetHeaderPolicy(element, pc),
                "set-query-parameter" => new SetQueryParameterPolicy(element, pc),
                "set-body" => new SetBodyPolicy(element, pc),
                "find-and-replace" => new FindAndReplacePolicy(element, pc),
                "set-status" => new SetStatusPolicy(element, pc),
                "set-method" => new SetMethodPolicy(element, pc),
                "set-variable" => new SetVariablePolicy(element, pc),
                "rewrite-uri" => new RewriteUriPolicy(element, pc),
                "set-backend-service" => new SetBackendServicePolicy(element, pc),
                "choose" => new ChoosePolicy(element, pc),
                "return-response" => new ReturnResponsePolicy(element, pc),
                "mock-response" => new MockResponsePolicy(element, pc),
                "forward-request" => new ForwardRequestPolicy(element, pc),
                "trace" => new TracePolicy(element, pc),
                "emit-metric" => new EmitMetricPolicy(element, pc),
                "log-to-eventhub" => new LogToEventHubPolicy(element, pc),
                "check-header" => new CheckHeaderPolicy(element, pc),
                "validate-jwt" => new ValidateJwtPolicy(element, pc),
                "rate-limit" => new RateLimitPolicy(element, pc, byKey: false),
                "rate-limit-by-key" => new RateLimitPolicy(element, pc, byKey: true),
                "cors" => new CorsPolicy(element, pc),
                "ip-filter" => new IpFilterPolicy(element, pc),
                "send-request" => new SendRequestPolicy(element, pc),
                "cache-lookup-value" => new CacheLookupValuePolicy(element, pc),
                "cache-store-value" => new CacheStoreValuePolicy(element, pc),
                "cache-remove-value" => new CacheRemoveValuePolicy(element, pc),
                var name when NoOpPolicies.Contains(name) => new NoOpPolicy(element, pc, "isn't emulated locally and is skipped.", "Not emulated locally."),
                _ => new NoOpPolicy(element, pc, "isn't supported yet and is skipped.", "Not supported yet."),
            };
        }
        catch (PolicyParseException ex)
        {
            if (element.Name.LocalName is "send-request" or "cache-lookup-value" or "cache-store-value" or "cache-remove-value")
                throw new ConfigLoadException(new[] { $"{pc.DefaultSource}: {ex.Message}" });
            pc.Warn(element, ex.Message + " The policy is skipped.");
            return new NoOpPolicy(element, pc, null, ex.Message);
        }
    }
}

/// <summary>Placeholder for policies that aren't emulated. Logs a warning at load time.</summary>
public sealed class NoOpPolicy : Policy
{
    public NoOpPolicy(XElement element, PolicyParseContext pc, string? warning, string reason) : base(element, pc)
    {
        Reason = reason;
        if (warning is not null) pc.Warn(element, warning);
    }

    public string Reason { get; }

    public override Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime) => Task.CompletedTask;
}
