using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using ApimLocal.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ApimLocal.Local;

/// <summary>Opt-in development-only client credentials and JWT subject-token exchange.</summary>
internal static class OAuthEmulator
{
    private const string ExchangeGrant = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";
    private const string JwtTokenType = "urn:ietf:params:oauth:token-type:jwt";
    private const int LifetimeSeconds = 300;

    public static async Task<IResult> ExchangeAsync(HttpContext http, ConfigStore store)
    {
        var snapshot = store.Current;
        if (snapshot.OAuthClients.Count == 0) return Results.NotFound();
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        IResult Error(string code, int status = 400) => Results.Json(new { error = code }, statusCode: status);
        IResult InvalidClient()
        {
            http.Response.Headers.WWWAuthenticate = "Basic realm=\"apim-local\"";
            return Error("invalid_client", 401);
        }

        if (!http.Request.HasFormContentType ||
            !http.Request.ContentType!.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            return Error("invalid_request");
        IFormCollection form;
        try { form = await http.Request.ReadFormAsync(http.RequestAborted); }
        catch (InvalidDataException) { return Error("invalid_request"); }
        if (form.Any(p => p.Value.Count != 1)) return Error("invalid_request");

        var clientId = form["client_id"].ToString();
        var secret = form["client_secret"].ToString();
        var authorization = http.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(authorization))
        {
            if (form.ContainsKey("client_id") || form.ContainsKey("client_secret") ||
                !authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
                return InvalidClient();
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim()));
                var parts = decoded.Split(':', 2);
                if (parts.Length != 2) return InvalidClient();
                clientId = System.Net.WebUtility.UrlDecode(parts[0]);
                secret = System.Net.WebUtility.UrlDecode(parts[1]);
            }
            catch (FormatException) { return InvalidClient(); }
        }
        if (!snapshot.OAuthClients.TryGetValue(clientId, out var client) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
                SHA256.HashData(Encoding.UTF8.GetBytes(client.ClientSecret))))
            return InvalidClient();

        var grant = form["grant_type"].ToString();
        if (grant is not ("client_credentials" or ExchangeGrant)) return Error("unsupported_grant_type");
        if (form.ContainsKey("resource") || form.ContainsKey("actor_token") || form.ContainsKey("actor_token_type"))
            return Error("invalid_request");
        var audience = form["audience"].ToString();
        if (!client.Audiences.Contains(audience)) return Error("invalid_target");
        var scopes = form["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (scopes.Any(s => !client.Scopes.Contains(s))) return Error("invalid_scope");
        var requestedType = form["requested_token_type"].ToString();
        if (requestedType.Length > 0 && requestedType != AccessTokenType) return Error("invalid_request");

        var named = snapshot.NamedValues;
        var key = new SymmetricSecurityKey(Convert.FromBase64String(named["jwt-signing-key"]));
        var issuer = named.GetValueOrDefault("jwt-issuer", "https://apim-local.dev");
        var subject = client.ClientId;
        var ttl = LifetimeSeconds;
        DateTime? subjectExpiration = null;
        if (grant == ExchangeGrant)
        {
            var subjectType = form["subject_token_type"].ToString();
            var subjectToken = form["subject_token"].ToString();
            if ((subjectType != AccessTokenType && subjectType != JwtTokenType) || string.IsNullOrWhiteSpace(subjectToken))
                return Error("invalid_request");
            var validated = await new JsonWebTokenHandler().ValidateTokenAsync(subjectToken, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = issuer,
                ValidateAudience = true,
                ValidAudience = named.GetValueOrDefault("jwt-audience", "api://apim-local"),
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = key,
                ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.Zero,
            });
            if (!validated.IsValid || validated.SecurityToken is not JsonWebToken jwt || string.IsNullOrWhiteSpace(jwt.Subject))
                return Error("invalid_grant");
            subject = jwt.Subject;
            subjectExpiration = jwt.ValidTo;
        }
        else if (form.ContainsKey("subject_token") || form.ContainsKey("subject_token_type") || form.ContainsKey("requested_token_type"))
            return Error("invalid_request");

        var claims = new List<Claim> { new("sub", subject), new("jti", Guid.NewGuid().ToString()) };
        if (scopes.Length > 0) claims.Add(new Claim("scope", string.Join(" ", scopes)));
        var now = DateTime.UtcNow;
        if (subjectExpiration is { } expiration)
        {
            ttl = (int)Math.Min(ttl, Math.Floor((expiration - now).TotalSeconds));
            if (ttl <= 0) return Error("invalid_grant");
        }
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddSeconds(ttl),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        });
        var result = new Dictionary<string, object> { ["access_token"] = token, ["token_type"] = "Bearer", ["expires_in"] = ttl };
        if (grant == ExchangeGrant) result["issued_token_type"] = AccessTokenType;
        if (scopes.Length > 0) result["scope"] = string.Join(" ", scopes);
        return Results.Json(result);
    }
}
