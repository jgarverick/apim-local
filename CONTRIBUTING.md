# Contributing

Thanks for your interest in improving APIM local gateway. Bug reports, feature
ideas, documentation updates, and code contributions are welcome.

## Before you start

- Check existing issues and pull requests to avoid duplicating work.
- For a significant change, open an issue first to discuss the proposed approach.
- Keep changes focused and preserve the gateway's behavior where possible.

## Development setup

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download), then build the
solution from the repository root:

```bash
dotnet build ApimLocal.sln --configuration Release
```

## Tests

The gateway's xUnit tests start a real gateway on a free loopback port, so they need no setup.
They cover telemetry, settings from configuration, health states, and `validate`:

```bash
dotnet test --project tests/ApimLocal.Gateway.Tests
```

The Aspire hosting package's tests check the app model it builds, then run
`samples/aspire-apim-local` end to end with the gateway project, so they need no container runtime:

```bash
dotnet test --project tests/ApimLocal.Aspire.Hosting.Tests
dotnet test --project tests/ApimLocal.Aspire.Hosting.AzureApiManagement.Tests
bash scripts/test-aspire-typescript.sh   # the TypeScript AppHost; needs Node.js 22
```

For gateway-only work, `ApimLocal.Gateway.slnf` loads just the gateway and its tests.

`global.json` opts `dotnet test` in to Microsoft.Testing.Platform, which xUnit v3 needs on the
.NET 10 SDK.

The CI workflow also runs the following checks from the repository root:

```bash
bash scripts/test-identity.sh
bash scripts/test-oauth.sh
bash scripts/test-management-api.sh
```

It also runs the sample configuration smoke test. Start the built gateway in
one terminal:

```bash
dotnet src/ApimLocal.Gateway/bin/Release/net10.0/ApimLocal.Gateway.dll \
  --urls http://127.0.0.1:8080 \
  --Gateway:ConfigPath="$PWD/config" \
  --Gateway:LocalSettingsPath="$PWD/apim-local.yaml"
```

Then, from the repository root in another terminal, run:

```bash
bash scripts/smoke.sh http://127.0.0.1:8080
```

### VS Code extension tests

The extension in `extension/` has four kinds of tests. Build the gateway first
(`dotnet build src/ApimLocal.Gateway/ApimLocal.Gateway.csproj`), then set
`APIM_LOCAL_GATEWAY` to the built `ApimLocal.Gateway.dll` and run these from
`extension/`:

| Command | What it covers | Needs |
| --- | --- | --- |
| `npm test` | Unit tests for the parts that don't need VS Code: settings, command lines, the client, the event stream, the runners against a fake gateway, and the views' data | Node.js |
| `npm run test:integration` | The extension inside VS Code, through its API: starting, stopping, and attaching; views; effective policies; Problems; sending requests. Set `APIM_LOCAL_DOCKER_IMAGE` to also test Docker mode. | A display |
| `npm run test:debug` | Debugging with the C# extension, which the test instance installs: breakpoints in policy XML and fragments, hot reload, and a second session. With `APIM_LOCAL_DOCKER_IMAGE` set, also debugging in a container. | A display, and the Marketplace |
| `npm run test:ui` | The extension the way a person uses it: clicking the status bar, views, rows, checkboxes, and webviews in a real VS Code window, with Playwright | A display |

On Linux without a display, run the last two under `xvfb-run`. The UI tests pin a
VS Code version, because they select VS Code's own markup; set
`APIM_LOCAL_UI_VSCODE` to try another. When a UI test fails, it saves a
screenshot under `extension/test-results/ui`.

Please run the build and relevant checks for your changes before opening a pull
request. Include the commands you ran and their results in the pull request
description.

## Continuous integration

GitHub Actions builds the .NET 10 solution and runs the identity, OAuth, and sample smoke
tests on pull requests and on pushes to `main`. A change that touches only Markdown files, the
`docs` folder, or `LICENSE` skips CI; code scanning still runs. The pull-request review agent uses
[GitHub Agentic Workflows](https://github.github.com/gh-aw/) and posts non-blocking review
feedback. Configure `COPILOT_GITHUB_TOKEN` as a repository Actions secret with access to
Copilot before enabling the agent. By default, the agent runs only for pull requests from
the same repository. After editing its Markdown source, run `gh aw compile pr-review` and
commit the regenerated lock file.

## Screenshots

`docs/images` holds screenshots of the control surface and the extension, in dark and light themes,
for docs and posts. To capture them again after a UI change:

1.  Set up a workspace with an `artifacts` folder and `apim-local.yaml`, such as a copy of `config/`
    and the sample settings. The folder name appears in the images.
1.  For the control surface, start the gateway against it, then run
    `python3 scripts/screenshots.py`. It needs Playwright for Python and Chrome or Chromium.
1.  For the extension, install the `apim-local` tool so it's on `PATH`, run the extension's
    integration tests once so VS Code is downloaded, and then run this from `extension/`:

    ```bash
    npm run build && npx vsce package --no-dependencies
    npm run screenshots -- --workspace /path/to/workspace --theme dark --vsix apim-local-*.vsix
    ```

    Run it as a normal user, and under `xvfb-run` on Linux without a display.

## Milestones and issue tracking

Larger features start as a spec in [`docs/specs`](docs/specs), then become a GitHub milestone per stage and an issue per piece of work, grouped under one parent issue.

1. Each milestone is its own branch, pull request, merge, and tag. To tag and release it when it merges, add a [release label](docs/releasing.md) to the pull request.
1. When work on an issue starts, add the `in progress` label and comment with the branch name.
1. While the work is in progress, comment on the issue when a decision, a finding, or a change of scope comes up, and check off acceptance criteria as they're met.
1. The pull request lists `Closes #n` for each issue it finishes, so merging closes them. Remove the `in progress` label from anything that's still open.
1. After the tag's release finishes, comment on the parent issue with the version and what shipped, and close the milestone.

The [project board](https://github.com/users/jgarverick/projects/3) follows the issues:

- **Todo:** the project's **Auto-add to project** workflow adds new issues.
- **In progress:** the [`project-status.yml`](.github/workflows/project-status.yml) workflow sets this when an issue gets the `in progress` label.
- **Done:** the project's **Item closed** and **Pull request merged** workflows set this.

`project-status.yml` needs a `PROJECT_TOKEN` repository secret: a personal access token (classic) with the `project` scope. Fine-grained tokens can't access projects owned by a user account. Without it, the workflow skips the update and leaves a notice.

## Pull requests

- Use a clear, descriptive title and explain the problem and solution.
- Link any related issue and call out behavior changes or configuration impacts.
- Include or update tests and documentation when they are relevant.
- Keep each pull request focused; avoid unrelated formatting or refactoring.

## Reporting issues

When opening an issue, describe what you expected and what happened. Include
reproduction steps and relevant environment details, logs, or configuration
examples. Remove credentials, tokens, and other secrets before sharing.
