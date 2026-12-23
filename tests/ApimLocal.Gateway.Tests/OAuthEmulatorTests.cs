using System.Net;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

public sealed class OAuthEmulatorTests
{
    private const string TokenPath = "/_local/oauth/token";
    private const string Audience = "api://backend";
    private const string ExchangeGrant = "urn:ietf:params:oauth:grant-type:token-exchange";
    private const string AccessTokenType = "urn:ietf:params:oauth:token-type:access_token";

    private static GatewayHost StartGateway(bool withClient = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "apim-local-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(directory);
        var settings = Path.Combine(directory, "local.yaml");
        File.WriteAllText(settings, """
            namedValues:
              jwt-signing-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
              jwt-issuer: https://apim-local.test
              jwt-audience: api://subject
            """ + (withClient ? """

            oauthEmulator:
              clients:
                - clientId: test-client
                  clientSecret: test-secret
                  audiences: [api://backend]
                  scopes: [read, write]
            """ : string.Empty));
        return new GatewayHost(settings: new Dictionary<string, string?> { ["Gateway:LocalSettingsPath"] = settings });
    }

    private static Task<HttpResponseMessage> PostAsync(GatewayHost gateway, params (string Name, string Value)[] form)
        => gateway.Client.PostAsync(TokenPath,
            new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))),
            TestContext.Current.CancellationToken);

    private static (string, string)[] ClientCredentials(params (string, string)[] extra)
        => new[] { ("grant_type", "client_credentials"), ("client_id", "test-client"), ("client_secret", "test-secret"), ("audience", Audience) }
            .Concat(extra).ToArray();

    private static (string, string)[] Exchange(string subjectToken)
        => ClientCredentials(("subject_token", subjectToken), ("subject_token_type", AccessTokenType))
            .Select(f => f.Item1 == "grant_type" ? (f.Item1, ExchangeGrant) : f).ToArray();

    private static async Task<JObject> ReadAsync(HttpResponseMessage response)
        => JObject.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    private static async Task<string> MintSubjectTokenAsync(GatewayHost gateway, string query)
        => (await ReadAsync(await gateway.Client.GetAsync("/_local/token" + query, TestContext.Current.CancellationToken)))["access_token"]!.ToString();

    [Fact]
    public async Task Is_not_found_when_no_clients_are_configured()
    {
        await using var gateway = StartGateway(withClient: false);

        var response = await PostAsync(gateway, ClientCredentials());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Client_credentials_issues_a_signed_token_for_the_client()
    {
        await using var gateway = StartGateway();

        var response = await PostAsync(gateway, ClientCredentials(("scope", "read write")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = await ReadAsync(response);
        Assert.Equal("Bearer", body["token_type"]?.ToString());
        Assert.Equal(300, body["expires_in"]?.Value<int>());
        Assert.Equal("read write", body["scope"]?.ToString());

        var jwt = new JsonWebToken(body["access_token"]!.ToString());
        Assert.Equal("test-client", jwt.Subject);
        Assert.Equal("https://apim-local.test", jwt.Issuer);
        Assert.Contains(Audience, jwt.Audiences);
        Assert.Equal("read write", jwt.GetClaim("scope").Value);
    }

    [Theory]
    [InlineData("client_id", "other-client", "invalid_client")]
    [InlineData("client_secret", "wrong", "invalid_client")]
    [InlineData("grant_type", "password", "unsupported_grant_type")]
    [InlineData("audience", "api://other", "invalid_target")]
    public async Task Rejects_a_bad_form_value_with_the_oauth_error_code(string field, string value, string error)
    {
        await using var gateway = StartGateway();

        var form = ClientCredentials().Select(f => f.Item1 == field ? (f.Item1, value) : f).ToArray();
        var response = await PostAsync(gateway, form);
        Assert.Equal(error == "invalid_client" ? HttpStatusCode.Unauthorized : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, (await ReadAsync(response))["error"]?.ToString());
    }

    [Fact]
    public async Task A_failed_client_authentication_asks_for_basic_credentials()
    {
        await using var gateway = StartGateway();

        var response = await PostAsync(gateway, ClientCredentials().Select(f => f.Item1 == "client_secret" ? (f.Item1, "wrong") : f).ToArray());
        Assert.Contains(response.Headers.WwwAuthenticate, h => h.Scheme == "Basic");
    }

    [Fact]
    public async Task Rejects_a_scope_the_client_does_not_have()
    {
        await using var gateway = StartGateway();

        var response = await PostAsync(gateway, ClientCredentials(("scope", "read admin")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_scope", (await ReadAsync(response))["error"]?.ToString());
    }

    [Fact]
    public async Task Rejects_a_repeated_form_field()
    {
        await using var gateway = StartGateway();

        var response = await PostAsync(gateway, ClientCredentials(("scope", "read"), ("scope", "write")));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await ReadAsync(response))["error"]?.ToString());
    }

    [Fact]
    public async Task Rejects_a_body_that_is_not_form_encoded()
    {
        await using var gateway = StartGateway();

        var response = await gateway.Client.PostAsync(TokenPath,
            new StringContent("{}", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await ReadAsync(response))["error"]?.ToString());
    }

    [Fact]
    public async Task Accepts_basic_client_authentication_but_not_combined_with_form_credentials()
    {
        await using var gateway = StartGateway();
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-client:test-secret"));

        using var accepted = new HttpRequestMessage(HttpMethod.Post, TokenPath)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["audience"] = Audience }),
        };
        accepted.Headers.TryAddWithoutValidation("Authorization", $"Basic {basic}");
        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.SendAsync(accepted, TestContext.Current.CancellationToken)).StatusCode);

        using var both = new HttpRequestMessage(HttpMethod.Post, TokenPath)
        {
            Content = new FormUrlEncodedContent(ClientCredentials().Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))),
        };
        both.Headers.TryAddWithoutValidation("Authorization", $"Basic {basic}");
        var rejected = await gateway.Client.SendAsync(both, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal("invalid_client", (await ReadAsync(rejected))["error"]?.ToString());
    }

    [Fact]
    public async Task Token_exchange_keeps_the_subject_and_never_outlives_the_subject_token()
    {
        await using var gateway = StartGateway();
        var subjectToken = await MintSubjectTokenAsync(gateway, "?sub=alice&ttl=20&aud=api://subject&iss=https://apim-local.test");

        var response = await PostAsync(gateway, Exchange(subjectToken));
        var body = await ReadAsync(response);
        Assert.True(response.IsSuccessStatusCode, body.ToString());
        Assert.Equal(AccessTokenType, body["issued_token_type"]?.ToString());
        Assert.InRange(body["expires_in"]!.Value<int>(), 1, 20);

        var issued = new JsonWebToken(body["access_token"]!.ToString());
        Assert.Equal("alice", issued.Subject);
        Assert.True(issued.ValidTo <= new JsonWebToken(subjectToken).ValidTo);
    }

    [Fact]
    public async Task Token_exchange_rejects_an_expired_or_foreign_subject_token()
    {
        await using var gateway = StartGateway();
        var expired = await MintSubjectTokenAsync(gateway, "?aud=api://subject&iss=https://apim-local.test&ttl=-120");
        var wrongAudience = await MintSubjectTokenAsync(gateway, "?aud=api://other&iss=https://apim-local.test");

        foreach (var subjectToken in new[] { expired, wrongAudience, "not-a-jwt" })
        {
            var response = await PostAsync(gateway, Exchange(subjectToken));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_grant", (await ReadAsync(response))["error"]?.ToString());
        }
    }

    [Fact]
    public async Task Subject_token_fields_are_only_valid_for_token_exchange()
    {
        await using var gateway = StartGateway();

        var response = await PostAsync(gateway, ClientCredentials(("subject_token", "x"), ("subject_token_type", AccessTokenType)));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_request", (await ReadAsync(response))["error"]?.ToString());
    }
}
