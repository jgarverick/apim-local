using System.Net;
using ApimLocal.Configuration;
using ApimLocal.Local;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

public sealed class HealthAndValidateTests
{
    [Fact]
    public async Task Health_is_unavailable_until_a_load_succeeds()
    {
        var missing = Path.Combine(Path.GetTempPath(), "apim-local-tests", Guid.NewGuid().ToString("n"), "artifacts");
        await using var gateway = new GatewayHost(missing);

        var response = await gateway.Client.GetAsync("/_local/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = JObject.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("unavailable", body["status"]?.ToString());
        Assert.Equal(1, body["errors"]?.Value<int>());
    }

    [Fact]
    public async Task Health_is_degraded_while_a_reload_fails_and_ok_after_a_fix()
    {
        await using var gateway = new GatewayHost();
        var policy = Path.Combine(gateway.Artifacts, "apis", "telemetry", "policy.xml");
        var good = await File.ReadAllTextAsync(policy, TestContext.Current.CancellationToken);
        var store = gateway.Services.GetRequiredService<ConfigStore>();

        await File.WriteAllTextAsync(policy, good.Replace("</inbound>", "<set-header name=\"x\"><value>@(context.Nope)</value></set-header></inbound>"),
            TestContext.Current.CancellationToken);
        await store.ReloadAsync("test");

        var degraded = await gateway.Client.GetAsync("/_local/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, degraded.StatusCode);
        var body = JObject.Parse(await degraded.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("degraded", body["status"]?.ToString());
        Assert.Equal(1, body["errors"]?.Value<int>());

        await File.WriteAllTextAsync(policy, good, TestContext.Current.CancellationToken);
        await store.ReloadAsync("test");
        var ok = JObject.Parse(await gateway.Client.GetStringAsync("/_local/health", TestContext.Current.CancellationToken));
        Assert.Equal("ok", ok["status"]?.ToString());
    }

    [Fact]
    public async Task A_failed_reload_keeps_serving_requests_from_the_previous_configuration()
    {
        await using var gateway = new GatewayHost();
        var policy = Path.Combine(gateway.Artifacts, "apis", "telemetry", "policy.xml");
        var good = await File.ReadAllTextAsync(policy, TestContext.Current.CancellationToken);
        var store = gateway.Services.GetRequiredService<ConfigStore>();
        var previous = store.Current;

        await File.WriteAllTextAsync(policy, good.Replace("</inbound>", "<set-header name=\"x\"><value>@(context.Nope)</value></set-header></inbound>"),
            TestContext.Current.CancellationToken);
        await store.ReloadAsync("test");

        Assert.NotEmpty(store.LoadErrors);
        Assert.Same(previous, store.Current);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/telemetry/items/1");
        request.Headers.Add("Ocp-Apim-Subscription-Key", GatewayHost.SubscriptionKey);
        var response = await gateway.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Validate_passes_a_clean_folder_and_reports_a_broken_expression_with_its_file_and_line()
    {
        await using var gateway = new GatewayHost();
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(0, ValidateCommand.Run(gateway.Services, output, errors));
        Assert.Contains("OK: 1 API(s), 3 operation(s)", output.ToString());

        var policy = Path.Combine(gateway.Artifacts, "apis", "telemetry", "operations", "get-item", "policy.xml");
        var lines = (await File.ReadAllLinesAsync(policy, TestContext.Current.CancellationToken)).ToList();
        var line = lines.FindIndex(l => l.Contains("<when condition")) + 1;
        lines[line - 1] = lines[line - 1].Replace("context.Request.MatchedParameters", "context.Request.Nope");
        await File.WriteAllLinesAsync(policy, lines, TestContext.Current.CancellationToken);

        errors = new StringWriter();
        Assert.Equal(1, ValidateCommand.Run(gateway.Services, new StringWriter(), errors));
        var text = errors.ToString();
        Assert.Contains($"get-item/policy.xml:{line}", text.Replace('\\', '/'));
        Assert.Contains("Nope", text);
        Assert.Contains("Failed: 1 error(s).", text);
    }
}
