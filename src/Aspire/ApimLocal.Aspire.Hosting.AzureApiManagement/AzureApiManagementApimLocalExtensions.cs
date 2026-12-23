using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.ApimLocalBridge;
using Aspire.Hosting.Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>Runs an API Management service modeled with <c>AddAzureApiManagement</c> on apim-local.</summary>
public static class AzureApiManagementApimLocalExtensions
{
    /// <summary>
    /// Runs this API Management service on the apim-local container during <c>aspire run</c>. The gateway gets
    /// the APIs, operations, policies, fragments, products, subscriptions, named values, and backends in the
    /// model. Publishing and deploying are unchanged.
    /// </summary>
    /// <param name="builder">The API Management service.</param>
    /// <param name="configureGateway">
    /// Configures the gateway. It runs only during <c>aspire run</c>, and what it sets wins over the model.
    /// </param>
    [AspireExport("runAsApimLocal", Description = "Runs the API Management service on the apim-local container during aspire run", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureApiManagementResource> RunAsApimLocal(
        this IResourceBuilder<AzureApiManagementResource> builder,
        Action<IResourceBuilder<ApimLocalResource>>? configureGateway = null)
        => Run(builder, (app, name) => app.AddApimLocal(name), configureGateway);

    /// <summary>
    /// Runs this API Management service on the <c>apim-local</c> .NET tool during <c>aspire run</c>, for machines
    /// without a container runtime. Install the tool first with <c>dotnet tool install --global apim-local</c>.
    /// </summary>
    /// <param name="builder">The API Management service.</param>
    /// <param name="configureGateway">
    /// Configures the gateway. It runs only during <c>aspire run</c>, and what it sets wins over the model.
    /// </param>
    [AspireExport("runAsApimLocalTool", Description = "Runs the API Management service on the apim-local .NET tool during aspire run", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureApiManagementResource> RunAsApimLocalTool(
        this IResourceBuilder<AzureApiManagementResource> builder,
        Action<IResourceBuilder<ApimLocalExecutableResource>>? configureGateway = null)
        => Run(builder, (app, name) => app.AddApimLocalTool(name), configureGateway);

    /// <summary>
    /// Runs this API Management service on a local <c>ApimLocal.Gateway.csproj</c> during <c>aspire run</c>.
    /// This is for working on apim-local itself.
    /// </summary>
    /// <param name="builder">The API Management service.</param>
    /// <param name="projectPath">The gateway project, relative to the AppHost's folder.</param>
    /// <param name="configureGateway">
    /// Configures the gateway. It runs only during <c>aspire run</c>, and what it sets wins over the model.
    /// </param>
    [AspireExport("runAsApimLocalProject", Description = "Runs the API Management service on a local apim-local gateway project during aspire run", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AzureApiManagementResource> RunAsApimLocalProject(
        this IResourceBuilder<AzureApiManagementResource> builder,
        string projectPath,
        Action<IResourceBuilder<ApimLocalExecutableResource>>? configureGateway = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        return Run(builder, (app, name) => app.AddApimLocalProject(name, projectPath), configureGateway);
    }

    private static IResourceBuilder<AzureApiManagementResource> Run<T>(
        IResourceBuilder<AzureApiManagementResource> builder,
        Func<IDistributedApplicationBuilder, string, IResourceBuilder<T>> addGateway,
        Action<IResourceBuilder<T>>? configureGateway) where T : IApimLocalResource
    {
        ArgumentNullException.ThrowIfNull(builder);
        var app = builder.ApplicationBuilder;
        if (app.ExecutionContext.IsPublishMode) return builder;

        // Microsoft's integration leaves the service out of the app model during aspire run, so its name is free.
        var folder = Path.Combine(app.AppHostDirectory, "obj", "apim-local", builder.Resource.Name);
        Directory.CreateDirectory(folder);
        var gateway = addGateway(app, builder.Resource.Name).WithArtifacts(folder);
        configureGateway?.Invoke(gateway);
        if (!string.Equals(gateway.Resource.Settings.ArtifactsPath, folder, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"The gateway for '{builder.Resource.Name}' runs the artifacts generated from the model. To run your own artifacts folder, use AddApimLocal.");

        IReadOnlyList<OpenApiLink> links = [];

        // The rest of the AppHost adds to the model after this call, so read it when the AppHost starts.
        app.Eventing.Subscribe<BeforeStartEvent>((start, _) =>
        {
            var logger = start.Services.GetRequiredService<ResourceLoggerService>().GetLogger(gateway.Resource);
            var model = ModelReader.Read(builder, start.Model.Resources);
            var artifacts = new ArtifactWriter(model).Write(folder);
            foreach (var warning in artifacts.Warnings) logger.LogWarning("{Warning}", warning);
            GatewaySettings.Apply(gateway, artifacts);
            links = artifacts.OpenApiLinks;
            return Task.CompletedTask;
        });

        // An API that imports its service's OpenAPI endpoint needs that service running first.
        app.Eventing.Subscribe<BeforeResourceStartedEvent>(gateway.Resource, async (start, cancellationToken) =>
        {
            if (links.Count == 0) return;
            var logger = start.Services.GetRequiredService<ResourceLoggerService>().GetLogger(gateway.Resource);
            var notifications = start.Services.GetRequiredService<ResourceNotificationService>();
            await Task.WhenAll(links.Select(link => link.DownloadAsync(folder, notifications, logger, cancellationToken)));
        });

        return builder;
    }
}
