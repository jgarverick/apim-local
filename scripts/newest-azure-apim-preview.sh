#!/usr/bin/env bash
# Prints the newest version of Microsoft's API Management integration for Aspire, and the Aspire version it
# needs, as key=value lines for $GITHUB_OUTPUT. Used by .github/workflows/azure-apim-preview.yml.
set -euo pipefail

feed="https://api.nuget.org/v3-flatcontainer/aspire.hosting.azure.apimanagement"

# NuGet lists versions from oldest to newest.
version="$(curl -fsSL --retry 3 "$feed/index.json" | jq -er '.versions[-1]')"
aspire="$(curl -fsSL --retry 3 "$feed/$version/aspire.hosting.azure.apimanagement.nuspec" \
  | sed -n 's/.*<dependency id="Aspire\.Hosting\.Azure" version="\([^"]*\)".*/\1/p' | head -n 1)"

if [[ -z "$aspire" ]]; then
  echo "Couldn't find the Aspire.Hosting.Azure version that $version needs." >&2
  exit 1
fi

echo "version=$version"
echo "aspire=$aspire"
