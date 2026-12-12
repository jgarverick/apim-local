using System.Net;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace ApimLocal.Aspire.Tests;

public sealed class BuilderExtensionRegressionTests
{
    private static IDistributedApplicationBuilder Builder() => DistributedApplication.CreateBuilder(Array.Empty<string>());

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResource resource)
    {
        var environment = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(
            new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run),
            resource,
            environment);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return environment;
    }

    [Fact]
    public async Task Reference_uses_the_current_subscription_key_when_environment_is_resolved()
    {
        var builder = Builder();
        var originalKey = builder.AddParameter("original-key", "original", secret: true);
        var replacementKey = builder.AddParameter("replacement-key", "replacement", secret: true);
        var gateway = builder.AddApimLocalTool("apim").WithSubscription("local-dev", originalKey);
        var consumer = builder.AddContainer("web", "nginx").WithReference(gateway, "local-dev");

        gateway.WithSubscription("local-dev", replacementKey);

        var environment = await EnvironmentAsync(consumer.Resource);
        Assert.Same(replacementKey.Resource, environment["APIM__SUBSCRIPTION_KEY"]);
    }

    [Fact]
    public void Gateways_register_distinct_health_checks_with_the_app_host_health_service()
    {
        var builder = Builder();
        var gateways = new[]
        {
            builder.AddApimLocalTool("apim").Resource,
            builder.AddApimLocalTool("other-apim").Resource,
        };
        var annotations = gateways
            .SelectMany(gateway => gateway.Annotations.OfType<HealthCheckAnnotation>())
            .ToArray();

        Assert.Equal(2, annotations.Length);
        Assert.Equal(2, annotations.Select(annotation => annotation.Key).Distinct().Count());
        Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(HealthCheckService));

        var options = new HealthCheckServiceOptions();
        foreach (var configure in builder.Services
                     .Where(descriptor => descriptor.ServiceType == typeof(IConfigureOptions<HealthCheckServiceOptions>))
                     .Select(descriptor => descriptor.ImplementationInstance)
                     .OfType<IConfigureOptions<HealthCheckServiceOptions>>())
        {
            configure.Configure(options);
        }

        var registrations = options.Registrations.Select(registration => registration.Name).ToArray();
        Assert.All(annotations, annotation => Assert.Contains(annotation.Key, registrations));
    }

    [Theory]
    [InlineData("{\"status\":\"ok\"}", HttpStatusCode.OK, HealthStatus.Healthy)]
    [InlineData("{\"status\":\"degraded\"}", HttpStatusCode.OK, HealthStatus.Degraded)]
    [InlineData("{\"status\":\"unavailable\"}", HttpStatusCode.ServiceUnavailable, HealthStatus.Unhealthy)]
    [InlineData("{\"status\":\"ok\"}", HttpStatusCode.ServiceUnavailable, HealthStatus.Unhealthy)]
    [InlineData("{\"status\":\"unknown\"}", HttpStatusCode.OK, HealthStatus.Unhealthy)]
    [InlineData("not json", HttpStatusCode.OK, HealthStatus.Unhealthy)]
    public void Health_response_maps_gateway_json_to_aspire_status(
        string body,
        HttpStatusCode statusCode,
        HealthStatus expected)
        => Assert.Equal(expected, ApimLocalBuilderExtensions.MapHealthResponse(body, statusCode));
}
