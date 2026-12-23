using System.Net;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Testing;
using Xunit;

namespace ApimLocal.AzureApiManagement.Tests;

/// <summary>
/// Runs samples/aspire-azure-apim end to end, with the gateway as the project in this repository, so the tests
/// need no container runtime and no Azure subscription.
/// </summary>
public sealed class SampleTests(SampleFixture sample) : IClassFixture<SampleFixture>
{
    [Fact]
    public async Task Modeled_product_requires_its_subscription_key()
        => Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync("/catalog/items", key: null)).StatusCode);

    [Fact]
    public async Task Modeled_api_runs_its_policy_and_fragment_and_reaches_its_backend()
    {
        var response = await SendAsync("/catalog/items", SampleFixture.Key);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Equal(3, body.GetProperty("items").GetArrayLength());
        // The fragment sets the header that the Catalog echoes back.
        Assert.False(string.IsNullOrEmpty(body.GetProperty("subscription").GetString()));
    }

    [Fact]
    public async Task Modeled_operation_runs_its_own_policy_with_a_named_value()
    {
        var found = await SendAsync("/catalog/items/1", SampleFixture.Key);
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("contoso-apis", found.Headers.GetValues("x-served-by").Single());
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync("/catalog/items/0", SampleFixture.Key)).StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(string path, string? key)
    {
        using var client = sample.App.CreateHttpClient("apim");
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (key is not null) request.Headers.Add("Ocp-Apim-Subscription-Key", key);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }
}

/// <summary>Starts the sample once for every test in <see cref="SampleTests"/>.</summary>
public sealed class SampleFixture : IAsyncLifetime
{
    public const string Key = "bridge-test-key";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(8);

    public DistributedApplication App { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(StartTimeout);
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.AzureApimAppHost>(
            new[] { "ApimLocal:Mode=project", $"Parameters:apim-storefront-key={Key}" }, timeout.Token);
        App = await builder.BuildAsync(timeout.Token);
        await App.StartAsync(timeout.Token);
        await App.ResourceNotifications.WaitForResourceHealthyAsync("apim", timeout.Token);
        await App.ResourceNotifications.WaitForResourceAsync("catalog", KnownResourceStates.Running, timeout.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (App is null) return; // InitializeAsync failed, which is the error to report.
        var dispose = App.DisposeAsync().AsTask();
        if (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMinutes(1))) != dispose)
            throw new TimeoutException("Stopping the sample took longer than a minute.");
    }
}
