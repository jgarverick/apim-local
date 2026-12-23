using System.Net;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>The choose, return-response, mock-response and cors policies, through a real gateway and its echo backend.</summary>
public sealed class FlowPolicyTests
{
    private static async Task<GatewayHost> StartAsync(string inbound = "", string outbound = "", string? mockExample = null)
    {
        var artifacts = GatewayHost.CopyArtifacts();
        var policy = Path.Combine(artifacts, "apis", "telemetry", "operations", "get-item", "policy.xml");
        await File.WriteAllTextAsync(policy, $"""
            <policies>
              <inbound><base />{inbound}</inbound>
              <backend><base /></backend>
              <outbound><base />{outbound}</outbound>
              <on-error><base /></on-error>
            </policies>
            """, TestContext.Current.CancellationToken);

        if (mockExample is not null)
        {
            var spec = Path.Combine(artifacts, "apis", "telemetry", "specification.yaml");
            var text = (await File.ReadAllTextAsync(spec, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
            var original = "          description: The item.\n";
            Assert.Contains(original, text);
            var withExample = original
                + "          content:\n            application/json:\n              example:\n                " + mockExample + "\n";
            await File.WriteAllTextAsync(spec, text.Replace(original, withExample), TestContext.Current.CancellationToken);
        }

        return new GatewayHost(artifacts, captureTelemetry: false);
    }

    private static Task<HttpResponseMessage> SendAsync(GatewayHost gateway, string path = "/telemetry/items/1", HttpMethod? method = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        configure?.Invoke(request);
        return gateway.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<string> BodyAsync(HttpResponseMessage response)
        => await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private static string? Header(HttpResponseMessage response, string name)
        => response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    [Fact]
    public async Task Choose_runs_the_first_matching_when_and_skips_the_rest()
    {
        await using var gateway = await StartAsync("""
            <choose>
              <when condition="@(context.Request.MatchedParameters["id"] == "1")"><set-header name="x-branch" exists-action="override"><value>first</value></set-header></when>
              <when condition="@(true)"><set-header name="x-branch" exists-action="override"><value>second</value></set-header></when>
              <otherwise><set-header name="x-branch" exists-action="override"><value>otherwise</value></set-header></otherwise>
            </choose>
            """);

        var response = await SendAsync(gateway);

        Assert.Equal("first", (string?)JObject.Parse(await BodyAsync(response))["headers"]!["x-branch"]);
    }

    [Theory]
    [InlineData("1", "when")]
    [InlineData("2", "otherwise")]
    public async Task Choose_falls_back_to_otherwise_when_no_condition_holds(string id, string expected)
    {
        await using var gateway = await StartAsync("""
            <choose>
              <when condition="@(context.Request.MatchedParameters["id"] == "1")"><set-header name="x-branch" exists-action="override"><value>when</value></set-header></when>
              <otherwise><set-header name="x-branch" exists-action="override"><value>otherwise</value></set-header></otherwise>
            </choose>
            """);

        var response = await SendAsync(gateway, $"/telemetry/items/{id}");

        Assert.Equal(expected, (string?)JObject.Parse(await BodyAsync(response))["headers"]!["x-branch"]);
    }

    [Fact]
    public async Task Choose_without_a_matching_branch_or_otherwise_continues_the_pipeline()
    {
        await using var gateway = await StartAsync("""
            <choose>
              <when condition="@(false)"><set-status code="418" /></when>
            </choose>
            """);

        var response = await SendAsync(gateway);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("GET", (string?)JObject.Parse(await BodyAsync(response))["method"]);
    }

    [Fact]
    public async Task Return_response_builds_a_response_and_never_reaches_the_backend()
    {
        await using var gateway = await StartAsync("""
            <return-response>
              <set-status code="202" reason="Accepted" />
              <set-header name="x-made-here" exists-action="override"><value>yes</value></set-header>
              <set-body>made locally</set-body>
            </return-response>
            """);

        var response = await SendAsync(gateway);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("yes", Header(response, "x-made-here"));
        Assert.Equal("made locally", await BodyAsync(response));
    }

    [Fact]
    public async Task Mock_response_returns_the_example_from_the_specification()
    {
        await using var gateway = await StartAsync("<mock-response status-code=\"200\" content-type=\"application/json\" />", mockExample: "name: mocked");

        var response = await SendAsync(gateway);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("mocked", (string?)JObject.Parse(await BodyAsync(response))["name"]);
    }

    [Fact]
    public async Task Mock_response_without_a_defined_example_has_the_requested_status_and_no_body()
    {
        await using var gateway = await StartAsync("<mock-response status-code=\"404\" />");

        var response = await SendAsync(gateway);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(string.Empty, await BodyAsync(response));
    }

    private const string Cors = """
        <cors allow-credentials="false">
          <allowed-origins><origin>https://app.example</origin></allowed-origins>
          <allowed-methods preflight-result-max-age="300"><method>GET</method><method>POST</method></allowed-methods>
          <allowed-headers><header>x-custom</header></allowed-headers>
          <expose-headers><header>x-exposed</header></expose-headers>
        </cors>
        """;

    [Fact]
    public async Task Cors_adds_allow_origin_and_expose_headers_to_a_response_for_an_allowed_origin()
    {
        await using var gateway = await StartAsync(Cors);

        var response = await SendAsync(gateway, configure: r => r.Headers.Add("Origin", "https://app.example"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://app.example", Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("x-exposed", Header(response, "Access-Control-Expose-Headers"));
    }

    [Fact]
    public async Task Cors_does_not_add_headers_for_an_origin_that_is_not_allowed()
    {
        await using var gateway = await StartAsync(Cors);

        var response = await SendAsync(gateway, configure: r => r.Headers.Add("Origin", "https://evil.example"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Cors_wildcard_origin_answers_with_a_wildcard_unless_credentials_are_allowed()
    {
        await using var open = await StartAsync("<cors><allowed-origins><origin>*</origin></allowed-origins></cors>");
        await using var credentialed = await StartAsync("<cors allow-credentials=\"true\"><allowed-origins><origin>*</origin></allowed-origins></cors>");

        var openResponse = await SendAsync(open, configure: r => r.Headers.Add("Origin", "https://any.example"));
        var credentialedResponse = await SendAsync(credentialed, configure: r => r.Headers.Add("Origin", "https://any.example"));

        Assert.Equal("*", Header(openResponse, "Access-Control-Allow-Origin"));
        Assert.Equal("https://any.example", Header(credentialedResponse, "Access-Control-Allow-Origin"));
        Assert.Equal("true", Header(credentialedResponse, "Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task Cors_preflight_is_answered_by_the_gateway_without_calling_the_backend()
    {
        await using var gateway = await StartAsync(Cors);

        var response = await SendAsync(gateway, method: HttpMethod.Options, configure: r =>
        {
            r.Headers.Add("Origin", "https://app.example");
            r.Headers.Add("Access-Control-Request-Method", "GET");
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("https://app.example", Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("GET,POST", Header(response, "Access-Control-Allow-Methods"));
        Assert.Equal("x-custom", Header(response, "Access-Control-Allow-Headers"));
        Assert.Equal("300", Header(response, "Access-Control-Max-Age"));
        Assert.Equal(string.Empty, await BodyAsync(response));
    }

    [Fact]
    public async Task Cors_preflight_from_a_disallowed_origin_gets_no_allow_headers()
    {
        await using var gateway = await StartAsync(Cors);

        var response = await SendAsync(gateway, method: HttpMethod.Options, configure: r =>
        {
            r.Headers.Add("Origin", "https://evil.example");
            r.Headers.Add("Access-Control-Request-Method", "GET");
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Header(response, "Access-Control-Allow-Origin"));
        Assert.Null(Header(response, "Access-Control-Allow-Methods"));
    }
}
