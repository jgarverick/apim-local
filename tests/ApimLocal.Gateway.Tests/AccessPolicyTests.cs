using System.Net;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>The check-header, rate-limit, rate-limit-by-key and ip-filter policies, through a real gateway.</summary>
public sealed class AccessPolicyTests
{
    private static async Task<GatewayHost> StartAsync(string inbound)
    {
        var artifacts = GatewayHost.CopyArtifacts();
        var policy = Path.Combine(artifacts, "apis", "telemetry", "operations", "get-item", "policy.xml");
        await File.WriteAllTextAsync(policy, $"""
            <policies>
              <inbound><base />{inbound}</inbound>
              <backend><base /></backend>
              <outbound><base /></outbound>
              <on-error><base /></on-error>
            </policies>
            """, TestContext.Current.CancellationToken);
        return new GatewayHost(artifacts, captureTelemetry: false);
    }

    private static Task<HttpResponseMessage> GetAsync(GatewayHost gateway, string path = "/telemetry/items/1", Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        configure?.Invoke(request);
        return gateway.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Check_header_rejects_a_missing_or_wrong_value_and_accepts_an_allowed_one_ignoring_case()
    {
        await using var gateway = await StartAsync("""
            <check-header name="x-role" failed-check-httpcode="403" failed-check-error-message="nope">
              <value>Admin</value>
            </check-header>
            """);

        var missing = await GetAsync(gateway);
        Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
        Assert.Contains("nope", await missing.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.Forbidden, (await GetAsync(gateway, configure: r => r.Headers.Add("x-role", "guest"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, configure: r => r.Headers.Add("x-role", "admin"))).StatusCode);
    }

    [Fact]
    public async Task Check_header_ignore_case_false_makes_values_case_sensitive_and_defaults_to_401()
    {
        await using var gateway = await StartAsync("""
            <check-header name="x-role" ignore-case="false"><value>Admin</value></check-header>
            """);

        Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync(gateway, configure: r => r.Headers.Add("x-role", "admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, configure: r => r.Headers.Add("x-role", "Admin"))).StatusCode);
    }

    [Fact]
    public async Task Rate_limit_returns_429_with_retry_after_once_the_calls_are_used()
    {
        await using var gateway = await StartAsync("""
            <rate-limit calls="2" renewal-period="60" remaining-calls-header-name="x-remaining" total-calls-header-name="x-total" />
            """);

        var first = await GetAsync(gateway);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("1", first.Headers.GetValues("x-remaining").Single());
        Assert.Equal("2", first.Headers.GetValues("x-total").Single());
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway)).StatusCode);

        var limited = await GetAsync(gateway);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var retryAfter = int.Parse(limited.Headers.GetValues("Retry-After").Single());
        Assert.InRange(retryAfter, 1, 60);
    }

    [Fact]
    public async Task Rate_limit_by_key_counts_each_key_separately_and_a_false_increment_condition_never_counts()
    {
        await using var gateway = await StartAsync("""
            <rate-limit-by-key calls="1" renewal-period="60" counter-key="@(context.Request.Headers.GetValueOrDefault("x-client", "none"))" />
            """);

        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, configure: r => r.Headers.Add("x-client", "a"))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(gateway, configure: r => r.Headers.Add("x-client", "a"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(gateway, configure: r => r.Headers.Add("x-client", "b"))).StatusCode);

        await using var conditional = await StartAsync("""
            <rate-limit calls="1" renewal-period="60" increment-condition="@(false)" />
            """);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(conditional)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(conditional)).StatusCode);
    }

    [Theory]
    [InlineData("""<ip-filter action="allow"><address>127.0.0.1</address></ip-filter>""", HttpStatusCode.OK)]
    [InlineData("""<ip-filter action="allow"><address-range from="127.0.0.0" to="127.0.0.255" /></ip-filter>""", HttpStatusCode.OK)]
    [InlineData("""<ip-filter action="allow"><address>10.0.0.1</address></ip-filter>""", HttpStatusCode.Forbidden)]
    [InlineData("""<ip-filter action="forbid"><address>127.0.0.1</address></ip-filter>""", HttpStatusCode.Forbidden)]
    [InlineData("""<ip-filter action="forbid"><address-range from="10.0.0.1" to="10.0.0.9" /></ip-filter>""", HttpStatusCode.OK)]
    public async Task Ip_filter_allows_or_forbids_the_loopback_caller(string policy, HttpStatusCode expected)
    {
        await using var gateway = await StartAsync(policy);

        Assert.Equal(expected, (await GetAsync(gateway)).StatusCode);
    }
}
