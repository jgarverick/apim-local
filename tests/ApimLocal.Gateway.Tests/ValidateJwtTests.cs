using System.Net;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>The validate-jwt policy with symmetric keys, through a real gateway.</summary>
public sealed class ValidateJwtTests
{
    private static readonly byte[] KeyBytes = Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef");
    private static readonly string KeyBase64 = Convert.ToBase64String(KeyBytes);

    private static string Token(
        string? issuer = null,
        string? audience = null,
        DateTime? expires = null,
        DateTime? notBefore = null,
        IDictionary<string, object>? claims = null,
        byte[]? key = null) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = notBefore,
            Expires = expires ?? DateTime.UtcNow.AddHours(1),
            Claims = claims,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key ?? KeyBytes), SecurityAlgorithms.HmacSha256),
        });

    private static async Task<GatewayHost> StartAsync(string validateJwt)
    {
        var artifacts = GatewayHost.CopyArtifacts();
        var policy = Path.Combine(artifacts, "apis", "telemetry", "operations", "get-item", "policy.xml");
        await File.WriteAllTextAsync(policy, $"""
            <policies>
              <inbound><base />{validateJwt}</inbound>
              <backend><base /></backend>
              <outbound><base /></outbound>
              <on-error><base /></on-error>
            </policies>
            """, TestContext.Current.CancellationToken);
        return new GatewayHost(artifacts, captureTelemetry: false);
    }

    private static Task<HttpResponseMessage> GetAsync(GatewayHost gateway, string? authorization = null, string path = "/telemetry/items/1")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return gateway.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static string Policy(string attributes = "", string children = "") => $"""
        <validate-jwt {attributes}>
          <issuer-signing-keys><key>{KeyBase64}</key></issuer-signing-keys>
          {children}
        </validate-jwt>
        """;

    [Fact]
    public async Task A_missing_token_is_rejected_with_401()
    {
        await using var gateway = await StartAsync(Policy());

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway)).StatusCode);
    }

    [Fact]
    public async Task A_valid_bearer_token_is_accepted_and_a_wrongly_signed_or_expired_one_is_not()
    {
        await using var gateway = await StartAsync(Policy());

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, $"Bearer {Token()}")).StatusCode);

        var otherKey = Encoding.UTF8.GetBytes("ffffffffffffffffffffffffffffffff");
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {Token(key: otherKey)}")).StatusCode);

        var expired = Token(notBefore: DateTime.UtcNow.AddHours(-2), expires: DateTime.UtcNow.AddHours(-1));
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {expired}")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, "Bearer not-a-jwt")).StatusCode);
    }

    [Fact]
    public async Task Audience_and_issuer_must_match_when_configured()
    {
        await using var gateway = await StartAsync(Policy(children: """
            <audiences><audience>api://local</audience></audiences>
            <issuers><issuer>https://issuer.test</issuer></issuers>
            """));

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, $"Bearer {Token("https://issuer.test", "api://local")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {Token("https://issuer.test", "api://other")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {Token("https://evil.test", "api://local")}")).StatusCode);
    }

    [Fact]
    public async Task Required_claims_honour_match_all_and_any()
    {
        await using var gateway = await StartAsync(Policy(children: """
            <required-claims>
              <claim name="roles" match="all" separator=","><value>read</value><value>write</value></claim>
              <claim name="tier" match="any"><value>gold</value><value>silver</value></claim>
            </required-claims>
            """));

        string WithClaims(string roles, string? tier)
        {
            var claims = new Dictionary<string, object> { ["roles"] = roles };
            if (tier is not null) claims["tier"] = tier;
            return Token(claims: claims);
        }

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, $"Bearer {WithClaims("read,write,admin", "silver")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {WithClaims("read", "silver")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {WithClaims("read,write", "bronze")}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {WithClaims("read,write", null)}")).StatusCode);
    }

    [Fact]
    public async Task Failure_code_and_message_are_configurable()
    {
        await using var gateway = await StartAsync(Policy("failed-validation-httpcode=\"403\" failed-validation-error-message=\"no entry\""));

        var response = await GetAsync(gateway);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("no entry", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Require_scheme_rejects_other_schemes()
    {
        await using var gateway = await StartAsync(Policy("require-scheme=\"Token\""));
        var token = Token();

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, $"Token {token}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, $"Bearer {token}")).StatusCode);
    }
}
