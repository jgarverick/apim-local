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

# start_gateway <artifacts folder> <local settings file> [extra arguments]
start_gateway() {
  local artifacts="$1" settings="$2"
  shift 2
  dotnet "$root/src/ApimLocal.Gateway/bin/Debug/net10.0/ApimLocal.Gateway.dll" \
    --urls "$base" \
    --Gateway:ConfigPath="$artifacts" \
    --Gateway:LocalSettingsPath="$settings" \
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

stop_gateway() {
  kill "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
  pid=""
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

# =====================================================================
# Diagnostics (#7), against a scratch artifacts folder that changes between reloads.
# =====================================================================
diag="$test_dir/diag-artifacts"
mkdir -p "$diag/apis/diag"
printf '{"properties":{"path":"diag","subscriptionRequired":false}}\n' > "$diag/apis/diag/apiInformation.json"
cat > "$test_dir/diag-local.yaml" <<'YAML'
subscriptions: []
namedValues:
  missing: "{#APIM_LOCAL_REGRESSION_MISSING_TOKEN#}"
YAML

# write_policy <value element content>: line 3 holds an unsupported policy, line 4 the expression.
write_policy() {
  {
    echo '<policies>'
    echo '  <inbound>'
    echo '    <unknown-thing />'
    echo "    <set-header name=\"x-test\" exists-action=\"override\"><value>$1</value></set-header>"
    echo '  </inbound>'
    echo '  <backend><forward-request /></backend>'
    echo '  <outbound />'
    echo '  <on-error />'
    echo '</policies>'
  } > "$diag/apis/diag/policy.xml"
}
reload() {
  curl -fsS -X POST "$base/_local/api/reload" > /dev/null
  curl -fsS "$base/_local/api/config" > "$test_dir/config.json"
}

write_policy '@(context.Request.Method)'
start_gateway "$diag" "$test_dir/diag-local.yaml"
curl -fsS "$base/_local/api/config" > "$test_dir/config.json"
check "a policy warning has its file and line" jq -e --arg path "$diag/apis/diag/policy.xml" \
  '.diagnostics | any(.severity == "warning" and .code == "policy" and .file == "apis/diag/policy.xml" and .path == $path and .line == 3 and (.message | startswith("unknown-thing")))' "$test_dir/config.json"
check "an unresolved YAML token warning keeps its full source path" jq -e --arg path "$test_dir/diag-local.yaml" \
  '.diagnostics | any(.severity == "warning" and .file == $path and .path == $path and (.message | contains("APIM_LOCAL_REGRESSION_MISSING_TOKEN")))' "$test_dir/config.json"

write_policy '@(context.Request.Nope)'
reload
check "a compile error has the policy file and line" jq -e \
  '.diagnostics | any(.severity == "error" and .code == "expression-compile" and .file == "apis/diag/policy.xml" and .line == 4 and (.message | contains("Nope")))' "$test_dir/config.json"
check "a compile error has the generated file and line" jq -e --arg gen "$test_dir/generated/apis/diag.g.cs" \
  '.diagnostics | any(.code == "expression-compile" and .generatedFile == $gen and (.generatedLine | type == "number"))' "$test_dir/config.json"

write_policy '<broken'
reload
check "invalid XML has its line and column" jq -e \
  '.diagnostics | any(.severity == "error" and .code == "xml-invalid" and .file == "apis/diag/policy.xml" and .line == 4 and (.column | type == "number"))' "$test_dir/config.json"
check "the string lists are still there" jq -e '(.errors | length) > 0 and (.warnings | type == "array")' "$test_dir/config.json"
stop_gateway

# =====================================================================
# Health, info, and shutdown (#6), against the sample configuration.
# =====================================================================
start_gateway "$root/config" "$root/apim-local.yaml"

check "health answers" bash -c "curl -fsS '$base/_local/health' | jq -e '.status == \"ok\"'"
curl -fsS "$base/_local/api/info" > "$test_dir/info.json"
check "info has the contract version" jq -e '.name == "apim-local" and .apiVersion == 1 and (.version | type == "string")' "$test_dir/info.json"
check "info has this process ID" jq -e --argjson pid "$pid" '.processId == $pid' "$test_dir/info.json"
check "info has runtime details" jq -e '(.runtime | startswith(".NET")) and (.os | length > 0) and (.architecture | length > 0) and (.inContainer | type == "boolean")' "$test_dir/info.json"
check "info has the listening URL" jq -e --arg url "$base" '.urls | index($url) != null' "$test_dir/info.json"
check "info has the paths" jq -e --arg root "$root" --arg gen "$test_dir/generated" \
  '.paths.artifacts == ($root + "/config") and .paths.localSettings == ($root + "/apim-local.yaml") and .paths.overrides == null and .paths.generated == $gen' "$test_dir/info.json"
check "info has the expression and start details" jq -e '.debugExpressions == true and (.startedAt | type == "string")' "$test_dir/info.json"

# ---- Expressions and config events (#8)
curl -fsS "$base/_local/api/expressions" > "$test_dir/expressions.json"
check "expressions list the current generation" jq -e '(.generation | type == "number") and (.expressions | length > 0)' "$test_dir/expressions.json"
check "an expression has its policy location" jq -e --arg path "$root/config/apis/shop/operations/get-order/policy.xml" \
  '.expressions | any(.file == "apis/shop/operations/get-order/policy.xml" and .path == $path and .line == 9 and .section == "inbound" and .policy == "set-variable" and .isBlock == false)' "$test_dir/expressions.json"
gen_file="$(jq -r '.expressions[] | select(.file == "apis/shop/operations/get-order/policy.xml" and .line == 9) | .generatedFile' "$test_dir/expressions.json")"
gen_line="$(jq -r '.expressions[] | select(.file == "apis/shop/operations/get-order/policy.xml" and .line == 9) | .generatedLine' "$test_dir/expressions.json")"
check "the generated line holds that expression" bash -c "sed -n '${gen_line}p' '$gen_file' | grep -q 'MatchedParameters'"
check "the method name is fully qualified" jq -e '.expressions | all(.method | startswith("ApimLocal.Generated."))' "$test_dir/expressions.json"
check "blocks are marked" jq -e '.expressions | any(.isBlock == true)' "$test_dir/expressions.json"
curl -sN --max-time 4 "$base/_local/api/events" > "$test_dir/events.txt" &
events_pid=$!
sleep 1
curl -fsS -X POST "$base/_local/api/reload" > /dev/null
wait "$events_pid" 2>/dev/null || true
check "config events include the generation" bash -c "grep -A1 '^event: config' '$test_dir/events.txt' | grep '^data:' | sed 's/^data: //' | jq -e '.generation | type == \"number\"'"

curl -fsS "$base/_local/api/config" > "$test_dir/config.json"
check "the sample config has no error diagnostics" jq -e '[.diagnostics[] | select(.severity == "error")] == []' "$test_dir/config.json"

# Shutdown: the response comes back, then the process exits within 5 seconds.
check "shutdown is accepted" bash -c "[[ \$(curl -s -o /dev/null -w '%{http_code}' -X POST '$base/_local/api/shutdown') == 202 ]]"
for _ in {1..50}; do
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 0.1
done
check "the process exits within 5 seconds" bash -c "! kill -0 $pid 2>/dev/null"
wait "$pid" 2>/dev/null || true
pid=""

# =====================================================================
# Ready line, management key, and short options (#9), started the way tools start it.
# =====================================================================
dotnet run --project "$root/tests/DiagnosticParserRegression"
Gateway__ManagementKey=test-key dotnet "$root/src/ApimLocal.Gateway/bin/Debug/net10.0/ApimLocal.Gateway.dll" \
  --port 0 --artifacts "$root/config" --settings "$root/apim-local.yaml" --generated "$test_dir/generated-key" \
  > "$test_dir/key.log" 2>&1 &
pid=$!
ready=""
for _ in {1..150}; do
  ready="$(grep -m1 '^APIM-LOCAL-READY ' "$test_dir/key.log" || true)"
  if [[ -n "$ready" ]] || ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 0.1
done
echo "${ready#APIM-LOCAL-READY }" > "$test_dir/ready.json"
check "the ready line reports the chosen port" jq -e --argjson pid "$pid" \
  '(.url | test("^http://127\\.0\\.0\\.1:[0-9]+$")) and (.url | endswith(":0") | not) and .pid == $pid and .apiVersion == 1 and .configLoaded == true' "$test_dir/ready.json"
url="$(jq -r .url "$test_dir/ready.json")"
code() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
check "health doesn't need the key" test "$(code "$url/_local/health")" = 200
check "the API needs the key" test "$(code "$url/_local/api/info")" = 401
check "a wrong key is refused" test "$(code -H 'X-ApimLocal-Key: wrong' "$url/_local/api/info")" = 401
check "the right key is accepted" test "$(code -H 'X-ApimLocal-Key: test-key' "$url/_local/api/info")" = 200
check "the protected namespace is case-insensitive" test "$(code "$url/_LOCAL/api/info")" = 401
check "short options set the paths" bash -c "curl -fsS -H 'X-ApimLocal-Key: test-key' '$url/_local/api/info' | jq -e --arg root '$root' --arg gen '$test_dir/generated-key' '.paths.artifacts == (\$root + \"/config\") and .paths.localSettings == (\$root + \"/apim-local.yaml\") and .paths.generated == \$gen'"
check "the echo backend stays open" test "$(code "$url/_local/echo/x")" = 200
check "the control surface needs the key" test "$(code "$url/_local/ui")" = 401
curl -s -D "$test_dir/ui-headers.txt" -o /dev/null "$url/_local/ui?key=test-key"
check "opening the control surface with the key sets an HttpOnly cookie" bash -c "grep -qi '^set-cookie: apim-local-key=test-key;.*httponly' '$test_dir/ui-headers.txt' && grep -qi '^location: /_local/ui' '$test_dir/ui-headers.txt'"
check "the cookie authenticates the page's requests" test "$(code -b 'apim-local-key=test-key' "$url/_local/api/config")" = 200
curl -fsS -H 'X-ApimLocal-Key: test-key' "$url/_local/api/config" > "$test_dir/key-config.json"
check "configuration JSON doesn't expose either management key casing" jq -e \
  '(.options | has("ManagementKey") | not) and (.options | has("managementKey") | not)' "$test_dir/key-config.json"
curl -fsS -H 'X-ApimLocal-Key: test-key' "$url/_local/status" > "$test_dir/key-status.json"
check "status JSON doesn't expose either management key casing" jq -e \
  '(.options | has("ManagementKey") | not) and (.options | has("managementKey") | not)' "$test_dir/key-status.json"

# Embedded control surface: a UI session instead of the cookie.
curl -fsS -X POST -H 'X-ApimLocal-Key: test-key' "$url/_local/api/ui-session" > "$test_dir/ui-session.json"
session="$(jq -r .session "$test_dir/ui-session.json")"
check "UI session response doesn't expose either management key casing" jq -e \
  '(has("ManagementKey") | not) and (has("managementKey") | not)' "$test_dir/ui-session.json"
check "minting a UI session needs the key" test "$(code -X POST "$url/_local/api/ui-session")" = 401
check "a UI session is returned with the page path" test -n "$session" -a "$session" != null
check "the session in the address opens the control surface" test "$(code "$url/_local/ui?session=$session")" = 200
check "the session header authenticates the page's requests" test "$(code -H "X-ApimLocal-Session: $session" "$url/_local/api/config")" = 200
check "the session in the address opens the event stream" bash -c "curl -s -m 2 -o /dev/null -w '%{http_code}' '$url/_local/api/events?session=$session' | grep -q 200"
check "the session in the address doesn't open other endpoints" test "$(code "$url/_local/api/config?session=$session")" = 401
check "an unknown session is refused" test "$(code -H 'X-ApimLocal-Session: nope' "$url/_local/api/config")" = 401

# An SSE reader must be cancelled by application stopping even while its client remains connected.
curl -sN -H 'X-ApimLocal-Key: test-key' "$url/_local/api/events" > "$test_dir/stopping-events.txt" &
events_pid=$!
for _ in {1..50}; do
  grep -q '^: connected' "$test_dir/stopping-events.txt" && break
  sleep 0.1
done
check "the event stream connected" grep -q '^: connected' "$test_dir/stopping-events.txt"
check "shutdown is accepted with an active event stream" bash -c "[[ \$(curl -s -o /dev/null -w '%{http_code}' -H 'X-ApimLocal-Key: test-key' -X POST '$url/_local/api/shutdown') == 202 ]]"
for _ in {1..50}; do
  if ! kill -0 "$events_pid" 2>/dev/null; then break; fi
  sleep 0.1
done
check "application stopping closes the event stream" bash -c "! kill -0 $events_pid 2>/dev/null"
wait "$events_pid" 2>/dev/null || true
for _ in {1..50}; do
  if ! kill -0 "$pid" 2>/dev/null; then break; fi
  sleep 0.1
done
check "shutdown exits the gateway with an active event stream" bash -c "! kill -0 $pid 2>/dev/null"
wait "$pid" 2>/dev/null || true
pid=""

echo "Management API checks passed."
