using System.Net;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ApimLocal.Aspire.Tests;

/// <summary>
/// Runs samples/aspire-apim-local end to end. The gateway runs as the project in this repository, so the tests
/// need no container runtime and test the gateway code in the same commit.
/// </summary>
public sealed class SampleTests : IAsyncLifetime
{
    private const string Key = "sample-test-key";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(4);

    private DistributedApplication _app = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            new[] { "ApimLocal:Mode=project", $"Parameters:apim-key={Key}" },
            TestContext.Current.CancellationToken);
        _app = await builder.BuildAsync(TestContext.Current.CancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(StartTimeout);
        await _app.StartAsync(timeout.Token);
        await _app.ResourceNotifications.WaitForResourceHealthyAsync("apim", timeout.Token);
        await _app.ResourceNotifications.WaitForResourceAsync("storefront", KnownResourceStates.Running, timeout.Token);
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    [Fact]
    public async Task Gateway_requires_the_subscription_key_and_forwards_to_the_catalog()
    {
        using var client = _app.CreateHttpClient("apim");

        var anonymous = await client.GetAsync("/catalog/items", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog/items");
        request.Headers.Add("Ocp-Apim-Subscription-Key", Key);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("apim-local", response.Headers.GetValues("x-served-by").Single());

        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal("local-dev", body.GetProperty("subscription").GetString());
        Assert.Equal(3, body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Operation_policy_rejects_an_invalid_id()
    {
        using var client = _app.CreateHttpClient("apim");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog/items/0");
        request.Headers.Add("Ocp-Apim-Subscription-Key", Key);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Storefront_calls_the_catalog_through_the_gateway_with_its_reference()
    {
        using var client = _app.CreateHttpClient("storefront");
        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.Equal("local-dev", JsonDocument.Parse(text).RootElement.GetProperty("subscription").GetString());
    }

    [Fact]
    public async Task Management_api_requires_the_generated_key()
    {
        using var client = _app.CreateHttpClient("apim");
        var response = await client.PostAsync("/_local/api/reload", content: null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Reload_and_reset_commands_succeed()
    {
        var commands = _app.Services.GetRequiredService<ResourceCommandService>();

        var reload = await commands.ExecuteCommandAsync("apim", "apim-local-reload", TestContext.Current.CancellationToken);
        Assert.True(reload.Success, reload.Message);

        var reset = await commands.ExecuteCommandAsync("apim", "apim-local-reset-rate-limits", TestContext.Current.CancellationToken);
        Assert.True(reset.Success, reset.Message);
        Assert.StartsWith("Reset ", reset.Message);
    }
}
