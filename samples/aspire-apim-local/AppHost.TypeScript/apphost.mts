// The apim-local sample as a TypeScript AppHost: the same Catalog API behind apim-local, and the same
// Storefront calling it through the gateway, as ../AppHost/AppHost.cs.
import { createBuilder } from './.aspire/modules/aspire.mjs';

const builder = await createBuilder();

const catalog = await builder.addDotnetProject('catalog', '../Catalog/Catalog.csproj');
const key = await builder.addParameter('apim-key', { secret: true });

// The container by default. APIM_LOCAL_MODE=tool runs the .NET tool, and APIM_LOCAL_MODE=project runs the
// gateway project in this repository, which is how CI tests it.
const mode = process.env.APIM_LOCAL_MODE;
const apim = mode === 'project'
    ? await builder.addApimLocalProject('apim', '../../../src/ApimLocal.Gateway/ApimLocal.Gateway.csproj')
    : mode === 'tool'
        ? await builder.addApimLocalTool('apim')
        : await builder.addApimLocal('apim');

await apim.withArtifacts('../apiops/artifacts');
await apim.withBackend('catalog-backend', catalog);
await apim.withSubscription('local-dev', key, { scope: 'all' });
// Signs the tokens that the dashboard's Mint dev token command returns. It's for local use only.
await apim.withNamedValue('jwt-signing-key', 'YXBpbS1sb2NhbC1zYW1wbGUtc2lnbmluZy1rZXktZm9yLWRldg==');
await apim.waitFor(catalog);

const storefront = await builder.addDotnetProject('storefront', '../Storefront/Storefront.csproj');
await storefront.withApimLocalReference(apim, 'local-dev');
await storefront.waitFor(apim);

await builder.build().run();
