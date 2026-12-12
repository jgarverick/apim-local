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
public sealed class SampleTests(SampleFixture sample) : IClassFixture<SampleFixture>
{
    private const string Key = SampleFixture.Key;
    private DistributedApplication App => sample.App;

    [Fact]
    public async Task Gateway_requires_the_subscription_key_and_forwards_to_the_catalog()
    {
        using var client = App.CreateHttpClient("apim");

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
        using var client = App.CreateHttpClient("apim");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/catalog/items/0");
        request.Headers.Add("Ocp-Apim-Subscription-Key", Key);
        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Storefront_calls_the_catalog_through_the_gateway_with_its_reference()
    {
        using var client = App.CreateHttpClient("storefront");
        var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, text);
        Assert.Equal("local-dev", JsonDocument.Parse(text).RootElement.GetProperty("subscription").GetString());
    }

    [Fact]
    public async Task Management_api_requires_the_generated_key()
    {
        using var client = App.CreateHttpClient("apim");
        var response = await client.PostAsync("/_local/api/reload", content: null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Reload_and_reset_commands_succeed()
    {
        var commands = App.Services.GetRequiredService<ResourceCommandService>();

        var reload = await commands.ExecuteCommandAsync("apim", "apim-local-reload", TestContext.Current.CancellationToken);
        Assert.True(reload.Success, reload.Message);

        var reset = await commands.ExecuteCommandAsync("apim", "apim-local-reset-rate-limits", TestContext.Current.CancellationToken);
        Assert.True(reset.Success, reset.Message);
        Assert.StartsWith("Reset ", reset.Message);
    }
}

/// <summary>Starts the sample once for every test in <see cref="SampleTests"/>.</summary>
public sealed class SampleFixture : IAsyncLifetime
{
    public const string Key = "sample-test-key";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(8);

    public DistributedApplication App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(StartTimeout);
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AppHost>(
            new[] { "ApimLocal:Mode=project", $"Parameters:apim-key={Key}" }, timeout.Token);
        App = await builder.BuildAsync(timeout.Token);

        await App.StartAsync(timeout.Token);
        await App.ResourceNotifications.WaitForResourceHealthyAsync("apim", timeout.Token);
        await App.ResourceNotifications.WaitForResourceAsync("storefront", KnownResourceStates.Running, timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        // Stopping the app stops the gateway and the services. If that ever hangs, fail here instead of
        // holding the test run open.
        var dispose = App.DisposeAsync().AsTask();
        if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMinutes(1))) != dispose)
            throw new TimeoutException("Stopping the sample took longer than a minute.");
    }
}
