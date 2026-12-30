# Changelog

## Unreleased

- Fix **Export as .http** giving two template parameters the same variable when their names differ only in
  punctuation, such as `{order-id}` and `{order_id}`, or a parameter named like a built-in variable, such as `{token}`.

## 1.3.0

- Attach to a gateway that an Aspire AppHost started, with **APIM Local: Attach to Aspire**. The extension
  finds the gateway and its key through `.apim-local/aspire.json`, and disconnects when Aspire stops it.
- Debug policy expressions in a gateway that Aspire runs, as a process or in a container.
- Refuse redirects from a gateway, so its management key goes only to the address you attached to.
- Fix **Copy Key** doing nothing when you select it just after the gateway starts.

## 1.0.0

- Highlight the C# in policy expressions, `@(...)` and `@{...}`, in XML files.
- Add snippets for a policy document and for each statement the gateway runs, such as `set-header`,
  `choose`, `validate-jwt`, and `rate-limit-by-key`.
- Add CodeLens above each operation's policy: Effective policy, Generated code, Send request, and Debug.
  The `apimLocal.codeLens.enabled` setting turns them off.
- Export an API or an operation as a `.http` file, with the subscription key, an optional dev token, and
  the URL parameters as variables, from the APIs view or the Command Palette.
- Release the extension from the same version tag as the .NET tool and the container image, to the
  Visual Studio Marketplace and Open VSX.

## 0.3.0 (preview)

- Debug policy expressions with **APIM Local: Debug Gateway**: set breakpoints in the policy XML,
  including fragments, and the C# extension's debugger stops there, locally or in a container.
  Breakpoints bind to the new code after a hot reload, in the same session.
- In Docker mode, download Microsoft's .NET debugger (`vsdbg`) for the container's architecture and copy
  it into the container on first use.
- On macOS and Linux, mount workspace files in the container at their own paths.
- Name tree items by their label and description for screen readers.

## 0.2.0 (preview)

- Add the APIM Local view container with four views: Gateway (mode, URL, sources, expression
  generation, and subscriptions with their keys), APIs (revisions, versions, operations, and their
  products), Requests (the live feed, with a filter), and Policies (run-time toggles).
- Open an operation's effective policy as a read-only document, with each line's source file and line,
  color-coded by scope, and Go to Definition to the source policy.
- Open a request's detail with its policy trace and the four stage snapshots, and replay it or copy it as
  curl or as a `.http` request.
- Show the gateway's load errors and warnings in Problems, at the policy file and line, with a link to
  the generated code for compile errors.
- Send a request to any operation, with a subscription key, a dev token, and the API's version, and mint
  dev tokens.

## 0.1.0 (preview)

- Start, stop, and restart the gateway in local mode (the .NET tool, a DLL, or a project) or Docker
  mode (`docker run` or a compose file), or attach to a running gateway.
- Offer to attach when a gateway already runs on the configured port.
- Show the gateway's state, mode, port, and configuration errors in the status bar, with a quick pick
  of actions.
- Stream the gateway's output to the APIM Local output channel.
- Open the control surface in an editor panel, locally and over remote connections.
