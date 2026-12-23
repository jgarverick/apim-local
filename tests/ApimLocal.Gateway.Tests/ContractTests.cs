using System.Net;
using System.Net.Http.Json;
using ApimLocal.Configuration;
using ApimLocal.Contract;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ApimLocal.Tests;

/// <summary>
/// The gateway's side of src/Shared/GatewayContract.cs, which ApimLocal.Aspire.Hosting compiles too: the
/// variables it writes are the ones the gateway reads, and the endpoints it calls exist and need the key.
/// </summary>
public sealed class ContractTests
{
    [Fact]
    public void Variables_the_contract_names_are_the_ones_the_gateway_reads()
    {
        string Key(string section, string field) => GatewayContract.LocalSettings.Variable(section, 0, field).Replace("__", ":");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [Key(GatewayContract.LocalSettings.Backends, GatewayContract.LocalSettings.Name)] = "b",
            [Key(GatewayContract.LocalSettings.Backends, GatewayContract.LocalSettings.Url)] = "http://b",
            [Key(GatewayContract.LocalSettings.Apis, GatewayContract.LocalSettings.Name)] = "a",
            [Key(GatewayContract.LocalSettings.Apis, GatewayContract.LocalSettings.ServiceUrl)] = "http://a",
            [Key(GatewayContract.LocalSettings.NamedValues, GatewayContract.LocalSettings.Name)] = "n",
            [Key(GatewayContract.LocalSettings.NamedValues, GatewayContract.LocalSettings.Value)] = "v",
            [Key(GatewayContract.LocalSettings.Subscriptions, GatewayContract.LocalSettings.Name)] = "s",
            [Key(GatewayContract.LocalSettings.Subscriptions, GatewayContract.LocalSettings.Key)] = "k",
            [Key(GatewayContract.LocalSettings.Subscriptions, GatewayContract.LocalSettings.Scope)] = "all",
        }).Build();

        var settings = ConfigurationSettings.Read(configuration)!;
        Assert.Equal("http://b", settings["backends"]!["b"]!.ToString());
        Assert.Equal("http://a", settings["apis"]!["a"]!["serviceUrl"]!.ToString());
        Assert.Equal("v", settings["namedValues"]!["n"]!.ToString());
        Assert.Equal("k", settings["subscriptions"]![0]!["key"]!.ToString());
        Assert.Equal("all", settings["subscriptions"]![0]!["scope"]!.ToString());
    }

    [Fact]
    public async Task Endpoints_the_contract_names_exist_and_need_the_management_key()
    {
        const string key = "contract-key";
        await using var gateway = new GatewayHost(settings: new Dictionary<string, string?> { ["Gateway:ManagementKey"] = key });
        var token = TestContext.Current.CancellationToken;

        var health = await gateway.Client.GetAsync(GatewayContract.Endpoints.Health, token);
        Assert.Equal(GatewayContract.HealthStatus.Ok, JObject.Parse(await health.Content.ReadAsStringAsync(token))["status"]?.ToString());

        foreach (var path in new[] { GatewayContract.Endpoints.Reload, GatewayContract.Endpoints.RateLimitsReset, GatewayContract.Endpoints.UiSession })
        {
            var anonymous = await gateway.Client.PostAsync(path, null, token);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Add(GatewayContract.ManagementKeyHeader, key);
            var keyed = await gateway.Client.SendAsync(request, token);
            Assert.True(keyed.IsSuccessStatusCode, $"{path} returned {(int)keyed.StatusCode}");
        }

        foreach (var path in new[] { GatewayContract.Endpoints.Info, GatewayContract.Endpoints.Config, GatewayContract.Endpoints.Toggles })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await gateway.Client.GetAsync(path, token)).StatusCode);

            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(GatewayContract.ManagementKeyHeader, key);
            var keyed = await gateway.Client.SendAsync(request, token);
            Assert.True(keyed.IsSuccessStatusCode, $"{path} returned {(int)keyed.StatusCode}");
        }

        using var info = new HttpRequestMessage(HttpMethod.Get, GatewayContract.Endpoints.Info);
        info.Headers.Add(GatewayContract.ManagementKeyHeader, key);
        Assert.Equal(HttpStatusCode.OK, (await gateway.Client.SendAsync(info, token)).StatusCode);

        using var reset = new HttpRequestMessage(HttpMethod.Post, GatewayContract.Endpoints.RateLimitsReset);
        reset.Headers.Add(GatewayContract.ManagementKeyHeader, key);
        var resetBody = JObject.Parse(await (await gateway.Client.SendAsync(reset, token)).Content.ReadAsStringAsync(token));
        Assert.NotNull(resetBody["reset"]);
    }

    [Fact]
    public async Task Single_policy_toggles_preserve_bulk_api_and_return_current_state()
    {
        const string key = "toggle-key";
        await using var gateway = new GatewayHost(settings: new Dictionary<string, string?> { ["Gateway:ManagementKey"] = key });
        var token = TestContext.Current.CancellationToken;

        var bulk = await SendAsync(gateway, HttpMethod.Put, GatewayContract.Endpoints.Toggles, new { disabled = new[] { "bulk-a", "bulk-b" } }, key, token);
        Assert.Equal(HttpStatusCode.OK, bulk.StatusCode);
        Assert.Equal(["bulk-a", "bulk-b"], bulk.Disabled);

        var path = GatewayContract.Endpoints.TogglePolicy.Replace("{policy}", Uri.EscapeDataString("single-policy"), StringComparison.Ordinal);
        var single = await SendAsync(gateway, HttpMethod.Put, path, new { disabled = true }, key, token);
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        Assert.Equal(["bulk-a", "bulk-b", "single-policy"], single.Disabled);

        var turnedOn = await SendAsync(gateway, HttpMethod.Put, path, new { disabled = false }, key, token);
        Assert.Equal(HttpStatusCode.OK, turnedOn.StatusCode);
        Assert.Equal(["bulk-a", "bulk-b"], turnedOn.Disabled);
    }

    [Fact]
    public async Task Concurrent_bulk_and_single_policy_toggles_are_synchronized()
    {
        const string key = "toggle-concurrency-key";
        await using var gateway = new GatewayHost(settings: new Dictionary<string, string?> { ["Gateway:ManagementKey"] = key });
        var token = TestContext.Current.CancellationToken;
        var singlePath = GatewayContract.Endpoints.TogglePolicy.Replace("{policy}", "single-policy", StringComparison.Ordinal);

        var bulkWrites = Enumerable.Range(0, 25).Select(_ =>
            SendAsync(gateway, HttpMethod.Put, GatewayContract.Endpoints.Toggles, new { disabled = new[] { "bulk-policy" } }, key, token));
        var singleWrites = Enumerable.Range(0, 25).Select(_ =>
            SendAsync(gateway, HttpMethod.Put, singlePath, new { disabled = true }, key, token));

        var responses = await Task.WhenAll(bulkWrites.Concat(singleWrites));
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));

        var final = await SendAsync(gateway, HttpMethod.Get, GatewayContract.Endpoints.Toggles, body: null, key, token);
        Assert.True(
            final.Disabled.SequenceEqual(["bulk-policy"]) ||
            final.Disabled.SequenceEqual(["bulk-policy", "single-policy"]),
            $"Concurrent updates produced an impossible state: {string.Join(", ", final.Disabled)}");
    }

    private static async Task<(HttpStatusCode StatusCode, string[] Disabled)> SendAsync(
        GatewayHost gateway, HttpMethod method, string path, object? body, string key, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add(GatewayContract.ManagementKeyHeader, key);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await gateway.Client.SendAsync(request, token);
        var disabled = response.Content.Headers.ContentType?.MediaType == "application/json"
            ? JObject.Parse(await response.Content.ReadAsStringAsync(token))["disabled"]?.Values<string>().OfType<string>().ToArray() ?? []
            : [];
        return (response.StatusCode, disabled);
    }
}
