using System.Collections.Concurrent;
using System.Xml.Linq;
using ApimLocal.Context;
using ApimLocal.Expressions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace ApimLocal.Policies;

/// <summary><c>check-header</c>.</summary>
public sealed class CheckHeaderPolicy : Policy
{
    private readonly PolicyValue _name;
    private readonly PolicyValue _failedCode;
    private readonly PolicyValue? _failedMessage;
    private readonly bool _ignoreCase;
    private readonly IReadOnlyList<PolicyValue> _values;

    public CheckHeaderPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _name = pc.Required(element, "name");
        _failedCode = pc.Attribute(element, "failed-check-httpcode") ?? PolicyValue.Literal("401");
        _failedMessage = pc.Attribute(element, "failed-check-error-message");
        _ignoreCase = !string.Equals(element.Attribute("ignore-case")?.Value, "false", StringComparison.OrdinalIgnoreCase);
        _values = element.Elements("value").Select(v => pc.Value(v.Value, v)).ToList();
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var name = await _name.EvaluateStringAsync(context) ?? string.Empty;
        var code = await _failedCode.EvaluateIntAsync(context, 401);
        var message = (_failedMessage is null ? null : await _failedMessage.EvaluateStringAsync(context)) ?? $"Header {name} was not found or has an invalid value.";

        if (!context.Request.Headers.TryGetValue(name, out var actual))
            throw new PolicyErrorException("check-header", "HeaderNotFound", message, code);

        if (_values.Count == 0) return;

        var comparer = _ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var allowed = new HashSet<string>(comparer);
        foreach (var value in _values)
        {
            if (await value.EvaluateStringAsync(context) is { } text) allowed.Add(text.Trim());
        }

        var actualValues = actual.SelectMany(v => v.Split(',')).Select(v => v.Trim());
        if (!actualValues.Any(allowed.Contains))
            throw new PolicyErrorException("check-header", "HeaderValueNotAllowed", message, code);
    }
}

/// <summary>
/// <c>validate-jwt</c>. Supports symmetric keys (base64), RSA keys (<c>n</c>/<c>e</c>),
/// <c>openid-config</c> discovery, audiences, issuers, and required claims.
/// </summary>
public sealed class ValidateJwtPolicy : Policy
{
    private readonly PolicyValue? _headerName;
    private readonly PolicyValue? _queryName;
    private readonly PolicyValue? _tokenValue;
    private readonly PolicyValue _failedCode;
    private readonly PolicyValue? _failedMessage;
    private readonly string? _requireScheme;
    private readonly bool _requireExpiration;
    private readonly bool _requireSigned;
    private readonly int _clockSkewSeconds;
    private readonly string? _outputVariable;
    private readonly IReadOnlyList<PolicyValue> _openIdUrls;
    private readonly IReadOnlyList<PolicyValue> _symmetricKeys;
    private readonly IReadOnlyList<(string N, string E)> _rsaKeys;
    private readonly IReadOnlyList<PolicyValue> _audiences;
    private readonly IReadOnlyList<PolicyValue> _issuers;
    private readonly IReadOnlyList<RequiredClaim> _requiredClaims;

    private sealed record RequiredClaim(string Name, bool MatchAll, string? Separator, IReadOnlyList<PolicyValue> Values);

    public ValidateJwtPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _headerName = pc.Attribute(element, "header-name");
        _queryName = pc.Attribute(element, "query-parameter-name");
        _tokenValue = pc.Attribute(element, "token-value");
        if (_headerName is null && _queryName is null && _tokenValue is null) _headerName = PolicyValue.Literal("Authorization");

        _failedCode = pc.Attribute(element, "failed-validation-httpcode") ?? PolicyValue.Literal("401");
        _failedMessage = pc.Attribute(element, "failed-validation-error-message");
        _requireScheme = element.Attribute("require-scheme")?.Value;
        _requireExpiration = !string.Equals(element.Attribute("require-expiration-time")?.Value, "false", StringComparison.OrdinalIgnoreCase);
        _requireSigned = !string.Equals(element.Attribute("require-signed-tokens")?.Value, "false", StringComparison.OrdinalIgnoreCase);
        _clockSkewSeconds = int.TryParse(element.Attribute("clock-skew")?.Value, out var skew) ? skew : 0;
        _outputVariable = element.Attribute("output-token-variable-name")?.Value;

        _openIdUrls = element.Elements("openid-config").Select(e => pc.Attribute(e, "url")).OfType<PolicyValue>().ToList();

        var keys = element.Element("issuer-signing-keys")?.Elements("key").ToList() ?? new List<XElement>();
        _symmetricKeys = keys.Where(k => k.Attribute("n") is null && k.Attribute("certificate-id") is null && !string.IsNullOrWhiteSpace(k.Value))
            .Select(k => pc.Value(k.Value, k)).ToList();
        _rsaKeys = keys.Where(k => k.Attribute("n") is not null && k.Attribute("e") is not null)
            .Select(k => (k.Attribute("n")!.Value, k.Attribute("e")!.Value)).ToList();
        foreach (var key in keys.Where(k => k.Attribute("certificate-id") is not null))
            pc.Warn(key, "certificate-id keys aren't supported locally; use n/e or a base64 symmetric key.");

        _audiences = element.Element("audiences")?.Elements("audience").Select(a => pc.Value(a.Value, a)).ToList() ?? new List<PolicyValue>();
        _issuers = element.Element("issuers")?.Elements("issuer").Select(i => pc.Value(i.Value, i)).ToList() ?? new List<PolicyValue>();
        _requiredClaims = element.Element("required-claims")?.Elements("claim").Select(c => new RequiredClaim(
            c.Attribute("name")?.Value ?? string.Empty,
            !string.Equals(c.Attribute("match")?.Value, "any", StringComparison.OrdinalIgnoreCase),
            c.Attribute("separator")?.Value,
            c.Elements("value").Select(v => pc.Value(v.Value, v)).ToList())).ToList() ?? new List<RequiredClaim>();

        if (element.Element("decryption-keys") is not null)
            pc.Warn(element, "decryption-keys (encrypted tokens) aren't supported locally.");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var code = await _failedCode.EvaluateIntAsync(context, 401);
        var customMessage = _failedMessage is null ? null : await _failedMessage.EvaluateStringAsync(context);
        PolicyErrorException Fail(string reason, string defaultMessage) => new("validate-jwt", reason, customMessage ?? defaultMessage, code);

        var token = await ExtractTokenAsync(context);
        if (string.IsNullOrWhiteSpace(token)) throw Fail("TokenNotPresent", "JWT not present.");

        if (_requireScheme is not null)
        {
            if (!token.StartsWith(_requireScheme + " ", StringComparison.OrdinalIgnoreCase))
                throw Fail("TokenSchemeNotAllowed", "JWT scheme not allowed.");
            token = token[(_requireScheme.Length + 1)..].Trim();
        }
        else if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = token[7..].Trim();
        }

        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = _issuers.Count > 0 || _openIdUrls.Count > 0,
            ValidateAudience = _audiences.Count > 0,
            ValidateLifetime = true,
            RequireExpirationTime = _requireExpiration,
            RequireSignedTokens = _requireSigned,
            ValidateIssuerSigningKey = false,
            ClockSkew = TimeSpan.FromSeconds(_clockSkewSeconds),
        };

        var signingKeys = new List<SecurityKey>();
        var issuers = new List<string>();
        var audiences = new List<string>();

        foreach (var key in _symmetricKeys)
        {
            if (await key.EvaluateStringAsync(context) is { } text)
                signingKeys.Add(new SymmetricSecurityKey(Convert.FromBase64String(text.Trim())));
        }
        foreach (var (n, e) in _rsaKeys)
        {
            signingKeys.Add(new RsaSecurityKey(new System.Security.Cryptography.RSAParameters
            {
                Modulus = Base64UrlEncoder.DecodeBytes(n),
                Exponent = Base64UrlEncoder.DecodeBytes(e),
            }));
        }
        foreach (var url in _openIdUrls)
        {
            var configUrl = await url.EvaluateStringAsync(context);
            if (configUrl is null) continue;
            try
            {
                var config = await runtime.OpenId.GetAsync(configUrl);
                signingKeys.AddRange(config.SigningKeys);
                if (_issuers.Count == 0 && config.Issuer is not null) issuers.Add(config.Issuer);
            }
            catch (Exception ex)
            {
                throw new PolicyErrorException("validate-jwt", "OpenIdConfigurationUnavailable",
                    $"Couldn't load OpenID configuration from {configUrl}: {ex.Message}", 500, inner: ex);
            }
        }
        foreach (var issuer in _issuers) if (await issuer.EvaluateStringAsync(context) is { } i) issuers.Add(i);
        foreach (var audience in _audiences) if (await audience.EvaluateStringAsync(context) is { } a) audiences.Add(a);

        parameters.IssuerSigningKeys = signingKeys;
        parameters.ValidIssuers = issuers;
        parameters.ValidAudiences = audiences;

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, parameters);
        if (!result.IsValid)
        {
            var (reason, message) = result.Exception switch
            {
                SecurityTokenExpiredException => ("TokenExpired", "Lifetime validation failed. The token is expired."),
                SecurityTokenNotYetValidException => ("TokenNotYetValid", "Lifetime validation failed. The token isn't valid yet."),
                SecurityTokenNoExpirationException => ("TokenExpirationMissing", "The token has no expiration time."),
                SecurityTokenInvalidAudienceException => ("TokenAudienceNotAllowed", "Audience validation failed."),
                SecurityTokenInvalidIssuerException => ("TokenIssuerNotAllowed", "Issuer validation failed."),
                SecurityTokenSignatureKeyNotFoundException => ("TokenSignatureKeyNotFound", "Signature key wasn't found."),
                SecurityTokenInvalidSignatureException => ("TokenSignatureInvalid", "Signature validation failed."),
                SecurityTokenMalformedException or ArgumentException => ("TokenInvalid", "The JWT is malformed."),
                _ => ("TokenInvalid", "Invalid JWT."),
            };
            runtime.Logger.LogDebug("validate-jwt failed: {Reason} {Detail}", reason, result.Exception?.Message);
            throw Fail(reason, message);
        }

        var jwt = (JsonWebToken)result.SecurityToken;
        foreach (var claim in _requiredClaims)
        {
            var actual = jwt.Claims.Where(c => c.Type == claim.Name)
                .SelectMany(c => claim.Separator is null ? new[] { c.Value } : c.Value.Split(claim.Separator))
                .ToHashSet(StringComparer.Ordinal);
            if (actual.Count == 0) throw Fail("TokenClaimNotFound", $"Required claim '{claim.Name}' wasn't found.");
            if (claim.Values.Count == 0) continue;

            var required = new List<string>();
            foreach (var value in claim.Values) if (await value.EvaluateStringAsync(context) is { } v) required.Add(v);
            var ok = claim.MatchAll ? required.All(actual.Contains) : required.Any(actual.Contains);
            if (!ok) throw Fail("TokenClaimValueNotAllowed", $"Claim '{claim.Name}' doesn't have an allowed value.");
        }

        if (_outputVariable is not null) context.Variables.Set(_outputVariable, new Jwt(jwt));
    }

    private async Task<string?> ExtractTokenAsync(GatewayContext context)
    {
        if (_tokenValue is not null) return await _tokenValue.EvaluateStringAsync(context);
        if (_headerName is not null && await _headerName.EvaluateStringAsync(context) is { } header)
        {
            var value = context.Request.Headers.GetValueOrDefault(header);
            if (value is not null) return value;
        }
        if (_queryName is not null && await _queryName.EvaluateStringAsync(context) is { } query)
            return context.Request.Url.Query.GetValueOrDefault(query);
        return null;
    }
}

/// <summary><c>rate-limit</c> and <c>rate-limit-by-key</c> with in-memory fixed windows.</summary>
public sealed class RateLimitPolicy : Policy
{
    private readonly bool _byKey;
    private readonly PolicyValue _calls;
    private readonly PolicyValue _renewalPeriod;
    private readonly PolicyValue? _counterKey;
    private readonly PolicyValue? _incrementCondition;
    private readonly string? _retryAfterHeader;
    private readonly string? _retryAfterVariable;
    private readonly string? _remainingHeader;
    private readonly string? _remainingVariable;
    private readonly string? _totalHeader;

    public RateLimitPolicy(XElement element, PolicyParseContext pc, bool byKey) : base(element, pc)
    {
        _byKey = byKey;
        _calls = pc.Required(element, "calls");
        _renewalPeriod = pc.Required(element, "renewal-period");
        _counterKey = byKey ? pc.Required(element, "counter-key") : null;
        _incrementCondition = pc.Attribute(element, "increment-condition");
        _retryAfterHeader = element.Attribute("retry-after-header-name")?.Value;
        _retryAfterVariable = element.Attribute("retry-after-variable-name")?.Value;
        _remainingHeader = element.Attribute("remaining-calls-header-name")?.Value;
        _remainingVariable = element.Attribute("remaining-calls-variable-name")?.Value;
        _totalHeader = element.Attribute("total-calls-header-name")?.Value;

        if (element.HasElements) pc.Warn(element, "Per-API and per-operation limits inside rate-limit aren't supported; only the top-level limit applies.");
    }

    public override async Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var calls = await _calls.EvaluateIntAsync(context, int.MaxValue);
        var period = TimeSpan.FromSeconds(await _renewalPeriod.EvaluateIntAsync(context, 60));
        var key = _byKey
            ? $"key|{await _counterKey!.EvaluateStringAsync(context)}"
            : $"sub|{context.Api.Id}|{context.Subscription?.Id ?? "anonymous"}";

        var countNow = _incrementCondition is null;
        var (allowed, remaining, retryAfter) = runtime.RateLimits.TryAcquire(key, calls, period, countNow);
        var retrySeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

        if (_remainingVariable is not null) context.Variables.Set(_remainingVariable, remaining);
        if (_retryAfterVariable is not null && !allowed) context.Variables.Set(_retryAfterVariable, retrySeconds);

        if (!allowed)
        {
            var headers = new Dictionary<string, string> { [_retryAfterHeader ?? "Retry-After"] = retrySeconds.ToString() };
            if (_remainingHeader is not null) headers[_remainingHeader] = "0";
            if (_totalHeader is not null) headers[_totalHeader] = calls.ToString();
            throw new PolicyErrorException(Name, "RateLimitExceeded", $"Rate limit is exceeded. Try again in {retrySeconds} seconds.", 429, headers);
        }

        if (_incrementCondition is not null)
        {
            context.AfterResponse.Add(async c =>
            {
                if (await _incrementCondition.EvaluateBoolAsync(c)) runtime.RateLimits.Increment(key, period);
            });
        }

        if (_remainingHeader is not null || _totalHeader is not null)
        {
            context.AfterResponse.Add(c =>
            {
                if (_remainingHeader is not null) c.Response.Headers.Set(_remainingHeader, remaining.ToString());
                if (_totalHeader is not null) c.Response.Headers.Set(_totalHeader, calls.ToString());
                return Task.CompletedTask;
            });
        }
    }
}

/// <summary>Fixed-window counters shared across requests.</summary>
public sealed class RateLimitStore
{
    private sealed class Window
    {
        public DateTime Start;
        public int Count;
    }

    private readonly ConcurrentDictionary<string, Window> _windows = new();

    public (bool Allowed, int Remaining, TimeSpan RetryAfter) TryAcquire(string key, int limit, TimeSpan period, bool increment)
    {
        var window = _windows.GetOrAdd(key, _ => new Window { Start = DateTime.UtcNow });
        lock (window)
        {
            var now = DateTime.UtcNow;
            if (now - window.Start >= period)
            {
                window.Start = now;
                window.Count = 0;
            }

            var retryAfter = window.Start + period - now;
            if (window.Count >= limit) return (false, 0, retryAfter);
            if (increment) window.Count++;
            return (true, Math.Max(0, limit - window.Count), retryAfter);
        }
    }

    public IReadOnlyList<(string Key, int Count, DateTime WindowStart)> Snapshot()
        => _windows.Select(kv => { lock (kv.Value) return (kv.Key, kv.Value.Count, kv.Value.Start); }).OrderBy(w => w.Key).ToList();

    public void Reset() => _windows.Clear();

    public void Increment(string key, TimeSpan period)
    {
        var window = _windows.GetOrAdd(key, _ => new Window { Start = DateTime.UtcNow });
        lock (window)
        {
            if (DateTime.UtcNow - window.Start >= period)
            {
                window.Start = DateTime.UtcNow;
                window.Count = 0;
            }
            window.Count++;
        }
    }
}

/// <summary>Caches OpenID Connect discovery documents. HTTP is allowed so local identity providers work.</summary>
public sealed class OpenIdConfigurationCache
{
    private readonly ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> _managers = new();

    public Task<OpenIdConnectConfiguration> GetAsync(string url)
        => _managers.GetOrAdd(url, u => new ConfigurationManager<OpenIdConnectConfiguration>(
                u, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = false }))
            .GetConfigurationAsync(CancellationToken.None);
}

/// <summary><c>ip-filter</c> with <c>address</c> and <c>address-range</c>.</summary>
public sealed class IpFilterPolicy : Policy
{
    private readonly bool _allow;
    private readonly List<(System.Net.IPAddress From, System.Net.IPAddress To)> _ranges = new();

    public IpFilterPolicy(XElement element, PolicyParseContext pc) : base(element, pc)
    {
        _allow = !string.Equals(element.Attribute("action")?.Value, "forbid", StringComparison.OrdinalIgnoreCase);

        foreach (var address in element.Elements("address"))
        {
            if (System.Net.IPAddress.TryParse(address.Value.Trim(), out var ip)) _ranges.Add((Normalize(ip), Normalize(ip)));
            else pc.Warn(address, $"'{address.Value}' isn't an IP address.");
        }
        foreach (var range in element.Elements("address-range"))
        {
            if (System.Net.IPAddress.TryParse(range.Attribute("from")?.Value, out var from) &&
                System.Net.IPAddress.TryParse(range.Attribute("to")?.Value, out var to))
                _ranges.Add((Normalize(from), Normalize(to)));
            else pc.Warn(range, "address-range needs valid 'from' and 'to' addresses.");
        }
    }

    public override Task ExecuteAsync(GatewayContext context, PolicyRuntime runtime)
    {
        var caller = System.Net.IPAddress.TryParse(context.Request.IpAddress, out var parsed) ? Normalize(parsed) : null;
        var inList = caller is not null && _ranges.Any(r => InRange(caller, r.From, r.To));
        if (inList != _allow)
        {
            throw new PolicyErrorException("ip-filter", "CallerIpNotAllowed",
                $"Caller IP address {context.Request.IpAddress} is not allowed. Access denied.", 403);
        }
        return Task.CompletedTask;
    }

    private static System.Net.IPAddress Normalize(System.Net.IPAddress ip)
        => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : System.Net.IPAddress.IsLoopback(ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? System.Net.IPAddress.Loopback : ip;

    private static bool InRange(System.Net.IPAddress ip, System.Net.IPAddress from, System.Net.IPAddress to)
    {
        if (ip.AddressFamily != from.AddressFamily || ip.AddressFamily != to.AddressFamily) return false;
        var value = ip.GetAddressBytes();
        return Compare(value, from.GetAddressBytes()) >= 0 && Compare(value, to.GetAddressBytes()) <= 0;
    }

    private static int Compare(byte[] a, byte[] b)
    {
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return a[i].CompareTo(b[i]);
        }
        return 0;
    }
}
