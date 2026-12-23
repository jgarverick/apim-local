using System.Net;
using System.Text.Json;
using ApimLocal.Contract;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Aspire.Hosting;

/// <summary>Adds the apim-local gateway to an Aspire AppHost and configures it.</summary>
public static class ApimLocalBuilderExtensions
{
    /// <summary>Where the container sees the artifacts on a Windows host, whose paths don't exist in a Linux container.</summary>
    internal const string WindowsContainerRoot = "/apim";

    /// <summary>
    /// Adds the apim-local gateway as a container, from the <c>ghcr.io/jgarverick/apim-local</c> image at this
    /// package's version. Point it at your APIOps artifacts with <c>WithArtifacts</c>.
    /// </summary>
    /// <param name="builder">The AppHost builder.</param>
    /// <param name="name">The resource name, which other resources use to find the gateway.</param>
    /// <param name="port">The host port. By default, Aspire picks one.</param>
    [AspireExport("addApimLocal", Description = "Adds the apim-local API Management gateway as a container")]
    public static IResourceBuilder<ApimLocalResource> AddApimLocal(this IDistributedApplicationBuilder builder, string name, int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var resource = new ApimLocalResource(name, CreateManagementKey(builder, name));
        var gateway = builder.AddResource(resource)
            .WithImage(GatewayContract.Image, ApimLocalResource.ImageTag)
            .WithHttpEndpoint(port: port, targetPort: GatewayContract.ContainerPort, name: ApimLocalResource.HttpEndpointName);

        return Configure(gateway);
    }

    /// <summary>
    /// Adds the apim-local gateway as the <c>apim-local</c> .NET tool, for machines without a container runtime
    /// and for the fastest debugger attach. Install the tool first with <c>dotnet tool install --global apim-local</c>.
    /// </summary>
    /// <param name="builder">The AppHost builder.</param>
    /// <param name="name">The resource name, which other resources use to find the gateway.</param>
    /// <param name="port">The host port. By default, Aspire picks one.</param>
    [AspireExport("addApimLocalTool", Description = "Adds the apim-local API Management gateway as the .NET tool")]
    public static IResourceBuilder<ApimLocalExecutableResource> AddApimLocalTool(this IDistributedApplicationBuilder builder, string name, int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);

        var resource = new ApimLocalExecutableResource(name, GatewayContract.ToolCommand, builder.AppHostDirectory, CreateManagementKey(builder, name));
        return ConfigureExecutable(builder.AddResource(resource), port);
    }

    /// <summary>
    /// Adds the apim-local gateway from a local <c>ApimLocal.Gateway.csproj</c>, run with <c>dotnet run</c>.
    /// This is for working on apim-local itself.
    /// </summary>
    /// <param name="builder">The AppHost builder.</param>
    /// <param name="name">The resource name, which other resources use to find the gateway.</param>
    /// <param name="projectPath">The gateway project, relative to the AppHost's folder.</param>
    /// <param name="port">The host port. By default, Aspire picks one.</param>
    [AspireExport("addApimLocalProject", Description = "Adds the apim-local API Management gateway from a local gateway project")]
    public static IResourceBuilder<ApimLocalExecutableResource> AddApimLocalProject(this IDistributedApplicationBuilder builder, string name, string projectPath, int? port = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(projectPath);

        var project = Path.GetFullPath(projectPath, builder.AppHostDirectory);
        var resource = new ApimLocalExecutableResource(name, "dotnet", Path.GetDirectoryName(project)!, CreateManagementKey(builder, name))
        {
            ProjectPath = project,
        };
        var gateway = builder.AddResource(resource)
            .WithArgs("run", "--project", project, "--no-launch-profile", "--");
        return ConfigureExecutable(gateway, port);
    }

    /// <summary>Runs this APIOps artifacts folder, and reloads when its files change.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="path">The artifacts folder, relative to the AppHost's folder.</param>
    [AspireExport("withArtifacts", Description = "Sets the APIOps artifacts folder the gateway runs")]
    public static IResourceBuilder<T> WithArtifacts<T>(this IResourceBuilder<T> builder, string path) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path, builder.ApplicationBuilder.AppHostDirectory);
        builder.Resource.Settings.ArtifactsPath = full;
        return MountForContainer(builder, full, isFile: false);
    }

    /// <summary>
    /// Layers this local settings file, <c>apim-local.yaml</c>, over the artifacts. Values the AppHost sets win
    /// over the file's, entry by entry.
    /// </summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="path">The settings file, relative to the AppHost's folder.</param>
    [AspireExport("withSettingsFile", Description = "Layers an apim-local.yaml local settings file over the artifacts")]
    public static IResourceBuilder<T> WithSettingsFile<T>(this IResourceBuilder<T> builder, string path) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path, builder.ApplicationBuilder.AppHostDirectory);
        builder.Resource.Settings.SettingsFilePath = full;
        return MountForContainer(builder, full, isFile: true);
    }

    /// <summary>Applies an APIOps publisher override file, such as <c>configuration.dev.yaml</c>.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="path">The override file, relative to the AppHost's folder.</param>
    [AspireExport("withOverrides", Description = "Applies an APIOps publisher override file")]
    public static IResourceBuilder<T> WithOverrides<T>(this IResourceBuilder<T> builder, string path) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var full = Path.GetFullPath(path, builder.ApplicationBuilder.AppHostDirectory);
        builder.Resource.Settings.OverridesPath = full;
        return MountForContainer(builder, full, isFile: true);
    }

    /// <summary>Points a named APIM backend at an Aspire resource's endpoint.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="name">The backend's name in the artifacts, as in <c>backends/&lt;name&gt;</c>.</param>
    /// <param name="resource">The resource that serves the backend.</param>
    /// <param name="endpointName">The resource's endpoint. By default, <c>http</c> if it has one, and <c>https</c> otherwise.</param>
    [AspireExport("withBackend", Description = "Points a named APIM backend at an Aspire resource")]
    public static IResourceBuilder<T> WithBackend<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<IResourceWithEndpoints> resource, string? endpointName = null)
        where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(resource);
        ApimLocalSettings.Upsert(builder.Resource.Settings.Backends, new ApimLocalBackend(name, new ResourceEndpoint(resource.Resource, endpointName)), b => b.Name);
        return builder.WithRelationship(resource.Resource, "Backend");
    }

    /// <summary>Points a named APIM backend at an endpoint.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="name">The backend's name in the artifacts.</param>
    /// <param name="endpoint">The endpoint that serves the backend.</param>
    [AspireExport("withBackendEndpoint", Description = "Points a named APIM backend at an endpoint")]
    public static IResourceBuilder<T> WithBackend<T>(this IResourceBuilder<T> builder, string name, EndpointReference endpoint) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(endpoint);
        ApimLocalSettings.Upsert(builder.Resource.Settings.Backends, new ApimLocalBackend(name, endpoint), b => b.Name);
        return builder.WithRelationship(endpoint.Resource, "Backend");
    }

    /// <summary>Points an API's service URL at an Aspire resource's endpoint.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="api">The API's name in the artifacts, as in <c>apis/&lt;api&gt;</c>.</param>
    /// <param name="resource">The resource that serves the API.</param>
    /// <param name="endpointName">The resource's endpoint. By default, <c>http</c> if it has one, and <c>https</c> otherwise.</param>
    [AspireExport("withApiServiceUrl", Description = "Points an API's service URL at an Aspire resource")]
    public static IResourceBuilder<T> WithApiServiceUrl<T>(this IResourceBuilder<T> builder, string api, IResourceBuilder<IResourceWithEndpoints> resource, string? endpointName = null)
        where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(api);
        ArgumentNullException.ThrowIfNull(resource);
        ApimLocalSettings.Upsert(builder.Resource.Settings.ApiServiceUrls, new ApimLocalApiServiceUrl(api, new ResourceEndpoint(resource.Resource, endpointName)), a => a.Api);
        return builder.WithRelationship(resource.Resource, "Backend");
    }

    /// <summary>Sets a named value from a parameter, which is how to pass a secret.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="name">The named value's name in the artifacts.</param>
    /// <param name="value">The parameter that holds the value.</param>
    [AspireExport("withNamedValueParameter", Description = "Sets a named value from a parameter")]
    public static IResourceBuilder<T> WithNamedValue<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ParameterResource> value) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        ApimLocalSettings.Upsert(builder.Resource.Settings.NamedValues, new ApimLocalNamedValue(name, value.Resource), v => v.Name);
        return builder;
    }

    /// <summary>Sets a named value.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="name">The named value's name in the artifacts.</param>
    /// <param name="value">The value.</param>
    [AspireExport("withNamedValue", Description = "Sets a named value")]
    public static IResourceBuilder<T> WithNamedValue<T>(this IResourceBuilder<T> builder, string name, string value) where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        ApimLocalSettings.Upsert(builder.Resource.Settings.NamedValues, new ApimLocalNamedValue(name, value), v => v.Name);
        return builder;
    }

    /// <summary>
    /// Adds a subscription, or sets the key of one in the artifacts. Consuming resources get the key with
    /// <c>WithReference(gateway, subscription)</c>.
    /// </summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="name">The subscription's name.</param>
    /// <param name="key">The parameter that holds the key.</param>
    /// <param name="scope"><c>all</c>, <c>apis/&lt;api&gt;</c>, or <c>products/&lt;product&gt;</c>. A subscription from the artifacts keeps its scope when you leave this out.</param>
    [AspireExport("withSubscription", Description = "Adds a subscription with its key")]
    public static IResourceBuilder<T> WithSubscription<T>(this IResourceBuilder<T> builder, string name, IResourceBuilder<ParameterResource> key, string? scope = null)
        where T : IApimLocalResource
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(key);
        ApimLocalSettings.Upsert(builder.Resource.Settings.Subscriptions, new ApimLocalSubscription(name, key.Resource, scope), s => s.Name);
        return builder;
    }

    /// <summary>Fixes the gateway's host port. By default, Aspire picks one.</summary>
    /// <param name="builder">The gateway.</param>
    /// <param name="port">The host port.</param>
    [AspireExport("withHostPort", Description = "Fixes the gateway's host port")]
    public static IResourceBuilder<T> WithHostPort<T>(this IResourceBuilder<T> builder, int port) where T : IApimLocalResource
        => builder.WithEndpoint(ApimLocalResource.HttpEndpointName, endpoint => endpoint.Port = port);

    /// <summary>
    /// Lets this resource call the gateway: adds the gateway's service discovery entry, so <c>http://apim</c>
    /// resolves, and the subscription's key as <c>APIM__SUBSCRIPTION_KEY</c>, read with
    /// <c>builder.Configuration["APIM:SUBSCRIPTION_KEY"]</c>.
    /// </summary>
    /// <param name="builder">The resource that calls the gateway.</param>
    /// <param name="gateway">The gateway.</param>
    /// <param name="subscription">A subscription added with <c>WithSubscription</c>.</param>
    [AspireExport("withApimLocalReference", Description = "References the gateway, with a subscription's key")]
    public static IResourceBuilder<TDestination> WithReference<TDestination, TGateway>(this IResourceBuilder<TDestination> builder,
        IResourceBuilder<TGateway> gateway, string subscription)
        where TDestination : IResourceWithEnvironment
        where TGateway : IApimLocalResource
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrEmpty(subscription);

        if (gateway.Resource.Settings.FindSubscription(subscription) is null)
            throw new InvalidOperationException(
                $"The gateway '{gateway.Resource.Name}' has no subscription named '{subscription}'. Add it with WithSubscription before referencing it.");

        builder.WithReference((IResourceBuilder<IResourceWithServiceDiscovery>)(object)gateway);
        return builder.WithEnvironment(context =>
        {
            var currentEntry = gateway.Resource.Settings.FindSubscription(subscription)
                ?? throw new InvalidOperationException(
                    $"The gateway '{gateway.Resource.Name}' has no subscription named '{subscription}'. Add it with WithSubscription before referencing it.");
            context.EnvironmentVariables["APIM__SUBSCRIPTION_KEY"] = currentEntry.Key;
        });
    }

    private static ParameterResource CreateManagementKey(IDistributedApplicationBuilder builder, string name)
        => ParameterResourceBuilderExtensions.CreateDefaultPasswordParameter(builder, $"{name}-management-key", special: false);

    /// <summary>Everything every mode shares: settings, telemetry, health, URLs, commands, and validation.</summary>
    private static IResourceBuilder<T> Configure<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        var resource = builder.Resource;

        // apim-local never deploys: APIOps deploys APIM from the same artifacts.
        builder.ExcludeFromManifest();

        builder.WithEnvironment(context =>
        {
            var settings = resource.Settings;
            var container = resource is ContainerResource;
            if (settings.ArtifactsPath is { } artifacts)
                context.EnvironmentVariables[GatewayContract.Settings.ConfigPath] = container ? ContainerPath(artifacts) : artifacts;
            if (settings.SettingsFilePath is { } settingsFile)
                context.EnvironmentVariables[GatewayContract.Settings.LocalSettingsPath] = container ? ContainerPath(settingsFile) : settingsFile;
            if (settings.OverridesPath is { } overrides)
                context.EnvironmentVariables[GatewayContract.Settings.OverridesPath] = container ? ContainerPath(overrides) : overrides;

            context.EnvironmentVariables[GatewayContract.Settings.ManagementKey] = resource.ManagementKey;
            // Breakpoints go in the policy.xml files, as they do for a gateway VS Code starts.
            context.EnvironmentVariables[GatewayContract.Settings.ExpressionSourceMapping] = "policy";
            settings.WriteTo(context.EnvironmentVariables);
        });

        builder.WithOtlpExporter();
        var healthCheckName = $"ApimLocal.Aspire.Hosting.HealthCheck/{resource.Name}";
        var healthCheck = new HealthCheckRegistration(
            healthCheckName,
            new GatewayHealthCheck(new EndpointReference(resource, ApimLocalResource.HttpEndpointName)),
            HealthStatus.Unhealthy,
            tags: null,
            timeout: TimeSpan.FromSeconds(5));
        // Aspire's builder registers HealthCheckService; append its registration without taking a dependency on AddHealthChecks().
        builder.ApplicationBuilder.Services.Add(
            Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<IConfigureOptions<HealthCheckServiceOptions>>(
                new ConfigureOptions<HealthCheckServiceOptions>(options => options.Registrations.Add(healthCheck))));
        builder.WithHealthCheck(healthCheckName);

        builder.WithUrls(async context =>
        {
            var endpoint = context.Urls.FirstOrDefault(u => u.Endpoint?.EndpointName == ApimLocalResource.HttpEndpointName);
            if (endpoint is null) return;
            endpoint.DisplayText = "Gateway";
            // ?key= sets the control surface's cookie and redirects, so the key leaves the address bar. The
            // dashboard already shows the key in the resource's environment, so the link exposes nothing new.
            var key = await resource.ManagementKey.GetValueAsync(context.CancellationToken);
            context.Urls.Add(new ResourceUrlAnnotation
            {
                Url = $"{endpoint.Url.TrimEnd('/')}{GatewayContract.Endpoints.ControlSurface}?key={Uri.EscapeDataString(key ?? string.Empty)}",
                DisplayText = "Control surface",
                Endpoint = endpoint.Endpoint,
            });
        });

        ApimLocalCommands.Add(builder);
        ApimLocalDiscovery.Add(builder);
        ApimLocalValidation.TryAdd(builder);
        return builder;
    }

    private static IResourceBuilder<ApimLocalExecutableResource> ConfigureExecutable(IResourceBuilder<ApimLocalExecutableResource> builder, int? port)
    {
        var endpoint = builder.Resource.HttpEndpoint;
        builder.WithHttpEndpoint(port: port, name: ApimLocalResource.HttpEndpointName)
            .WithEnvironment(GatewayContract.UrlsVariable, ReferenceExpression.Create($"http://127.0.0.1:{endpoint.Property(EndpointProperty.TargetPort)}"))
            // Executables can watch files directly, so no polling.
            .WithEnvironment(GatewayContract.Settings.PollIntervalSeconds, "0");
        return Configure(builder);
    }

    internal static HealthStatus MapHealthResponse(string responseBody, HttpStatusCode statusCode)
    {
        if (statusCode is < HttpStatusCode.OK or >= HttpStatusCode.MultipleChoices)
            return HealthStatus.Unhealthy;

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String)
                return HealthStatus.Unhealthy;

            return status.GetString() switch
            {
                GatewayContract.HealthStatus.Ok => HealthStatus.Healthy,
                GatewayContract.HealthStatus.Degraded => HealthStatus.Degraded,
                GatewayContract.HealthStatus.Unavailable => HealthStatus.Unhealthy,
                _ => HealthStatus.Unhealthy,
            };
        }
        catch (JsonException)
        {
            return HealthStatus.Unhealthy;
        }
    }

    private sealed class GatewayHealthCheck(EndpointReference endpoint) : IHealthCheck
    {
        private static readonly HttpClient Client = new();

        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                var address = await endpoint.GetValueAsync(cancellationToken);
                if (string.IsNullOrEmpty(address))
                    return HealthCheckResult.Unhealthy("The gateway HTTP endpoint has no allocated address.");

                using var response = await Client.GetAsync(
                    $"{address.TrimEnd('/')}{GatewayContract.Endpoints.Health}",
                    cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                var status = MapHealthResponse(body, response.StatusCode);
                return new HealthCheckResult(status, $"Gateway health endpoint returned HTTP {(int)response.StatusCode}.");
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                return HealthCheckResult.Unhealthy("Failed to query the gateway health endpoint.", exception);
            }
        }
    }

    /// <summary>
    /// Bind-mounts a host path into the container at the same path, so breakpoints and diagnostics name the files
    /// you edit. On Windows, whose paths don't exist in a Linux container, it mounts under <c>/apim</c> instead.
    /// </summary>
    private static IResourceBuilder<T> MountForContainer<T>(IResourceBuilder<T> builder, string hostPath, bool isFile) where T : IApimLocalResource
    {
        if (builder.Resource is not ContainerResource container) return builder;

        // Replace an earlier mount of the same kind, so calling WithArtifacts twice mounts one folder.
        var target = ContainerPath(hostPath);
        foreach (var old in container.Annotations.OfType<ContainerMountAnnotation>().Where(m => m.Target == target).ToList())
            container.Annotations.Remove(old);
        container.Annotations.Add(new ContainerMountAnnotation(hostPath, target, ContainerMountType.BindMount, isReadOnly: false));
        return builder;
    }

    internal static string ContainerPath(string hostPath) => ContainerPath(hostPath, OperatingSystem.IsWindows());

    internal static string ContainerPath(string hostPath, bool windowsHost)
    {
        if (!windowsHost) return hostPath;
        // C:\src\apiops\artifacts → /apim/c/src/apiops/artifacts. Parsed by hand, so it also works off Windows.
        var path = hostPath.Replace('\\', '/');
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            path = $"{char.ToLowerInvariant(path[0])}/{path[2..].TrimStart('/')}";
        else
            path = path.TrimStart('/');
        return $"{WindowsContainerRoot}/{path}";
    }
}
