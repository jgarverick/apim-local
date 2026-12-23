# A modeled Azure API Management service in Aspire

The Catalog API behind an API Management service that the AppHost models with Microsoft's
`Aspire.Hosting.Azure.ApiManagement` integration. `aspire run` runs the model on apim-local, and
`aspire deploy` provisions the same model in Azure.

- **`AppHost`:** the C# AppHost. It models an API, an operation, a policy fragment, a named value, a
  product, and a subscription.
- **`AppHost/policies`:** the policies, which the AppHost reads from files.
- **The Catalog service:** the one from [`aspire-apim-local`](../aspire-apim-local).

## Run it

You need the .NET 10 SDK, and Docker or Podman for the default container mode. You don't need an Azure
subscription.

```bash
cd AppHost
dotnet run -- --Parameters:apim-storefront-key=local-key
```

Then call the gateway at the `apim` resource's URL in the dashboard:

```bash
curl -H "Ocp-Apim-Subscription-Key: local-key" http://localhost:<port>/catalog/items
```

Without the parameter, Aspire generates a key and keeps it in the AppHost's user secrets.

To run without a container runtime, set `ApimLocal:Mode` to `tool` (with the `apim-local` .NET tool
installed) or `project` (the gateway project in this repository):

```bash
dotnet run -- --ApimLocal:Mode=project --Parameters:apim-storefront-key=local-key
```

For more, see [Run a modeled API Management service](../../docs/aspire.md#run-a-modeled-api-management-service).
