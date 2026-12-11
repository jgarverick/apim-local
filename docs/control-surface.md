# Control surface

The gateway serves a control surface at `http://localhost:8080/_local/ui`. It's a single page
built into the gateway, with no external dependencies, so it works offline and in containers.

![The control surface's Requests view, with a request's policy trace and stages](images/control-surface-requests-dark.png)

| View | What it shows |
| --- | --- |
| **Overview** | Loaded APIs with their routes, revisions, versions, products, and backends; subscriptions and their keys; sources; load errors and warnings. |
| **Requests** | A live feed of the last 500 requests. Select one to see its policy trace: every statement in order, with section, source file and line, timing, and any error or `trace` message. The stage tabs show the client request, the backend request that YARP sent, the backend response, and the client response. Headers that policies added, changed, or removed are highlighted. |
| **Policies** | The effective policy for any API, operation, and product, after `<base />`, fragments, and named values are resolved. Each line shows which file and line it came from, color-coded by scope, and the merge order shows which scopes contributed. |
| **Console** | Sends requests through the gateway. Pick an operation, fill in template parameters, choose a subscription key, and mint a dev token with any claims on each send. The response appears with its full trace. **Replay in console** on any recorded request loads it here. |
| **Controls** | Turns individual policies off at run time, shows and resets rate-limit counters, reloads configuration, clears the request log, and mints tokens. |

Run-time changes from **Controls** last until the gateway restarts. To turn a policy off
permanently, add it to `disabledPolicies` in `apim-local.yaml`.

> [!NOTE]
> The control surface and local API expose subscription keys, tokens, user information, and
> named values, including secrets from `apim-local.yaml`. They're meant for local development
> only, so don't expose the gateway's port beyond your machine.
