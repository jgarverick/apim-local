#!/usr/bin/env bash
# Contract checks for the management API that tools such as the VS Code extension depend on.
# Requires dotnet, curl, and jq.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
test_dir="$(mktemp -d "${TMPDIR:-/tmp}/apim-local-mgmt.XXXXXXXX")"
test_dir="$(cd "$test_dir" && pwd -P)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  rm -rf "$test_dir"
}
trap cleanup EXIT

port="${APIM_MGMT_TEST_PORT:-18975}"
base="http://127.0.0.1:$port"

dotnet build "$root/ApimLocal.sln" --nologo >/dev/null

start_gateway() {
  dotnet "$root/src/ApimLocal.Gateway/bin/Debug/net10.0/ApimLocal.Gateway.dll" \
    --urls "$base" \
    --Gateway:ConfigPath="$root/config" \
    --Gateway:LocalSettingsPath="$root/apim-local.yaml" \
    --Gateway:GeneratedPath="$test_dir/generated" \
    --Gateway:WatchConfig=false \
    "$@" > "$test_dir/gateway.log" 2>&1 &
  pid=$!
  for _ in {1..150}; do
    if curl -fsS "$base/_local/health" > /dev/null 2>&1; then return 0; fi
    if ! kill -0 "$pid" 2>/dev/null; then break; fi
    sleep 0.1
  done
  cat "$test_dir/gateway.log"
  echo "The gateway didn't start." >&2
  exit 1
}

check() {
  local name="$1"
  shift
  if "$@" >/dev/null; then
    echo "  ok    $name"
  else
    echo "  FAIL  $name" >&2
    exit 1
  fi
}

start_gateway

# ---- Health and info (#6)
check "health answers" bash -c "curl -fsS '$base/_local/health' | jq -e '.status == \"ok\"' >/dev/null"
curl -fsS "$base/_local/api/info" > "$test_dir/info.json"
check "info has the contract version" jq -e '.name == "apim-local" and .apiVersion == 1 and (.version | type == "string")' "$test_dir/info.json"
check "info has this process ID" jq -e --argjson pid "$pid" '.processId == $pid' "$test_dir/info.json"
check "info has runtime details" jq -e '(.runtime | startswith(".NET")) and (.os | length > 0) and (.architecture | length > 0) and (.inContainer | type == "boolean")' "$test_dir/info.json"
check "info has the listening URL" jq -e --arg url "$base" '.urls | index($url) != null' "$test_dir/info.json"
check "info has the paths" jq -e --arg root "$root" --arg gen "$test_dir/generated" \
  '.paths.artifacts == ($root + "/config") and .paths.localSettings == ($root + "/apim-local.yaml") and .paths.overrides == null and .paths.generated == $gen' "$test_dir/info.json"
check "info has the expression and start details" jq -e '.debugExpressions == true and (.startedAt | type == "string")' "$test_dir/info.json"

# ---- Shutdown (#6): the response comes back, then the process exits within 5 seconds.
check "shutdown is accepted" bash -c "[[ \$(curl -s -o /dev/null -w '%{http_code}' -X POST '$base/_local/api/shutdown') == 202 ]]"
for _ in {1..50}; do
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 0.1
done
check "the process exits within 5 seconds" bash -c "! kill -0 $pid 2>/dev/null"
wait "$pid" 2>/dev/null || true
pid=""

echo "Management API checks passed."
