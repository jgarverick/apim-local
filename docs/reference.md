# Reference

The gateway's local endpoints, its settings and command-line options, the ready line it prints for
tools, and the management key that protects its management API.

## Local-only endpoints

| Endpoint | Purpose |
| --- | --- |
| `GET /_local/health` | Health check. Returns `503` with `"status": "unavailable"` until a configuration load succeeds, `200` with `"status": "degraded"` and an `errors` count while the last reload failed and the previous configuration still serves requests, and `200` with `"status": "ok"` otherwise. Never requires a management key. |
| `GET /_local/api/info` | The gateway's identity for tools: version, management `apiVersion`, process ID, runtime, OS, architecture, whether it's in a container, listening URLs, and its artifacts, settings, overrides, and generated paths. |
| `GET /_local/api/expressions` | Every compiled expression in the current generation: its policy file, full path, and line, section, policy, generated file and line, full method name, and whether it's an `@{...}` block. |
| `POST /_local/api/ui-session` | Returns a session, and the page path `/_local/ui?session=...`, for an embedded control surface. Needs the management key when one is set. For details, see [Management key](#management-key). |
| `POST /_local/api/shutdown` | Stops the gateway cleanly, after in-flight requests finish. Returns `202`. |
| `GET /_local/ui` | The control surface. `GET /_local` redirects to it. |
| `GET /_local/status` | Sources, routes, products, subscriptions, users, groups, warnings, and load errors. Same as `/_local/api/config`, which also returns `diagnostics`: each error and warning with its severity, code, message, file, full path, line, column, and, for expression compile errors, the generated file and line. |
| `POST /_local/reload` | Reloads on demand. `POST /_local/api/reload` is an alias that the control surface uses. Both return `{ "reloaded": <bool>, "errors": [...] }`. |
| `GET /_local/token` | Mints an HS256 token signed with the `jwt-signing-key` named value. Query parameters: `sub`, `aud`, `iss`, `roles`, `scp`, and `ttl` (a negative value mints an expired token). |
| `POST /_local/token` | Same, with a JSON body: `{ "sub", "aud", "iss", "ttl", "claims": { ... } }`. |
| `POST /_local/oauth/token` | Opt-in OAuth emulator for client credentials and local JWT token exchange. |
| `ANY /_local/echo/{path}` | Echo backend that returns the method, path, query, headers, and body it received. |
| `GET /_local/api/requests` | Recent request summaries, newest first. `GET /_local/api/requests/{id}` returns one with its trace and stage snapshots; `DELETE` clears the log. |
| `GET /_local/api/events` | Server-Sent Events: `request` for each completed request, `config` after each reload (with the expression `generation`), and `cleared`. |
| `GET /_local/api/policy?api=&op=&product=` | The effective policy XML, with a `__source` attribute on each element. |
| `GET`, `PUT /_local/api/toggles` | Policies turned off at run time: `{ "disabled": ["validate-jwt"] }`. |
| `PUT /_local/api/toggles/{policy}` | Turns one policy off or on, without changing the others: `{ "disabled": true }`. |
| `GET /_local/api/ratelimits`, `POST /_local/api/ratelimits/reset` | Rate-limit counters. The reset returns `{ "reset": <number of counters> }`. |

Every gateway response includes an `x-apim-local-request-id` header, which you can use to look
up its record.

## Settings

Set these in `appsettings.json`, as command-line arguments such as
`--Gateway:ConfigPath=...`, or as environment variables such as `Gateway__ConfigPath`.

| Setting | Default | Description |
| --- | --- | --- |
| `Gateway:ConfigPath` | `../../config` | The APIOps artifacts folder. The Docker image uses `/config`. |
| `Gateway:LocalSettingsPath` | Not set | The local settings file. When it isn't set, the gateway uses `apim-local.yaml` in the artifacts folder, then in its parent folder. |
| `Gateway:OverridesPath` | Not set | An APIOps publisher override file. |
| `Gateway:WatchConfig` | `true` | Reloads when files change. |
| `Gateway:PollIntervalSeconds` | `0` | Also checks for changes on a timer. The Docker image sets `2`, because bind mounts on Windows and macOS often don't deliver file events. |
| `Gateway:EnableEchoBackend` | `true` | Hosts `/_local/echo`. |
| `Gateway:AllowUntrustedBackendCertificates` | `true` | Accepts self-signed backend certificates. |
| `Gateway:EmitTraceHeader` | `true` | Adds the `x-apim-local-trace` response header. |
| `Gateway:DebugExpressions` | `true` | Compiles expressions without optimizations, so the debugger shows every local. Set it to `false` to measure performance closer to a release build. |
| `Gateway:ManagementKey` | Not set | When set, management endpoints require it in the `X-ApimLocal-Key` header. For details, see [Management key](#management-key). |
| `Gateway:ExpressionSourceMapping` | `generated` | Where debuggers show expression code: `generated` for the `.g.cs` files, or `policy` for the policy XML. For details, see [Break in the policy XML](debugging.md#break-in-the-policy-xml). |
| `Gateway:GeneratedPath` | Not set | Folder for generated expression sources. When it isn't set, the gateway uses `.apim-local/generated` next to the artifacts folder. The Docker image uses `/tmp/apim-local/generated`. |

### Command-line options

These short options set the settings that tools pass most often. The long `--Gateway:*` forms keep working.

| Option | Sets |
| --- | --- |
| `--artifacts <folder>` | `Gateway:ConfigPath` |
| `--settings <file>` | `Gateway:LocalSettingsPath` |
| `--overrides <file>` | `Gateway:OverridesPath` |
| `--generated <folder>` | `Gateway:GeneratedPath` |
| `--key <key>` | `Gateway:ManagementKey` |
| `--port <port>` | Listens on `http://127.0.0.1:<port>`. With `0`, the OS picks a free port. |

### Validate without running

`apim-local validate` loads the artifacts, local settings, and overrides the way the gateway does,
compiles every policy expression, and exits without listening on a port. It takes the same options:

```bash
apim-local validate --artifacts apimartifacts --settings apim-local.yaml
```

Each problem prints as `file:line: error: message`, with the file relative to the current folder.
On GitHub Actions, it also writes an annotation, so errors show on the pull request's changed
lines. It exits `0` when everything loads and `1` on any error, which makes it a CI gate before an
APIOps deployment.

### Ready line

When the gateway starts listening, it prints one line to standard output for tools that start it:

```
APIM-LOCAL-READY {"url":"http://127.0.0.1:39101","urls":["http://127.0.0.1:39101"],"pid":4120,"apiVersion":1,"configLoaded":true}
```

With `--port 0`, this line is how a tool learns which port the OS picked.

### Management key

The management API exposes subscription keys, tokens, and secret named values. To require a key on it, set
`Gateway:ManagementKey`. Pass it in the `Gateway__ManagementKey` environment variable rather than with
`--key`, because other processes on the machine can read a command line.

With a key set:

- `/_local/api/*`, `/_local/token`, `/_local/status`, `/_local/reload`, and `/_local/ui` require the key in the
  `X-ApimLocal-Key` header. Without it, they return `401`.
- `/_local/health`, the echo backend, and the OAuth emulator stay open, because discovery, backends, and
  policies call them.
- To open the control surface in a browser, go to `/_local/ui?key=<key>` once. The gateway sets an
  `HttpOnly` cookie and redirects to `/_local/ui`, so the page and its live feed work without the key in
  the address or in page script.
- To embed the control surface in another page, such as an editor webview, call
  `POST /_local/api/ui-session` with the key and load the `path` it returns. Browsers don't set the
  key's `SameSite=Strict` cookie in an embedded frame, so the page sends the session in the
  `X-ApimLocal-Session` header instead, and in the address for its live feed. Sessions last until the
  gateway stops, and they don't reveal the key.
