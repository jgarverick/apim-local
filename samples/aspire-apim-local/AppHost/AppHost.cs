// Runs the Catalog API behind apim-local, on the same APIOps artifacts that deploy it to Azure API Management.
var builder = DistributedApplication.CreateBuilder(args);

var catalog = builder.AddDotnetProject("catalog", "../Catalog/Catalog.csproj");
var key = builder.AddParameter("apim-key", secret: true);

// The container by default. "ApimLocal:Mode" picks the .NET tool or, for working on apim-local itself,
// the gateway project in this repository.
var apim = builder.Configuration["ApimLocal:Mode"] switch
{
    "tool" => builder.AddApimLocalTool("apim").WithArtifacts("../apiops/artifacts").AsGateway(),
    "project" => builder.AddApimLocalProject("apim", "../../../src/ApimLocal.Gateway/ApimLocal.Gateway.csproj").WithArtifacts("../apiops/artifacts").AsGateway(),
    _ => builder.AddApimLocal("apim").WithArtifacts("../apiops/artifacts").AsGateway(),
};

apim.WithBackend("catalog-backend", catalog)
    .WithSubscription("local-dev", key, scope: "all")
    // Signs the tokens that the dashboard's Mint dev token command returns. It's for local use only.
    .WithNamedValue("jwt-signing-key", "YXBpbS1sb2NhbC1zYW1wbGUtc2lnbmluZy1rZXktZm9yLWRldg==")
    .WaitFor(catalog);

builder.AddDotnetProject("storefront", "../Storefront/Storefront.csproj")
    .WithReference(apim, subscription: "local-dev")
    .WaitFor(apim);

builder.Build().Run();

static class GatewayModes
{
    /// <summary>The three modes return different resource types; this lets one variable hold any of them.</summary>
    public static IResourceBuilder<IApimLocalResource> AsGateway<T>(this IResourceBuilder<T> builder) where T : IApimLocalResource
        => (IResourceBuilder<IApimLocalResource>)(object)builder;
}
