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

The CI workflow runs the following checks from the repository root:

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

Please run the build and relevant checks for your changes before opening a pull
request. Include the commands you ran and their results in the pull request
description.

## Pull requests

- Use a clear, descriptive title and explain the problem and solution.
- Link any related issue and call out behavior changes or configuration impacts.
- Include or update tests and documentation when they are relevant.
- Keep each pull request focused; avoid unrelated formatting or refactoring.

## Reporting issues

When opening an issue, describe what you expected and what happened. Include
reproduction steps and relevant environment details, logs, or configuration
examples. Remove credentials, tokens, and other secrets before sharing.
