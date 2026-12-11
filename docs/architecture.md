# How it works

Every request that isn't under `/_local` goes through the same stages as APIM:

```
client ─► route match ─► subscription check ─► inbound ─► backend ─► outbound ─► client
                                                   │          │           │
                                                   └──────────┴───────────┴─► on-error
```

-   **Routing.** The gateway picks the API with the longest matching route, which includes any
    version segment and `;rev=N`. Then it picks the most specific operation whose URL template
    and method match.
-   **Policy merging.** At load time, each operation's policy is merged with its API, product,
    and global policies by replacing `<base />`. A scope with no policy file inherits its parent
    unchanged. Fragments and `{{named values}}` are inlined first.
-   **Expressions.** At load time, every `@(...)` and `@{...}` value becomes a static method in a
    generated C# file, and all of them compile into one assembly with Roslyn. A typo fails the
    reload with the policy file, line, and compiler error instead of failing a request. For
    details, see [Debug policy expressions](debugging.md).
-   **Forwarding.** `forward-request` calls YARP's `IHttpForwarder`. A custom `HttpTransformer`
    builds the outgoing request from the policy context and captures the backend response back
    into it, so outbound policies can change the response before anything reaches the client.
-   **Errors.** Policy failures, such as an invalid JWT or an exceeded rate limit, set
    `context.LastError` and run the `on-error` section, like APIM.
-   **Hot reload.** Saving any artifact, the override file, or `apim-local.yaml` recompiles and
    swaps the configuration. If the new configuration has errors, the gateway logs them and keeps
    serving the previous one.
