using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>The set-header, set-query-parameter, set-body, set-status, rewrite-uri and find-and-replace policies, through a real gateway and its echo backend.</summary>
public sealed class MessagePolicyTests
{
    private static async Task<GatewayHost> StartAsync(string inbound = "", string outbound = "")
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
        return new GatewayHost(artifacts, captureTelemetry: false);
    }

    private static Task<HttpResponseMessage> SendAsync(GatewayHost gateway, string path = "/telemetry/items/1", HttpMethod? method = null, string? body = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
        configure?.Invoke(request);
        return gateway.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static async Task<JObject> EchoAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JObject.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    private static string? Header(JObject echo, string name)
        => ((JObject)echo["headers"]!).Properties().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))?.Value.ToString();

    [Fact]
    public async Task Set_header_actions_override_skip_append_and_delete_what_the_backend_receives()
    {
        await using var gateway = await StartAsync("""
            <set-header name="x-override" exists-action="override"><value>new</value></set-header>
            <set-header name="x-skip" exists-action="skip"><value>new</value></set-header>
            <set-header name="x-append" exists-action="append"><value>second</value></set-header>
            <set-header name="x-delete" exists-action="delete" />
            <set-header name="x-added" exists-action="skip"><value>added</value></set-header>
            """);

        var echo = await EchoAsync(await SendAsync(gateway, configure: r =>
        {
            r.Headers.Add("x-override", "old");
            r.Headers.Add("x-skip", "old");
            r.Headers.Add("x-append", "first");
            r.Headers.Add("x-delete", "gone");
        }));

        Assert.Equal("new", Header(echo, "x-override"));
        Assert.Equal("old", Header(echo, "x-skip"));
        Assert.Equal("first, second", Header(echo, "x-append"));
        Assert.Null(Header(echo, "x-delete"));
        Assert.Equal("added", Header(echo, "x-added"));
    }

    [Fact]
    public async Task Set_header_override_with_a_null_value_removes_the_header()
    {
        await using var gateway = await StartAsync("""
            <set-header name="x-null"><value>@((string)null)</value></set-header>
            """);

        var echo = await EchoAsync(await SendAsync(gateway, configure: r => r.Headers.Add("x-null", "present")));

        Assert.Null(Header(echo, "x-null"));
    }

    [Fact]
    public async Task Set_header_in_outbound_changes_the_response_rather_than_the_request()
    {
        await using var gateway = await StartAsync(outbound: """
            <set-header name="x-from-policy" exists-action="override"><value>out</value></set-header>
            """);

        var response = await SendAsync(gateway);

        Assert.Equal("out", response.Headers.GetValues("x-from-policy").Single());
        Assert.Null(Header(await EchoAsync(response), "x-from-policy"));
    }

    [Fact]
    public async Task Set_query_parameter_overrides_appends_and_deletes_parameters_sent_to_the_backend()
    {
        await using var gateway = await StartAsync("""
            <set-query-parameter name="a" exists-action="override"><value>new</value></set-query-parameter>
            <set-query-parameter name="b" exists-action="append"><value>2</value></set-query-parameter>
            <set-query-parameter name="c" exists-action="delete" />
            <set-query-parameter name="d" exists-action="skip"><value>skipped</value></set-query-parameter>
            """);

        var echo = await EchoAsync(await SendAsync(gateway, "/telemetry/items/1?a=old&b=1&c=gone&d=kept"));
        var query = (JObject)echo["query"]!;

        Assert.Equal("new", (string?)query["a"]);
        Assert.Equal("1,2", (string?)query["b"]);
        Assert.Null(query["c"]);
        Assert.Equal("kept", (string?)query["d"]);
    }

    [Fact]
    public async Task Set_body_replaces_the_request_body_with_the_evaluated_value()
    {
        await using var gateway = await StartAsync("""
            <set-body>@("method=" + context.Request.Method)</set-body>
            """);

        var echo = await EchoAsync(await SendAsync(gateway, body: "original"));

        Assert.Equal("method=GET", (string?)echo["body"]);
    }

    [Fact]
    public async Task Find_and_replace_replaces_every_occurrence_case_sensitively()
    {
        await using var gateway = await StartAsync("""
            <find-and-replace from="cat" to="dog" />
            """);

        var echo = await EchoAsync(await SendAsync(gateway, body: "cat Cat cat"));

        Assert.Equal("dog Cat dog", (string?)echo["body"]);
    }

    [Fact]
    public async Task Set_status_in_outbound_changes_the_response_status_and_reason()
    {
        await using var gateway = await StartAsync(outbound: """
            <set-status code="202" reason="Queued" />
            """);

        var response = await SendAsync(gateway);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Queued", response.ReasonPhrase);
    }

    [Fact]
    public async Task Rewrite_uri_substitutes_template_and_query_parameters_into_the_backend_path()
    {
        await using var gateway = await StartAsync("""
            <rewrite-uri template="/rewritten/{id}/{extra}" />
            """);

        var echo = await EchoAsync(await SendAsync(gateway, "/telemetry/items/42?extra=a%20b&keep=1"));

        Assert.EndsWith("/rewritten/42/a b", (string?)echo["path"]);
        // `extra` was consumed by the template, so only the unmatched parameter is copied.
        var query = (JObject)echo["query"]!;
        Assert.Equal("1", (string?)query["keep"]);
        Assert.Null(query["extra"]);
    }

    [Fact]
    public async Task Rewrite_uri_copy_unmatched_params_false_drops_the_original_query_and_uses_the_templates()
    {
        await using var gateway = await StartAsync("""
            <rewrite-uri template="/rewritten?fixed=yes" copy-unmatched-params="false" />
            """);

        var echo = await EchoAsync(await SendAsync(gateway, "/telemetry/items/1?drop=me"));
        var query = (JObject)echo["query"]!;

        Assert.Equal("yes", (string?)query["fixed"]);
        Assert.Null(query["drop"]);
    }
}
