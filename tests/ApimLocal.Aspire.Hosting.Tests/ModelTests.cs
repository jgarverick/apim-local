using ApimLocal.Contract;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace ApimLocal.Aspire.Tests;

/// <summary>The app model the hosting package builds, checked without starting anything.</summary>
public sealed class ModelTests
{
    private static IDistributedApplicationBuilder Builder() => DistributedApplication.CreateBuilder(Array.Empty<string>());

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResource resource)
    {
        var environment = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, environment);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return environment;
    }

    [Fact]
    public void Container_uses_the_image_at_the_package_version_and_listens_on_8080()
    {
        var builder = Builder();
        var apim = builder.AddApimLocal("apim", port: 5180);

        var image = Assert.Single(apim.Resource.Annotations.OfType<ContainerImageAnnotation>());
        Assert.Equal(GatewayContract.Image, image.Image);
        Assert.Equal(ApimLocalResource.ImageTag, image.Tag);

        var endpoint = Assert.Single(apim.Resource.Annotations.OfType<EndpointAnnotation>());
        Assert.Equal(GatewayContract.ContainerPort, endpoint.TargetPort);
        Assert.Equal(5180, endpoint.Port);

        Assert.Contains(apim.Resource.Annotations, a => a is ManifestPublishingCallbackAnnotation);
        Assert.Contains(apim.Resource.Annotations, a => a is HealthCheckAnnotation);
    }

    [Theory]
    [InlineData("1.2.0", "1.2.0", false)]
    [InlineData("1.2.0+abc123", "1.2.0", false)]
    [InlineData("1.2.1-alpha.0.4+abc123", "latest", false)]
    [InlineData(null, "latest", false)]
    public void Image_tag_follows_the_package_version(string? informationalVersion, string expected, bool isTaggedBuild)
        => Assert.Equal(expected, ApimLocalResource.TagFor(informationalVersion, isTaggedBuild));

    [Fact]
    public async Task Settings_become_indexed_ApimLocal_variables()
    {
        var builder = Builder();
        var catalog = builder.AddContainer("catalog", "nginx").WithHttpEndpoint(targetPort: 80, name: "http");
        var signingKey = builder.AddParameter("signing-key", "secret-value", secret: true);
        var key = builder.AddParameter("apim-key", "k1", secret: true);

        var apim = builder.AddApimLocalTool("apim")
            .WithArtifacts("artifacts")
            .WithSettingsFile("apim-local.yaml")
            .WithBackend("catalog-backend", catalog)
            .WithApiServiceUrl("catalog", catalog)
            .WithNamedValue("jwt-signing-key", signingKey)
            .WithNamedValue("environment", "local")
            .WithSubscription("local-dev", key, scope: "all");

        var environment = await EnvironmentAsync(apim.Resource);

        Assert.Equal(Path.GetFullPath("artifacts", builder.AppHostDirectory), environment[GatewayContract.Settings.ConfigPath]);
        Assert.Equal(Path.GetFullPath("apim-local.yaml", builder.AppHostDirectory), environment[GatewayContract.Settings.LocalSettingsPath]);
        Assert.Same(apim.Resource.ManagementKey, environment[GatewayContract.Settings.ManagementKey]);

        Assert.Equal("catalog-backend", environment["ApimLocal__Backends__0__Name"]);
        var backend = Assert.IsType<EndpointReference>(environment["ApimLocal__Backends__0__Url"]);
        Assert.Same(catalog.Resource, backend.Resource);
        Assert.Equal("catalog", environment["ApimLocal__Apis__0__Name"]);
        Assert.IsType<EndpointReference>(environment["ApimLocal__Apis__0__ServiceUrl"]);

        Assert.Equal("jwt-signing-key", environment["ApimLocal__NamedValues__0__Name"]);
        Assert.Same(signingKey.Resource, environment["ApimLocal__NamedValues__0__Value"]);
        Assert.Equal("local", environment["ApimLocal__NamedValues__1__Value"]);

        Assert.Equal("local-dev", environment["ApimLocal__Subscriptions__0__Name"]);
        Assert.Same(key.Resource, environment["ApimLocal__Subscriptions__0__Key"]);
        Assert.Equal("all", environment["ApimLocal__Subscriptions__0__Scope"]);
    }

    [Fact]
    public void Setting_the_same_name_twice_replaces_the_entry()
    {
        var builder = Builder();
        var apim = builder.AddApimLocalTool("apim").WithNamedValue("a", "1").WithNamedValue("a", "2");
        Assert.Equal("2", Assert.Single(apim.Resource.Settings.NamedValues).Value);
    }

    [Fact]
    public async Task Container_mounts_the_artifacts_and_passes_container_paths()
    {
        var builder = Builder();
        var apim = builder.AddApimLocal("apim").WithArtifacts("artifacts").WithSettingsFile("apim-local.yaml");
        var artifacts = Path.GetFullPath("artifacts", builder.AppHostDirectory);

        var mounts = apim.Resource.Annotations.OfType<ContainerMountAnnotation>().ToList();
        Assert.Equal(2, mounts.Count);
        Assert.Contains(mounts, m => m.Source == artifacts && m.Target == ApimLocalBuilderExtensions.ContainerPath(artifacts));

        var environment = await EnvironmentAsync(apim.Resource);
        Assert.Equal(ApimLocalBuilderExtensions.ContainerPath(artifacts), environment[GatewayContract.Settings.ConfigPath]);
    }

    [Theory]
    [InlineData(@"C:\src\apiops\artifacts", "/apim/c/src/apiops/artifacts")]
    [InlineData(@"D:\apim-local.yaml", "/apim/d/apim-local.yaml")]
    public void Windows_paths_map_under_apim_in_the_container(string host, string container)
        => Assert.Equal(container, ApimLocalBuilderExtensions.ContainerPath(host, windowsHost: true));

    [Fact]
    public void Unix_paths_are_the_same_in_the_container()
        => Assert.Equal("/home/me/artifacts", ApimLocalBuilderExtensions.ContainerPath("/home/me/artifacts", windowsHost: false));

    [Fact]
    public async Task Reference_with_a_subscription_adds_service_discovery_and_the_key()
    {
        var builder = Builder();
        var key = builder.AddParameter("apim-key", "k1", secret: true);
        var apim = builder.AddApimLocalTool("apim").WithSubscription("local-dev", key);
        var web = builder.AddContainer("web", "nginx").WithReference(apim, subscription: "local-dev");

        Assert.Contains(web.Resource.Annotations.OfType<ResourceRelationshipAnnotation>(), r => r.Resource == apim.Resource);
        var environment = await EnvironmentAsync(web.Resource);
        Assert.Same(key.Resource, environment["APIM__SUBSCRIPTION_KEY"]);
    }

    [Fact]
    public void Reference_to_an_unknown_subscription_fails_with_its_name()
    {
        var builder = Builder();
        var apim = builder.AddApimLocalTool("apim");
        var web = builder.AddContainer("web", "nginx");
        var error = Assert.Throws<InvalidOperationException>(() => web.WithReference(apim, subscription: "missing"));
        Assert.Contains("missing", error.Message);
    }

    [Fact]
    public void Gateway_has_reload_and_reset_commands()
    {
        var builder = Builder();
        var apim = builder.AddApimLocal("apim");
        var commands = apim.Resource.Annotations.OfType<ResourceCommandAnnotation>().Select(c => c.Name).ToList();
        Assert.Contains("apim-local-reload", commands);
        Assert.Contains("apim-local-reset-rate-limits", commands);
    }

    [Theory]
    [InlineData("apim-local-mint-token", "subject", "roles")]
    [InlineData("apim-local-effective-policy", "operation", "product")]
    [InlineData("apim-local-toggle-policy", "policy", "state")]
    public void Prompting_commands_declare_their_arguments_in_order(string command, params string[] arguments)
    {
        var apim = Builder().AddApimLocal("apim");
        var annotation = Assert.Single(apim.Resource.Annotations.OfType<ResourceCommandAnnotation>(), c => c.Name == command);
        Assert.Equal(arguments, annotation.Arguments.Select(a => a.Name));
    }

    [Fact]
    public async Task Breakpoints_go_in_the_policy_files()
    {
        var apim = Builder().AddApimLocal("apim");
        Assert.Equal("policy", (await EnvironmentAsync(apim.Resource))[GatewayContract.Settings.ExpressionSourceMapping]);
    }

    [Fact]
    public async Task Validation_runs_the_image_with_the_mounts_and_the_variables_by_name()
    {
        var builder = Builder();
        var key = builder.AddParameter("apim-key", "secret-key", secret: true);
        var apim = builder.AddApimLocal("apim").WithArtifacts("artifacts").WithSubscription("local-dev", key);

        var environment = await ApimLocalValidation.ResolveEnvironmentAsync(apim.Resource, TestContext.Current.CancellationToken);
        Assert.Equal("secret-key", environment["ApimLocal__Subscriptions__0__Key"]);

        var start = ApimLocalValidation.StartInfo(apim.Resource, environment);
        var args = start.ArgumentList.ToList();
        Assert.Equal("run", args[0]);
        Assert.Contains($"{GatewayContract.Image}:{ApimLocalResource.ImageTag}", args);
        Assert.Contains("ApimLocal__Subscriptions__0__Key", args);
        Assert.DoesNotContain(args, a => a.Contains("secret-key"));
        Assert.Equal("secret-key", start.Environment["ApimLocal__Subscriptions__0__Key"]);
        Assert.Equal(new[] { "validate", "--artifacts" }, args.Skip(args.IndexOf("validate")).Take(2));
    }

    [Fact]
    public void Validation_runs_a_project_with_dotnet_run()
    {
        var builder = Builder();
        var apim = builder.AddApimLocalProject("apim", "gateway/ApimLocal.Gateway.csproj").WithArtifacts("artifacts");
        var start = ApimLocalValidation.StartInfo(apim.Resource, new Dictionary<string, string>());
        Assert.Equal("dotnet", start.FileName);
        var args = start.ArgumentList.ToList();
        Assert.Equal("run", args[0]);
        Assert.Contains(Path.GetFullPath("gateway/ApimLocal.Gateway.csproj", builder.AppHostDirectory), args);
        Assert.Equal("validate", args[args.IndexOf("--") + 1]);
    }
}
