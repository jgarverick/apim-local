# apim-local in Aspire

A Catalog API behind apim-local, run by Aspire on the same APIOps artifacts that would deploy it to
Azure API Management:

- **`apiops/artifacts`:** the Catalog API, its operations, its `catalog-backend` backend, and its
  policies: a subscription key, a rate limit, a header the backend echoes back, and an `emit-metric`.
- **`Catalog`:** the service behind the API. It knows nothing about API Management.
- **`Storefront`:** a service that calls the Catalog API through the gateway, with a subscription key.
- **`AppHost`:** the C# AppHost, on Aspire 17.
- **`AppHost.TypeScript`:** the same AppHost in TypeScript.

## Run it

You need the .NET 10 SDK, and Docker or Podman for the default container mode.

```bash
cd AppHost
dotnet run
```

Aspire asks for the `apim-key` parameter, the Storefront's subscription key. Then open the Storefront
from the dashboard: its page is the Catalog's items, fetched through the gateway. Its trace shows the
Storefront's call, each policy statement in the gateway, and the Catalog's handler.

To run without a container runtime, set `ApimLocal:Mode` to `tool` (with the `apim-local` .NET tool
installed) or `project` (the gateway project in this repository):

```bash
dotnet run -- --ApimLocal:Mode=project
```

To check the artifacts the way a deployment would:

```bash
aspire do apim-local-validate
```

For more, see [Run apim-local in Aspire](../../docs/aspire.md).
