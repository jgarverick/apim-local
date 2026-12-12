using System.Text;
using ApimLocal.Configuration;
using ApimLocal.Context;
using ApimLocal.Diagnostics;
using Microsoft.AspNetCore.Http.Extensions;
using ApimLocal.Policies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Pipeline;

/// <summary>
/// Runs one request through the APIM pipeline:
/// route → subscription check → inbound → backend (forward-request) → outbound, with on-error
/// taking over when any section fails. The response is written to the client only at the end.
/// </summary>
public sealed class GatewayPipeline
{
    private static readonly HashSet<string> SkippedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Transfer-Encoding", "Connection", "Keep-Alive",
    };

    public const string RequestIdHeader = "x-apim-local-request-id";

    private readonly ConfigStore _store;
    private readonly PolicyRuntime _runtime;
    private readonly RequestLog _log;
    private readonly GatewayOptions _options;
    private readonly ILogger<GatewayPipeline> _logger;

    public GatewayPipeline(ConfigStore store, PolicyRuntime runtime, RequestLog log, IOptions<GatewayOptions> options, ILogger<GatewayPipeline> logger)
    {
        _store = store;
        _runtime = runtime;
        _log = log;
        _options = options.Value;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext http)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var method = http.Request.Method.ToUpperInvariant();
        var path = http.Request.Path.HasValue ? http.Request.Path.Value! : "/";
        var logMethod = method.Replace("\r", string.Empty).Replace("\n", string.Empty);
        var logPath = path.Replace("\r", string.Empty).Replace("\n", string.Empty);
        var record = new RequestRecord
        {
            Method = method,
            Path = path,
            Query = http.Request.QueryString.HasValue ? http.Request.QueryString.Value : null,
        };

        var snapshot = _store.Current;
        if (snapshot == GatewaySnapshot.Empty && _store.LoadErrors.Count > 0)
        {
            await RejectAsync(http, record, started, 503, "The gateway configuration failed to load. Fix the errors and save to reload.",
                "Configuration failed to load", _store.LoadErrors);
            return;
        }

        var (api, match) = snapshot.Match(method, path,
            name => http.Request.Headers.TryGetValue(name, out var h) ? h.ToString() : null,
            name => http.Request.Query.TryGetValue(name, out var q) ? q.ToString() : null);

        if (match is null)
        {
            record.ApiId = api?.Id;
            var what = api is null ? "No API matched the path" : $"No operation in {api.Id} matched the method and path";
            _logger.LogInformation("{Method} {Path} → 404 ({What})", logMethod, logPath, what);
            await RejectAsync(http, record, started, 404, "Resource not found", what);
            return;
        }

        var context = await CreateContextAsync(http, method, path, match, snapshot);
        context.Record = record;
        record.ApiId = match.Api.Id;
        record.OperationId = match.Operation.Id;
        record.ClientRequest = HttpSnapshot.Create(context.Request.Headers, context.Request.Body.Raw, method, context.Request.OriginalUrl.ToString());

        if (!ResolveSubscription(context, snapshot))
        {
            var hasKey = context.Request.OriginalUrl.Query.ContainsKey(match.Api.SubscriptionKeyQueryName)
                || http.Request.Headers.ContainsKey(match.Api.SubscriptionKeyHeaderName);
            var message = hasKey
                ? "Access denied due to invalid subscription key. Make sure to provide a valid key for an active subscription."
                : "Access denied due to missing subscription key. Make sure to include subscription key when making requests to an API.";
            var outcome = hasKey ? "Invalid subscription key" : "Missing subscription key";
            _logger.LogInformation("{Method} {Path} → 401 ({Reason})", logMethod, logPath, outcome);
            await RejectAsync(http, record, started, 401, message, outcome);
            return;
        }

        record.ProductId = context.Product?.Id;
        record.Subscription = context.Subscription?.Id;

        var document = snapshot.Policies[(match.Api.Id, match.Operation.Id, context.Product?.Id ?? string.Empty)];
        TagRequest(System.Diagnostics.Activity.Current, context);
        var section = "inbound";
        try
        {
            await RunSectionAsync("inbound", document.Inbound, context);
            section = "backend";
            if (!context.Terminated) await RunSectionAsync("backend", document.Backend, context);
            section = "outbound";
            if (!context.Terminated) await RunSectionAsync("outbound", document.Outbound, context);
        }
        catch (Exception ex)
        {
            await RunOnErrorAsync(context, document, section, ex);
        }

        foreach (var callback in context.AfterResponse)
        {
            try { await callback(context); }
            catch (Exception ex) { _logger.LogWarning("After-response callback failed: {ErrorType}", ex.GetType().FullName); }
        }

        if (_options.EmitTraceHeader && context.Trace.Count > 0)
        {
            var trace = string.Join("; ", context.Trace);
            context.Response.Headers.Set("x-apim-local-trace", trace.Length > 4000 ? trace[..4000] + "…" : trace);
        }
        context.Response.Headers.Set(RequestIdHeader, record.Id);

        record.Status = context.Response.StatusCode;
        record.ClientResponse = HttpSnapshot.Create(context.Response.Headers, context.Response.Body.Raw, status: context.Response.StatusCode);
        if (context.LastError is { } lastError)
        {
            record.Error = new JObject
            {
                ["source"] = lastError.Source,
                ["reason"] = lastError.Reason,
                ["message"] = lastError.Message,
                ["section"] = lastError.Section,
            };
        }

        await WriteResponseAsync(http, context.Response);

        record.ElapsedMs = started.Elapsed.TotalMilliseconds;
        _log.Add(record);
        RecordRequest(started, context.Response.StatusCode, match.Api.Id, match.Operation.Id, context.LastError?.Reason);

        _logger.LogInformation("{Method} {Path} → {Status} in {Elapsed:0}ms [{Api}/{Operation}]{Error}",
            logMethod, logPath, context.Response.StatusCode, context.Elapsed.TotalMilliseconds, match.Api.Id, match.Operation.Id,
            context.LastError is { } e ? $" {e.Source}: {e.Reason}" : string.Empty);
    }

    /// <summary>Records and writes a response for a request that never reached the policy pipeline.</summary>
    private async Task RejectAsync(HttpContext http, RequestRecord record, System.Diagnostics.Stopwatch started, int status, string message,
        string outcome, IEnumerable<string>? details = null)
    {
        record.Status = status;
        record.Outcome = outcome;
        record.ClientRequest ??= HttpSnapshot.Create(
            http.Request.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.Select(v => v ?? string.Empty).ToArray())),
            Array.Empty<byte>(), record.Method, http.Request.GetDisplayUrl());

        http.Response.Headers[RequestIdHeader] = record.Id;
        await WriteErrorAsync(http, status, message, details);

        var json = new JObject(new JProperty("statusCode", status), new JProperty("message", message));
        record.ClientResponse = HttpSnapshot.Create(
            new[] { new KeyValuePair<string, string[]>("Content-Type", new[] { "application/json" }) },
            Encoding.UTF8.GetBytes(json.ToString()), status: status);
        record.ElapsedMs = started.Elapsed.TotalMilliseconds;
        _log.Add(record);
        System.Diagnostics.Activity.Current?.SetTag("apim_local.outcome", outcome);
        RecordRequest(started, status, record.ApiId, null, outcome);
    }

    /// <summary>Wraps one policy section in a span, so statement spans group under inbound, backend, outbound, or on-error.</summary>
    private async Task RunSectionAsync(string section, IReadOnlyList<Policy> policies, GatewayContext context)
    {
        using var activity = GatewayTelemetry.Source.StartActivity(section);
        activity?.SetTag("apim_local.policy.section", section);
        try
        {
            await _runtime.RunAsync(policies, context);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, GatewayTelemetry.ErrorReason(ex));
            throw;
        }
    }

    /// <summary>Adds the matched API, operation, product, and subscription to the request's server span. Never the key.</summary>
    private static void TagRequest(System.Diagnostics.Activity? activity, GatewayContext context)
    {
        if (activity is null) return;
        activity.SetTag("apim_local.api.id", context.ApiDefinition.Id);
        activity.SetTag("apim_local.operation.id", context.Operation.Id);
        if (context.Product is { } product) activity.SetTag("apim_local.product.id", product.Id);
        if (context.Subscription is { } subscription) activity.SetTag("apim_local.subscription.id", subscription.Id);
    }

    private static void RecordRequest(System.Diagnostics.Stopwatch started, int status, string? apiId, string? operationId, string? error)
    {
        var tags = new System.Diagnostics.TagList
        {
            { "apim_local.api.id", apiId ?? "(none)" },
            { "apim_local.operation.id", operationId ?? "(none)" },
            { "http.response.status_code", status },
        };
        if (error is not null) tags.Add("apim_local.error.reason", error);
        GatewayTelemetry.Requests.Add(1, tags);
        GatewayTelemetry.RequestDuration.Record(started.Elapsed.TotalSeconds, tags);
    }

    private static async Task<GatewayContext> CreateContextAsync(HttpContext http, string method, string path, RouteMatch match, GatewaySnapshot snapshot)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);

        var headers = new HeaderCollection();
        foreach (var (name, values) in http.Request.Headers) headers.Set(name, values.Select(v => v ?? string.Empty).ToArray());

        var request = new GatewayRequest(method, GatewayUrl.FromRequest(http.Request), headers, buffer.ToArray(),
            http.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1", new ParameterCollection(match.Parameters));

        var prefix = match.Api.RoutePrefix;
        return new GatewayContext(http, request, match.Api, match.Operation, snapshot)
        {
            BackendRelativePath = path.Length > prefix.Length ? path[prefix.Length..] : "/",
        };
    }

    /// <summary>Finds the subscription for the key (header or query), removes the key from the request, and enforces subscriptionRequired.</summary>
    private static bool ResolveSubscription(GatewayContext context, GatewaySnapshot snapshot)
    {
        var api = context.ApiDefinition;
        var key = context.Request.Headers.GetValueOrDefault(api.SubscriptionKeyHeaderName)
                  ?? context.Request.Url.Query.GetValueOrDefault(api.SubscriptionKeyQueryName);

        context.Request.Headers.Remove(api.SubscriptionKeyHeaderName);
        context.Request.Url.Query.Remove(api.SubscriptionKeyQueryName);

        if (key is not null)
        {
            foreach (var subscription in snapshot.Subscriptions.Where(s => s.Key == key || s.SecondaryKey == key))
            {
                if (!subscription.State.Equals("active", StringComparison.OrdinalIgnoreCase)) continue;

                ProductDefinition? product = null;
                var scope = subscription.Scope;
                var inScope = scope.Equals("all", StringComparison.OrdinalIgnoreCase)
                    || scope.Equals("apis/" + api.Name, StringComparison.OrdinalIgnoreCase)
                    || (scope.StartsWith("products/", StringComparison.OrdinalIgnoreCase)
                        && snapshot.Products.TryGetValue(scope[9..], out product)
                        && product.ApiNames.Contains(api.Name));
                if (!inScope) continue;

                context.Subscription = new SubscriptionInfo
                {
                    Id = subscription.Name,
                    Name = subscription.DisplayName ?? subscription.Name,
                    Key = key,
                    PrimaryKey = subscription.Key,
                    SecondaryKey = subscription.SecondaryKey,
                };
                if (subscription.OwnerId is { } ownerId && snapshot.Users.TryGetValue(ownerId, out var user))
                {
                    context.User = new UserInfo
                    {
                        Id = user.Id,
                        Email = user.Email ?? string.Empty,
                        FirstName = user.FirstName ?? string.Empty,
                        LastName = user.LastName ?? string.Empty,
                        Note = user.Note,
                        RegistrationDate = user.RegistrationDate ?? default,
                        Groups = user.GroupIds.Select(id => snapshot.Groups[id])
                            .Select(g => new GroupInfo(g.Id, g.DisplayName ?? g.Id)).ToArray(),
                        Identities = user.Identities.Select(i => new UserIdentityInfo(i.Id, i.Provider)).ToArray(),
                    };
                }
                if (product is not null) context.Product = new ProductInfo { Id = product.Id, Name = product.DisplayName ?? product.Id };
                break;
            }
        }

        return !api.SubscriptionRequired || context.Subscription is not null;
    }

    private async Task RunOnErrorAsync(GatewayContext context, PolicyDocument document, string section, Exception ex)
    {
        var error = ex as PolicyErrorException
                    ?? new PolicyErrorException("gateway", "PolicyExecutionFailure", $"{ex.GetType().Name}: {ex.Message}", 500, inner: ex);

        if (error.StatusCode >= 500) _logger.LogWarning("{Section} failed: {Source} {Reason} ({ErrorType})", section, error.Source, error.Reason, ex.GetType().FullName);

        context.LastError = new LastErrorInfo
        {
            Source = error.Source,
            Reason = error.Reason,
            Message = error.Message,
            Section = section,
            Scope = "operation",
            Path = section,
        };

        context.Response = ErrorResponse(error.StatusCode, error.Message);
        foreach (var (name, value) in error.ResponseHeaders) context.Response.Headers.Set(name, value);
        context.Terminated = false;

        try
        {
            await RunSectionAsync("on-error", document.OnError, context);
        }
        catch (Exception onErrorFailure)
        {
            _logger.LogError("on-error section failed: {ErrorType}", onErrorFailure.GetType().FullName);
            context.Response = ErrorResponse(500, "Internal server error");
        }
    }

    private static GatewayResponse ErrorResponse(int statusCode, string message)
    {
        var response = new GatewayResponse { StatusCode = statusCode };
        response.Headers.Set("Content-Type", "application/json");
        var json = new JObject(new JProperty("statusCode", statusCode), new JProperty("message", message));
        response.Body.Replace(Encoding.UTF8.GetBytes(json.ToString()));
        return response;
    }

    private static async Task WriteResponseAsync(HttpContext http, GatewayResponse response)
    {
        http.Response.Clear();
        http.Response.StatusCode = response.StatusCode;
        if (!string.IsNullOrEmpty(response.StatusReason) && http.Features.Get<IHttpResponseFeature>() is { } feature)
            feature.ReasonPhrase = response.StatusReason;

        foreach (var (name, values) in response.Headers)
        {
            if (SkippedResponseHeaders.Contains(name)) continue;
            http.Response.Headers[name] = new StringValues(values);
        }

        var body = response.Body.Raw;
        var bodyAllowed = !HttpMethods.IsHead(http.Request.Method) && response.StatusCode is not (204 or 304) and >= 200;
        if (bodyAllowed && body.Length > 0)
        {
            http.Response.ContentLength = body.Length;
            await http.Response.Body.WriteAsync(body, http.RequestAborted);
        }
        else if (bodyAllowed)
        {
            http.Response.ContentLength = 0;
        }
    }

    private static Task WriteErrorAsync(HttpContext http, int statusCode, string message, IEnumerable<string>? details = null)
    {
        var json = new JObject(new JProperty("statusCode", statusCode), new JProperty("message", message));
        if (details is not null) json["errors"] = new JArray(details);
        http.Response.StatusCode = statusCode;
        http.Response.ContentType = "application/json";
        return http.Response.WriteAsync(json.ToString());
    }
}
