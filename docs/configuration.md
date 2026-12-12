# Configure the gateway

The gateway reads the folder layout that the APIOps extractor writes:

```
artifacts/
├── policy.xml                                  Global (All APIs) policy
├── named values/<name>/namedValueInformation.json
├── backends/<name>/backendInformation.json
├── policy fragments/<name>/policy.xml
├── version sets/<name>/versionSetInformation.json
├── products/<name>/
│   ├── productInformation.json
│   ├── policy.xml                              Product-scope policy
│   └── apis/<api-name>/                        APIs in the product (apis.json in older extracts)
├── groups/<name>/groupInformation.json
├── users/<name>/userInformation.json
├── subscriptions/<name>/subscriptionInformation.json
└── apis/<name>[;rev=N]/
    ├── apiInformation.json
    ├── specification.yaml | specification.json
    ├── policy.xml                              API-scope policy
    └── operations/<operation-name>/policy.xml
```

Other folders, such as loggers, diagnostics, tags, and gateways, are ignored.

| Resource | How the gateway uses it |
| --- | --- |
| APIs | Routes on `path`, and forwards to `serviceUrl` unless a policy changes the backend. Honors `subscriptionRequired` and `subscriptionKeyParameterNames`. |
| Operations | Read from the OpenAPI 2.0 or 3.x specification. The policy folder name matches the `operationId`. Response examples in the specification feed `mock-response`. |
| GraphQL APIs | Answer `GET` and `POST` on the API path. |
| SOAP, WADL, and APIs without a specification | Answer every path and method with the API-level policy, with a warning. |
| Revisions | The current revision answers on `/path`. Other revisions answer on `/path;rev=N`, like APIM. |
| Version sets | `Segment` adds the version to the path. `Header` and `Query` select the API by the version header or query parameter. |
| Products | Product policies apply between global and API scope, but only when the caller's subscription belongs to that product. |
| Subscriptions | Scopes come from the extract. Keys come from `apim-local.yaml`, because extracts don't include them. |
| Users and groups | User profiles and groups can be read from artifacts or defined locally. A subscription's owner is available as `context.User`, including explicitly configured group memberships and identities. |
| Named values | Policies refer to named values by display name, like APIM. Secret and Key Vault values come from `apim-local.yaml`. |
| Backends | `set-backend-service backend-id` uses the backend URL, and adds any credential headers and query parameters it defines. |

## How values are layered

Each setting comes from up to four places. Later sources win:

1.  The artifacts folder.
1.  An optional APIOps publisher override file, such as `configuration.dev.yaml`. The gateway
    applies its `namedValues`, `backends`, and `apis` sections. It replaces `{#token#}`
    placeholders with environment variables of the same name, the way your pipeline substitutes
    secrets.
1.  The local settings file, `apim-local.yaml`.
1.  `ApimLocal` settings from .NET configuration, usually environment variables. For details, see
    [Settings from environment variables](#settings-from-environment-variables).

## Local settings

`apim-local.yaml` fills the gaps an extract can't contain and points the gateway at local
services. Every section is optional:

```yaml
# Subscription keys. An entry whose name matches an extracted subscription inherits its scope.
# Other entries need a scope: all, apis/<api-name>, or products/<product-name>.
subscriptions:
  - name: starter-subscription
    key: starter-key
    ownerId: local-alice
  - name: local-dev
    key: local-dev-key
    secondaryKey: local-dev-key-2
    scope: all

# Group names match artifact folder names. Local entries can add or override groups.
groups:
  - name: partners
    displayName: Partners

# Local users can supplement user artifacts. Groups and identities replace the corresponding
# extracted lists when supplied; they are not inferred from bearer tokens.
users:
  - name: local-alice
    email: alice@example.test
    firstName: Alice
    lastName: Example
    groups: [partners]
    identities:
      - provider: local
        id: alice

# Values for secret and Key Vault named values, or local replacements for any named value.
namedValues:
  jwt-signing-key: GwjsKV9+TB271zI07FlRSsa1AlGkTR77hHHmUWzn7DU=

# Backend URLs. Use a URL, or { url, headers } to also set credential headers.
backends:
  shop-backend: http://localhost:5000

# API backend URLs, by API name.
apis:
  shop:
    serviceUrl: http://localhost:5000

# Policies to skip locally.
disabledPolicies:
  - ip-filter
  - authentication-managed-identity
```

## Settings from environment variables

You can set backends, API service URLs, named values, and subscriptions without a file, through
environment variables, command-line arguments, or `appsettings.json`, under the `ApimLocal`
section. Docker Compose, CI, and Aspire use this to point the gateway at services whose addresses
they assign.

Each entry has an index and a `Name`, so any name works, including names with characters that
environment variable names can't hold:

```bash
ApimLocal__Backends__0__Name=shop-backend
ApimLocal__Backends__0__Url=http://localhost:5100
ApimLocal__Backends__0__Headers__x-functions-key=local-key
ApimLocal__Apis__0__Name=shop
ApimLocal__Apis__0__ServiceUrl=http://localhost:5100
ApimLocal__NamedValues__0__Name=jwt-signing-key
ApimLocal__NamedValues__0__Value=GwjsKV9+TB271zI07FlRSsa1AlGkTR77hHHmUWzn7DU=
ApimLocal__Subscriptions__0__Name=local-dev
ApimLocal__Subscriptions__0__Key=local-dev-key
ApimLocal__Subscriptions__0__Scope=all
```

For backends, APIs, and named values, the name can also be the key, as in
`ApimLocal__NamedValues__jwt-issuer=https://issuer.local`.

These settings layer over `apim-local.yaml` entry by entry. An entry with the same name replaces
the file's backend or named value, updates the file's API, and updates the file's subscription,
keeping any field it doesn't set, such as `scope`. Every other entry in the file stays.

## Local OAuth emulator

The emulator is **disabled by default**. To enable it, configure local clients in
`apim-local.yaml` and provide `jwt-signing-key` as a base64-encoded key of at least 32 bytes:

```yaml
oauthEmulator:
  clients:
    - clientId: local-client
      clientSecret: "{#LOCAL_OAUTH_CLIENT_SECRET#}"
      audiences: [api://backend]
      scopes: [read]
```

Set `LOCAL_OAUTH_CLIENT_SECRET` in the gateway's environment. Keep real credentials out of
source control. `audiences` is required; `scopes` is optional and is an allowlist.
The emulator only allows explicitly configured audiences and scopes.

`POST /_local/oauth/token` accepts URL-encoded OAuth requests with either HTTP Basic or form
client credentials. It supports `grant_type=client_credentials` and RFC 8693
`urn:ietf:params:oauth:grant-type:token-exchange`. Both require a permitted `audience`.
For exchange, provide `subject_token` and `subject_token_type` (`access_token` or `jwt` URN).
Only HS256 subject tokens matching the local `jwt-signing-key`, `jwt-issuer`, and
`jwt-audience` are accepted. The issuer and subject audience use the same defaults as
`/_local/token` if not specified. The issued token contains the subject, requested audience
and allowed scopes; other subject claims are not copied. Tokens last at most five minutes,
and exchanged tokens never outlive their subject token.

This is a development simulator, **not an authorization server for real users or production**.
The existing token minter can issue arbitrary local subjects and claims; the emulator checks
the configured client's scope allowlist, not the subject's authorization. It doesn't support
discovery, refresh tokens, actor tokens, delegation, resource indicators, or external issuers.
See `scripts/test-oauth.sh` for runnable policies using both grants.

> [!CAUTION]
> Keep `apim-local.yaml` out of source control if it holds real secrets. For shared defaults,
> commit a copy without secrets and supply the rest with a publisher override file and
> environment variables.

The `ownerId` on a local subscription overrides its extracted `ownerId`; either a user name
or an ARM user resource ID is accepted. If the owner is missing or cannot be found,
`context.User` is null (and an unresolved owner produces a warning). Memberships are
explicit: built-in groups are not assigned automatically, and unknown groups fail the reload.
User identities are descriptive metadata, not authentication providers. Neither these mappings
nor group membership enforce product access, authenticate a caller, or link JWT subjects to users.
The existing token endpoint remains a development token minter, not an identity provider.
