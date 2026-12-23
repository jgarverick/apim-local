using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning.Primitives;

namespace Aspire.Hosting.ApimLocalBridge;

/// <summary>What Microsoft's integration would deploy, and the Aspire values its parameters stand for.</summary>
internal sealed record ApiManagementModel(
    IReadOnlyList<ProvisionableResource> Resources,
    IDictionary<string, object?> Parameters);

/// <summary>
/// Reads an API Management model through its infrastructure callbacks. The lists that connect the model's
/// resources, and its policies, are internal to Microsoft's package. The callbacks are public, and they build
/// everything that would deploy, including the policies the package generates and the AppHost's own
/// <c>ConfigureInfrastructure</c> changes.
/// </summary>
internal static class ModelReader
{
    public static ApiManagementModel Read(IResourceBuilder<AzureApiManagementResource> apim, IEnumerable<IResource> resources)
    {
        // Added last, so it sees what every other callback changed.
        List<ProvisionableResource> built = [];
        apim.ConfigureInfrastructure(infrastructure => built = [.. infrastructure.GetProvisionableResources().OfType<ProvisionableResource>()]);

        // Building the infrastructure asks each API's backend for its compute environment, which knows its
        // deployed URL. During aspire run there is none, so attach one that answers with the local endpoint.
        var local = apim.ApplicationBuilder.CreateResourceBuilder<IComputeEnvironmentResource>(new LocalComputeEnvironment());
        var added = new List<(IResource Resource, IResourceAnnotation Annotation)>();
        try
        {
            foreach (var resource in resources.OfType<IComputeResource>().ToList())
            {
                var before = resource.Annotations.ToHashSet(ReferenceEqualityComparer.Instance);
                apim.ApplicationBuilder.CreateResourceBuilder(resource).WithComputeEnvironment(local);
                added.AddRange(resource.Annotations.Where(a => !before.Contains(a)).Select(a => ((IResource)resource, a)));
            }

            using var template = apim.Resource.GetBicepTemplateFile();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"Couldn't read the API Management model '{apim.Resource.Name}' to run it on apim-local: {ex.Message}", ex);
        }
        finally
        {
            foreach (var (resource, annotation) in added) resource.Annotations.Remove(annotation);
        }

        return new ApiManagementModel(built, apim.Resource.Parameters);
    }
}

/// <summary>A compute environment whose endpoints are the ones Aspire runs locally.</summary>
internal sealed class LocalComputeEnvironment() : Resource("apim-local-environment"), IComputeEnvironmentResource
{
    private static readonly ConditionalWeakTable<ReferenceExpression, IResource> Owners = new();

    ReferenceExpression IComputeEnvironmentResource.GetEndpointPropertyExpression(EndpointReferenceExpression expression)
    {
        // Prefer http, as WithBackend does: the gateway doesn't always trust the development certificate.
        var endpoint = expression.Endpoint;
        if (endpoint.EndpointAnnotation.UriScheme != "http")
            endpoint = endpoint.Resource.GetEndpoints().FirstOrDefault(e => e.EndpointAnnotation.UriScheme == "http") ?? endpoint;

        var result = ReferenceExpression.Create($"{endpoint.Property(expression.Property)}");
        Owners.Add(result, endpoint.Resource);
        return result;
    }

    /// <summary>The resource whose endpoint an expression from this environment uses.</summary>
    public static IResource? FindOwner(ReferenceExpression expression)
        => Owners.TryGetValue(expression, out var owner)
            ? owner
            : expression.ValueProviders.OfType<ReferenceExpression>().Select(FindOwner).FirstOrDefault(o => o is not null);
}
