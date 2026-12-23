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
    private const string ToggledPolicy = "rate-limit-by-key";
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

    [Fact]
    public async Task Effective_policy_command_returns_the_merged_policy()
    {
        var result = await RunAsync("apim-local-effective-policy", ("operation", "catalog/get-item"));
        Assert.True(result.Success, result.Message);
        // The API's policy and the operation's policy, merged.
        Assert.Contains("catalog-backend", result.Data!.Value);
        Assert.Contains("return-response", result.Data.Value);
        Assert.DoesNotContain("__source", result.Data.Value);

        Assert.False((await RunAsync("apim-local-effective-policy", ("operation", "catalog/nope"))).Success);
    }

    [Fact]
    public async Task Toggle_policy_command_turns_a_policy_off_and_on()
    {
        // The rate limit isn't what the other tests check, so they can run while it's off.
        var off = await RunAsync("apim-local-toggle-policy", ("policy", ToggledPolicy), ("state", "off"));
        Assert.True(off.Success, off.Message);
        Assert.Equal($"{ToggledPolicy} is off. Turned off now: {ToggledPolicy}.", off.Message);

        var on = await RunAsync("apim-local-toggle-policy", ("policy", ToggledPolicy), ("state", "on"));
        Assert.Equal($"{ToggledPolicy} is on. No policies are turned off.", on.Message);

        Assert.False((await RunAsync("apim-local-toggle-policy", ("policy", "nope"), ("state", "off"))).Success);
    }

    [Fact]
    public async Task Mint_token_command_returns_a_token_with_the_subject_and_roles()
    {
        var result = await RunAsync("apim-local-mint-token", ("subject", "casey"), ("roles", "reader, writer"));
        Assert.True(result.Success, result.Message);
        var payload = result.Data!.Value.Split('.')[1].Replace('-', '+').Replace('_', '/');
        var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '='))).RootElement;
        Assert.Equal("casey", claims.GetProperty("sub").GetString());
        Assert.Equal(["reader", "writer"], claims.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task Discovery_file_lets_an_editor_connect_and_disappears_when_the_gateway_stops()
    {
        var token = TestContext.Current.CancellationToken;
        var entry = await WaitForEntryAsync(present: true);
        Assert.Equal("project", entry!.Mode);
        Assert.Equal(Environment.ProcessId, entry.AppHostProcessId);

        using var client = new HttpClient();
        client.DefaultRequestHeaders.Add("X-ApimLocal-Key", entry.ManagementKey);
        var info = JsonDocument.Parse(await client.GetStringAsync(entry.Url + "/_local/api/info", token)).RootElement;
        Assert.Equal(entry.ProcessId, info.GetProperty("processId").GetInt32());
        Assert.Equal("policy", info.GetProperty("expressionSourceMapping").GetString());

        var commands = App.Services.GetRequiredService<ResourceCommandService>();
        await commands.ExecuteCommandAsync("apim", KnownResourceCommands.StopCommand, token);
        await WaitForEntryAsync(present: false);

        await commands.ExecuteCommandAsync("apim", KnownResourceCommands.StartCommand, token);
        var restarted = await WaitForEntryAsync(present: true);
        Assert.NotEqual(entry.ProcessId, restarted!.ProcessId);
        await App.ResourceNotifications.WaitForResourceHealthyAsync("apim", token);
    }

    private Task<ExecuteCommandResult> RunAsync(string command, params (string Name, string Value)[] arguments)
        => App.Services.GetRequiredService<ResourceCommandService>().ExecuteCommandAsync("apim", command,
            new InteractionInputCollection(arguments.Select(a => new InteractionInput { Name = a.Name, InputType = InputType.Text, Value = a.Value }).ToList()),
            TestContext.Current.CancellationToken);

    /// <summary>This AppHost's gateway in the discovery file, once it's there, or null once it's gone.</summary>
    private async Task<DiscoveryEntry?> WaitForEntryAsync(bool present)
    {
        var gateway = App.Services.GetRequiredService<DistributedApplicationModel>().Resources.OfType<IApimLocalResource>().Single();
        var file = DiscoveryFile.PathFor(gateway.Settings.ArtifactsPath)!;
        for (var deadline = DateTime.UtcNow.AddMinutes(2); DateTime.UtcNow < deadline; await Task.Delay(200, TestContext.Current.CancellationToken))
        {
            var entry = DiscoveryFile.Read(file).FirstOrDefault(e => e.AppHostProcessId == Environment.ProcessId);
            if (entry is not null == present) return entry;
        }
        throw new TimeoutException($"{file} never {(present ? "had" : "lost")} this gateway.");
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
