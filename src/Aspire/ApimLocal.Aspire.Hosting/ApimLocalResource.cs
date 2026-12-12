using System.Reflection;
using ApimLocal.Contract;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// An apim-local gateway in an Aspire AppHost: an Azure API Management gateway that runs your APIOps
/// artifacts locally. The container, the .NET tool, and a local gateway project all implement this, so the
/// same <c>With*</c> methods configure each of them.
/// </summary>
public interface IApimLocalResource : IResourceWithEndpoints, IResourceWithEnvironment, IResourceWithArgs, IResourceWithWaitSupport, IResourceWithServiceDiscovery
{
    /// <summary>The gateway's settings: artifacts, local settings, backends, named values, and subscriptions.</summary>
    ApimLocalSettings Settings { get; }

    /// <summary>The key the AppHost generates for the gateway's management API, which the dashboard commands send.</summary>
    ParameterResource ManagementKey { get; }

    /// <summary>The gateway's HTTP endpoint.</summary>
    EndpointReference HttpEndpoint { get; }
}

/// <summary>The apim-local gateway as a container, from the <c>ghcr.io/jgarverick/apim-local</c> image.</summary>
public sealed class ApimLocalResource : ContainerResource, IApimLocalResource
{
    /// <summary>The name of the gateway's HTTP endpoint.</summary>
    public const string HttpEndpointName = "http";

    /// <summary>Creates the resource.</summary>
    public ApimLocalResource(string name, ParameterResource managementKey) : base(name)
    {
        ManagementKey = managementKey;
        HttpEndpoint = new EndpointReference(this, HttpEndpointName);
    }

    /// <inheritdoc />
    public ApimLocalSettings Settings { get; } = new();

    /// <inheritdoc />
    public ParameterResource ManagementKey { get; }

    /// <inheritdoc />
    public EndpointReference HttpEndpoint { get; }

    /// <summary>
    /// The image tag that matches this package: its version on a tag, including prerelease tags, or
    /// <c>latest</c> for a prerelease build between releases, which has no image of its own.
    /// </summary>
    public static string ImageTag { get; } = TagFor(
        typeof(ApimLocalResource).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        IsTaggedBuild());

    internal static string TagFor(string? informationalVersion, bool isTaggedBuild)
    {
        var version = informationalVersion?.Split('+')[0];
        return string.IsNullOrEmpty(version) || (version.Contains('-') && !isTaggedBuild) ? "latest" : version;
    }

    private static bool IsTaggedBuild()
        => typeof(ApimLocalResource).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Any(attribute => attribute.Key == "ApimLocalTaggedBuild" && bool.TryParse(attribute.Value, out var isTagged) && isTagged);
}

/// <summary>The apim-local gateway as an executable: the <c>apim-local</c> .NET tool, or a local gateway project.</summary>
public sealed class ApimLocalExecutableResource : ExecutableResource, IApimLocalResource
{
    /// <summary>Creates the resource.</summary>
    public ApimLocalExecutableResource(string name, string command, string workingDirectory, ParameterResource managementKey)
        : base(name, command, workingDirectory)
    {
        ManagementKey = managementKey;
        HttpEndpoint = new EndpointReference(this, ApimLocalResource.HttpEndpointName);
    }

    /// <inheritdoc />
    public ApimLocalSettings Settings { get; } = new();

    /// <inheritdoc />
    public ParameterResource ManagementKey { get; }

    /// <inheritdoc />
    public EndpointReference HttpEndpoint { get; }

    /// <summary>The gateway project, when this runs a local project rather than the .NET tool.</summary>
    public string? ProjectPath { get; internal set; }
}

/// <summary>
/// What the AppHost passes to the gateway. Each entry becomes indexed <c>ApimLocal__*</c> environment
/// variables, which the gateway layers over its local settings file, entry by entry.
/// </summary>
public sealed class ApimLocalSettings
{
    /// <summary>The APIOps artifacts folder, as a full path on the host.</summary>
    public string? ArtifactsPath { get; set; }

    /// <summary>The local settings file, <c>apim-local.yaml</c>, as a full path on the host.</summary>
    public string? SettingsFilePath { get; set; }

    /// <summary>An APIOps publisher override file, as a full path on the host.</summary>
    public string? OverridesPath { get; set; }

    /// <summary>Named APIM backends and the URLs they point at.</summary>
    public List<ApimLocalBackend> Backends { get; } = new();

    /// <summary>APIs whose service URL points at an Aspire resource.</summary>
    public List<ApimLocalApiServiceUrl> ApiServiceUrls { get; } = new();

    /// <summary>Named values, secret or not.</summary>
    public List<ApimLocalNamedValue> NamedValues { get; } = new();

    /// <summary>Subscriptions and their keys.</summary>
    public List<ApimLocalSubscription> Subscriptions { get; } = new();

    /// <summary>Finds a subscription by its name.</summary>
    public ApimLocalSubscription? FindSubscription(string name)
        => Subscriptions.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    /// <summary>Writes every entry as the indexed variables the gateway reads.</summary>
    internal void WriteTo(IDictionary<string, object> environment)
    {
        static object Url(object value) => value is ResourceEndpoint endpoint ? endpoint.Resolve() : value;

        static string Var(string section, int index, string field) => GatewayContract.LocalSettings.Variable(section, index, field);

        for (var i = 0; i < Backends.Count; i++)
        {
            environment[Var(GatewayContract.LocalSettings.Backends, i, GatewayContract.LocalSettings.Name)] = Backends[i].Name;
            environment[Var(GatewayContract.LocalSettings.Backends, i, GatewayContract.LocalSettings.Url)] = Url(Backends[i].Url);
        }
        for (var i = 0; i < ApiServiceUrls.Count; i++)
        {
            environment[Var(GatewayContract.LocalSettings.Apis, i, GatewayContract.LocalSettings.Name)] = ApiServiceUrls[i].Api;
            environment[Var(GatewayContract.LocalSettings.Apis, i, GatewayContract.LocalSettings.ServiceUrl)] = Url(ApiServiceUrls[i].Url);
        }
        for (var i = 0; i < NamedValues.Count; i++)
        {
            environment[Var(GatewayContract.LocalSettings.NamedValues, i, GatewayContract.LocalSettings.Name)] = NamedValues[i].Name;
            environment[Var(GatewayContract.LocalSettings.NamedValues, i, GatewayContract.LocalSettings.Value)] = NamedValues[i].Value;
        }
        for (var i = 0; i < Subscriptions.Count; i++)
        {
            var subscription = Subscriptions[i];
            environment[Var(GatewayContract.LocalSettings.Subscriptions, i, GatewayContract.LocalSettings.Name)] = subscription.Name;
            environment[Var(GatewayContract.LocalSettings.Subscriptions, i, GatewayContract.LocalSettings.Key)] = subscription.Key;
            if (subscription.Scope is { } scope)
                environment[Var(GatewayContract.LocalSettings.Subscriptions, i, GatewayContract.LocalSettings.Scope)] = scope;
        }
    }

    internal static void Upsert<T>(List<T> list, T item, Func<T, string> name)
    {
        var index = list.FindIndex(existing => string.Equals(name(existing), name(item), StringComparison.Ordinal));
        if (index >= 0) list[index] = item;
        else list.Add(item);
    }
}

/// <summary>
/// An endpoint of a resource, chosen when the gateway's environment is built rather than when you call
/// <c>WithBackend</c>, because project resources add their endpoints later.
/// </summary>
public sealed class ResourceEndpoint
{
    internal ResourceEndpoint(IResourceWithEndpoints resource, string? endpointName)
    {
        Resource = resource;
        EndpointName = endpointName;
    }

    /// <summary>The resource.</summary>
    public IResourceWithEndpoints Resource { get; }

    /// <summary>The endpoint's name, or null for <c>http</c> if the resource has one and <c>https</c> otherwise.</summary>
    public string? EndpointName { get; }

    /// <summary>The endpoint this stands for, now that the resource's endpoints are known.</summary>
    public EndpointReference Resolve()
    {
        if (EndpointName is not null) return Resource.GetEndpoint(EndpointName);
        var endpoints = Resource.Annotations.OfType<EndpointAnnotation>().ToList();
        var chosen = endpoints.FirstOrDefault(e => e.UriScheme == "http") ?? endpoints.FirstOrDefault(e => e.UriScheme == "https")
            ?? throw new InvalidOperationException($"The resource '{Resource.Name}' has no http or https endpoint. Name one with endpointName.");
        return Resource.GetEndpoint(chosen.Name);
    }
}

/// <summary>A named APIM backend. <see cref="Url"/> is a string, a <see cref="ResourceEndpoint"/>, an <see cref="EndpointReference"/>, or a <see cref="ReferenceExpression"/>.</summary>
public sealed record ApimLocalBackend(string Name, object Url);

/// <summary>An API's service URL. <see cref="Url"/> is a string, a <see cref="ResourceEndpoint"/>, an <see cref="EndpointReference"/>, or a <see cref="ReferenceExpression"/>.</summary>
public sealed record ApimLocalApiServiceUrl(string Api, object Url);

/// <summary>A named value. <see cref="Value"/> is a string or a <see cref="ParameterResource"/>.</summary>
public sealed record ApimLocalNamedValue(string Name, object Value);

/// <summary>
/// A subscription. <see cref="Key"/> is a string or a <see cref="ParameterResource"/>. <see cref="Scope"/> is
/// <c>all</c>, <c>apis/&lt;api&gt;</c>, or <c>products/&lt;product&gt;</c>; without one, a subscription with the
/// same name in the artifacts keeps its scope.
/// </summary>
public sealed record ApimLocalSubscription(string Name, object Key, string? Scope);
