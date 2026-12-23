// Models Azure API Management with Microsoft's integration. "aspire run" runs the model on apim-local, and
// "aspire deploy" provisions the same model in Azure.
var builder = DistributedApplication.CreateBuilder(args);

// Where the Catalog API runs in Azure. API Management needs the backend's public URL.
if (builder.ExecutionContext.IsPublishMode) builder.AddAzureContainerAppEnvironment("env");

var catalog = builder.AddDotnetProject("catalog", "../../aspire-apim-local/Catalog/Catalog.csproj")
    .WithExternalHttpEndpoints();

var apim = builder.AddAzureApiManagement("apim", new()
{
    PublisherEmail = "api-owners@example.com",
    PublisherName = "Contoso APIs",
});

// The container by default. "ApimLocal:Mode" picks the .NET tool or, for working on apim-local itself, the
// gateway project in this repository.
_ = builder.Configuration["ApimLocal:Mode"] switch
{
    "tool" => apim.RunAsApimLocalTool(),
    "project" => apim.RunAsApimLocalProject("../../../src/ApimLocal.Gateway/ApimLocal.Gateway.csproj"),
    _ => apim.RunAsApimLocal(),
};

apim.AddNamedValue("served-by", "contoso-apis");

var headers = apim.AddPolicyFragment("standard-headers", Policy("standard-headers.xml"));

var api = apim.AddApi("catalog-api", catalog, "catalog", displayName: "Catalog API")
    .WithInboundPolicyFragment(headers)
    .WithInboundPolicy(Policy("catalog-inbound.xml"));

api.AddOperation("get-item", "GET", "/items/{id}", displayName: "Get an item")
    .WithPolicy(Policy("get-item.xml"));

apim.AddProduct("starter", "Starter")
    .WithApi(api)
    .AddSubscription("storefront", "Storefront");

builder.Build().Run();

string Policy(string file) => File.ReadAllText(Path.Combine(builder.AppHostDirectory, "policies", file));
