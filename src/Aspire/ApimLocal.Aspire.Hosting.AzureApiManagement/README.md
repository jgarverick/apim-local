# apim-local for Aspire's Azure API Management integration

Runs the API Management service you model with Microsoft's
[`Aspire.Hosting.Azure.ApiManagement`](https://www.nuget.org/packages/Aspire.Hosting.Azure.ApiManagement)
on [apim-local](https://github.com/jgarverick/apim-local), a local API Management gateway. Without it,
Microsoft's integration leaves API Management out of `aspire run`. Publishing and deploying don't change.

This package is a preview for as long as Microsoft's is. It needs an AppHost that targets .NET 10, on
Aspire 17.0.2 or later.

## Get started

```bash
dotnet add package ApimLocal.Aspire.Hosting.AzureApiManagement --prerelease
```

Call `RunAsApimLocal` on the service in your AppHost:

```csharp
var apim = builder.AddAzureApiManagement("apim", new()
{
    PublisherEmail = "api-owners@example.com",
    PublisherName = "Contoso APIs",
}).RunAsApimLocal();

apim.AddApi("catalog-api", catalog, "catalog")
    .WithInboundPolicy("""<rate-limit calls="100" renewal-period="60" />""");
```

During `aspire run`, the `apim` resource is the apim-local gateway, and `/catalog` goes through your policy to
the local `catalog` service.

| Method | Runs |
| --- | --- |
| `RunAsApimLocal` | The `ghcr.io/jgarverick/apim-local` image |
| `RunAsApimLocalTool` | The `apim-local` .NET tool, for machines without a container runtime |
| `RunAsApimLocalProject` | A local `ApimLocal.Gateway.csproj`, for working on apim-local itself |

For subscription keys, Key Vault values, debugging, and what runs differently from Azure, see
[Run a modeled API Management service](https://github.com/jgarverick/apim-local/blob/main/docs/aspire.md#run-a-modeled-api-management-service).
