using ApimLocal.Contract;
using System.Security.Claims;
using System.Text;
using ApimLocal.Configuration;
using ApimLocal.Diagnostics;
using ApimLocal.Policies;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Local;

/// <summary>
/// Developer endpoints under <c>/_local</c>: the control surface page, its JSON API, the dev token
/// minter, and the echo backend. None of these exist in APIM.
/// </summary>
public static class LocalEndpoints
{
    public static void MapLocalEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;

        // ---- Control surface page ----
        app.MapGet("/_local", () => Results.Redirect("/_local/ui"));
        app.MapGet("/_local/ui", () =>
        {
            using var stream = typeof(LocalEndpoints).Assembly.GetManifestResourceStream("ApimLocal.ui.html")!;
            using var reader = new StreamReader(stream);
            return Results.Content(reader.ReadToEnd(), "text/html; charset=utf-8");
        });

        // ---- Configuration ----
        app.MapGet("/_local/status", (ConfigStore store) => Json(BuildConfig(store, options)));
        app.MapGet(GatewayContract.Endpoints.Config, (ConfigStore store) => Json(BuildConfig(store, options)));

        app.MapPost("/_local/reload", (Delegate)ReloadAsync);
        app.MapPost(GatewayContract.Endpoints.Reload, (Delegate)ReloadAsync);

        app.MapGet(GatewayContract.Endpoints.EffectivePolicy, (string api, string op, string? product, ConfigStore store) =>
        {
            var snapshot = store.Current;
            return snapshot.EffectivePolicies.TryGetValue((api, op, product ?? string.Empty), out var xml)
                ? Json(new JObject { ["api"] = api, ["operation"] = op, ["product"] = product, ["xml"] = xml })
                : Results.NotFound(new { message = $"No policy for {api}/{op}{(string.IsNullOrEmpty(product) ? string.Empty : " with product " + product)}." });
        });

        // ---- Request log ----
        app.MapGet("/_local/api/requests", (int? limit, RequestLog log)
            => Json(new JArray(log.List(Math.Clamp(limit ?? 200, 1, log.Capacity)).Select(r => r.Summary()))));

        app.MapGet("/_local/api/requests/{id}", (string id, RequestLog log)
            => log.Get(id) is { } record ? Json(JObject.FromObject(record, RequestLog.Json)) : Results.NotFound());

        app.MapDelete("/_local/api/requests", (RequestLog log) =>
        {
            log.Clear();
            return Results.NoContent();
        });

        // Live feed: "request" events with summaries, "config" events after reloads, "cleared" after a clear.
        app.MapGet("/_local/api/events", async (HttpContext http, RequestLog log, IHostApplicationLifetime lifetime) =>
        {
            using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                http.RequestAborted, lifetime.ApplicationStopping);
            var ct = linkedCancellation.Token;
            http.Response.Headers.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            await http.Response.WriteAsync(": connected\n\n", ct);
            await http.Response.Body.FlushAsync(ct);

            var reader = log.Subscribe(ct);
            try
            {
                Task<bool>? waiting = null;
                while (!ct.IsCancellationRequested)
                {
                    waiting ??= reader.WaitToReadAsync(ct).AsTask();
                    var finished = await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(15), ct));
                    if (finished != waiting)
                    {
                        await http.Response.WriteAsync(": ping\n\n", ct);
                        await http.Response.Body.FlushAsync(ct);
                        continue;
                    }
                    if (!await waiting) break;
                    waiting = null;
                    while (reader.TryRead(out var item))
                        await http.Response.WriteAsync($"event: {item.Event}\ndata: {item.Data}\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
        });

        // ---- Controls ----
        app.MapGet("/_local/api/ratelimits", (RateLimitStore store) => Json(RateLimits(store)));
        app.MapPost(GatewayContract.Endpoints.RateLimitsReset, (RateLimitStore store) =>
        {
            // Every counter is gone after a reset, so the response says how many there were.
            var counters = store.Snapshot().Count;
            store.Reset();
            return Json(new JObject { ["reset"] = counters });
        });

        app.MapGet(GatewayContract.Endpoints.Toggles, (RuntimeToggles toggles) => Json(new JObject { ["disabled"] = new JArray(toggles.Disabled) }));
        app.MapPut(GatewayContract.Endpoints.Toggles, async (HttpRequest request, RuntimeToggles toggles) =>
        {
            var body = JObject.Parse(await new StreamReader(request.Body).ReadToEndAsync());
            toggles.Set((body["disabled"] as JArray)?.Select(t => t.ToString()) ?? Enumerable.Empty<string>());
            return Json(new JObject { ["disabled"] = new JArray(toggles.Disabled) });
        });
        app.MapPut(GatewayContract.Endpoints.TogglePolicy, async (string policy, HttpRequest request, RuntimeToggles toggles) =>
        {
            JObject body;
            try { body = JObject.Parse(await new StreamReader(request.Body).ReadToEndAsync()); }
            catch (JsonException) { return Results.BadRequest(new { message = "Expected a JSON body with a disabled boolean." }); }

            if (body["disabled"]?.Type != JTokenType.Boolean)
                return Results.BadRequest(new { message = "Expected a JSON body with a disabled boolean." });

            toggles.SetDisabled(policy, body["disabled"]!.Value<bool>());
            return Json(new JObject { ["disabled"] = new JArray(toggles.Disabled) });
        });

        // ---- Dev tokens ----
        app.MapGet(GatewayContract.Endpoints.Token, (HttpRequest request, ConfigStore store) =>
        {
            var claims = new JObject();
            foreach (var role in request.Query["roles"].SelectMany(r => (r ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)))
                (claims["roles"] as JArray ?? (JArray)(claims["roles"] = new JArray())).Add(role);
            if (request.Query.ContainsKey("scp")) claims["scp"] = request.Query["scp"].ToString();

            return MintToken(store, new JObject
            {
                ["sub"] = request.Query["sub"].FirstOrDefault(),
                ["aud"] = request.Query["aud"].FirstOrDefault(),
                ["iss"] = request.Query["iss"].FirstOrDefault(),
                ["ttl"] = int.TryParse(request.Query["ttl"].FirstOrDefault(), out var ttl) ? ttl : null,
                ["claims"] = claims,
            });
        });

        app.MapPost(GatewayContract.Endpoints.Token, async (HttpRequest request, ConfigStore store) =>
        {
            var text = await new StreamReader(request.Body).ReadToEndAsync();
            return MintToken(store, string.IsNullOrWhiteSpace(text) ? new JObject() : JObject.Parse(text));
        });
        app.MapPost("/_local/oauth/token", OAuthEmulator.ExchangeAsync);

        if (!options.EnableEchoBackend) return;

        // ---- Echo backend ----
        app.Map("/_local/echo/{**rest}", async (HttpContext http) =>
        {
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var bodyText = await reader.ReadToEndAsync();
            JToken body;
            try { body = string.IsNullOrEmpty(bodyText) ? JValue.CreateNull() : JToken.Parse(bodyText); }
            catch { body = bodyText; }

            var echo = new JObject
            {
                ["method"] = http.Request.Method,
                ["path"] = http.Request.Path.Value,
                ["query"] = new JObject(http.Request.Query.Select(q => new JProperty(q.Key, q.Value.ToString()))),
                ["headers"] = new JObject(http.Request.Headers.OrderBy(h => h.Key).Select(h => new JProperty(h.Key, h.Value.ToString()))),
                ["body"] = body,
            };
            return Results.Text(echo.ToString(), "application/json");
        });
    }

    private static async Task<IResult> ReloadAsync(ConfigStore store)
    {
        await store.ReloadAsync("manual");
        return Json(new JObject { ["reloaded"] = store.LoadErrors.Count == 0, ["errors"] = new JArray(store.LoadErrors) });
    }

    private static IResult Json(JToken token) => Results.Text(token.ToString(Formatting.None), "application/json");

    private static JObject BuildConfig(ConfigStore store, GatewayOptions options)
    {
        var snapshot = store.Current;
        return new JObject
        {
            ["loadedAt"] = snapshot == GatewaySnapshot.Empty ? null : snapshot.LoadedAt,
            ["sources"] = new JArray(snapshot.Sources),
            ["errors"] = new JArray(store.LoadErrors),
            ["diagnostics"] = new JArray(store.LoadDiagnostics.Concat(snapshot.WarningDiagnostics).Select(d => d.ToJson(store.ResolveSources()))),
            ["warnings"] = new JArray(snapshot.Warnings),
            ["expressions"] = snapshot.ExpressionCount,
            ["generatedPath"] = snapshot.Expressions?.Root,
            ["expressionGeneration"] = snapshot.Expressions?.Generation,
            ["loadedExpressionAssemblies"] = System.Runtime.Loader.AssemblyLoadContext.All.Count(c => c.Name?.StartsWith("apim-local-expressions-", StringComparison.Ordinal) == true),
            ["apis"] = new JArray(snapshot.Apis.Select(a => new JObject
            {
                ["id"] = a.Id,
                ["name"] = a.Name,
                ["displayName"] = a.DisplayName,
                ["route"] = a.RoutePrefix.Length == 0 ? "/" : a.RoutePrefix,
                ["revision"] = a.Revision,
                ["isCurrent"] = a.IsCurrent,
                ["version"] = a.Version,
                ["versioningScheme"] = a.VersioningScheme.ToString().ToLowerInvariant(),
                ["versionHeaderName"] = a.VersionHeaderName,
                ["versionQueryName"] = a.VersionQueryName,
                ["serviceUrl"] = a.ServiceUrl,
                ["subscriptionRequired"] = a.SubscriptionRequired,
                ["subscriptionKeyHeaderName"] = a.SubscriptionKeyHeaderName,
                ["products"] = new JArray(snapshot.Products.Values.Where(p => p.ApiNames.Contains(a.Name)).Select(p => p.Id)),
                ["operations"] = new JArray(a.Operations.Select(o => new JObject
                {
                    ["id"] = o.Id,
                    ["name"] = o.DisplayName,
                    ["method"] = o.Method,
                    ["urlTemplate"] = o.UrlTemplate,
                })),
            })),
            ["products"] = new JArray(snapshot.Products.Values.Select(p => new JObject
            {
                ["id"] = p.Id,
                ["name"] = p.DisplayName ?? p.Id,
                ["state"] = p.State,
                ["apis"] = new JArray(p.ApiNames),
            })),
            ["subscriptions"] = new JArray(snapshot.Subscriptions.Select(s => new JObject
            {
                ["name"] = s.Name,
                ["displayName"] = s.DisplayName,
                ["scope"] = s.Scope,
                ["state"] = s.State,
                ["ownerId"] = s.OwnerId,
                ["key"] = s.Key,
                ["secondaryKey"] = s.SecondaryKey,
            })),
            ["groups"] = new JArray(snapshot.Groups.Values.Select(g => new JObject
            {
                ["id"] = g.Id,
                ["name"] = g.DisplayName ?? g.Id,
            })),
            ["users"] = new JArray(snapshot.Users.Values.Select(u => new JObject
            {
                ["id"] = u.Id,
                ["email"] = u.Email,
                ["firstName"] = u.FirstName,
                ["lastName"] = u.LastName,
                ["groups"] = new JArray(u.GroupIds),
                ["identities"] = new JArray(u.Identities.Select(i => new JObject { ["id"] = i.Id, ["provider"] = i.Provider })),
            })),
            ["backends"] = new JObject(snapshot.Backends.Select(b => new JProperty(b.Key, b.Value.Url))),
            ["namedValues"] = new JArray(snapshot.NamedValues.Keys.Order()),
            ["policyNames"] = new JArray(snapshot.PolicyNames),
            ["disabledInSettings"] = new JArray(snapshot.DisabledPolicies),
            ["canMintTokens"] = snapshot.NamedValues.ContainsKey("jwt-signing-key"),
            ["tokenDefaults"] = new JObject
            {
                ["iss"] = snapshot.NamedValues.GetValueOrDefault("jwt-issuer", "https://apim-local.dev"),
                ["aud"] = snapshot.NamedValues.GetValueOrDefault("jwt-audience", "api://apim-local"),
            },
            ["options"] = JObject.FromObject(options, RequestLog.Json),
        };
    }

    private static JArray RateLimits(RateLimitStore store)
        => new(store.Snapshot().Select(w => new JObject { ["key"] = w.Key, ["count"] = w.Count, ["windowStart"] = w.WindowStart }));

    /// <summary>Mints an HS256 token signed with the jwt-signing-key named value. Body: { sub, aud, iss, ttl, claims }.</summary>
    private static IResult MintToken(ConfigStore store, JObject request)
    {
        var named = store.Current.NamedValues;
        if (!named.TryGetValue("jwt-signing-key", out var key))
            return Results.NotFound(new { message = "Add a base64 jwt-signing-key named value (for example in apim-local.yaml) to mint dev tokens." });

        var claims = new List<Claim> { new("sub", request.Value<string>("sub") ?? "dev-user") };
        foreach (var (name, value) in request["claims"] as JObject ?? new JObject())
        {
            if (value is JArray array) claims.AddRange(array.Select(v => new Claim(name, v.ToString())));
            else if (value is not null && value.Type != JTokenType.Null) claims.Add(new Claim(name, value.ToString()));
        }

        var ttl = request.Value<int?>("ttl") ?? 3600;
        var now = DateTime.UtcNow;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = request.Value<string>("iss") ?? named.GetValueOrDefault("jwt-issuer", "https://apim-local.dev"),
            Audience = request.Value<string>("aud") ?? named.GetValueOrDefault("jwt-audience", "api://apim-local"),
            Expires = now.AddSeconds(ttl),
            // A negative ttl mints an already-expired token for testing; keep nbf before exp.
            NotBefore = now.AddSeconds(Math.Min(0, ttl) - 60),
            IssuedAt = now.AddSeconds(Math.Min(0, ttl) - 60),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Convert.FromBase64String(key)), SecurityAlgorithms.HmacSha256),
        });
        return Results.Ok(new { access_token = token, token_type = "Bearer", expires_in = ttl });
    }
}
