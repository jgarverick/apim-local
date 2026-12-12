# TypeScript AppHost

The same sample as [`../AppHost`](../AppHost), as a TypeScript AppHost. The Aspire CLI generates the
`addApimLocal` API from the `ApimLocal.Aspire.Hosting` package's metadata, under `.aspire/modules`.

```bash
aspire restore
aspire run
```

`aspire.config.json` names the package's version. To run against the package built from this
repository, run [`scripts/test-aspire-typescript.sh`](../../../scripts/test-aspire-typescript.sh), which packs
it into a local feed and points this AppHost at it.
