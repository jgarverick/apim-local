#!/usr/bin/env bash
# End-to-end OAuth emulator and APIM value-cache/send-request checks.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
test_dir="$(mktemp -d "${TMPDIR:-/tmp}/apim-local-oauth.XXXXXXXX")"
test_dir="$(cd "$test_dir" && pwd -P)"
pid=""
cleanup() {
  if [[ -n "$pid" ]]; then kill "$pid" 2>/dev/null || true; wait "$pid" 2>/dev/null || true; fi
  rm -rf "$test_dir"
}
trap cleanup EXIT

port="${APIM_OAUTH_TEST_PORT:-18974}"
base="http://127.0.0.1:$port"
mkdir -p "$test_dir/artifacts/apis"/{client,exchange,cache,remove,ignore,copy,error}
for api in client exchange cache remove ignore copy error; do
  printf '{"properties":{"path":"%s","subscriptionRequired":false}}\n' "$api" > "$test_dir/artifacts/apis/$api/apiInformation.json"
done
cat > "$test_dir/local.yaml" <<'EOF'
namedValues:
  jwt-signing-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
  jwt-issuer: https://apim-local.test
  jwt-audience: api://subject
oauthEmulator:
  clients:
    - clientId: test-client
      clientSecret: test-secret
      audiences: [api://backend]
      scopes: [read]
EOF
cat > "$test_dir/artifacts/apis/client/policy.xml" <<EOF
<policies>
  <inbound>
    <cache-lookup-value key="client-token" variable-name="token" />
    <choose>
      <when condition="@(!context.Variables.ContainsKey(&quot;token&quot;))">
        <send-request mode="new" response-variable-name="tokenResponse" timeout="5">
          <set-url>$base/_local/oauth/token</set-url>
          <set-method>POST</set-method>
          <set-header name="Content-Type" exists-action="override"><value>application/x-www-form-urlencoded</value></set-header>
          <set-body>grant_type=client_credentials&amp;client_id=test-client&amp;client_secret=test-secret&amp;audience=api%3A%2F%2Fbackend&amp;scope=read</set-body>
        </send-request>
        <set-variable name="token" value="@((string)((IResponse)context.Variables[&quot;tokenResponse&quot;]).Body.As&lt;JObject&gt;()[&quot;access_token&quot;])" />
        <cache-store-value key="client-token" value="@((string)context.Variables[&quot;token&quot;])" duration="60" />
      </when>
    </choose>
    <return-response><set-body>@((string)context.Variables[&quot;token&quot;])</set-body></return-response>
  </inbound>
</policies>
EOF
cat > "$test_dir/artifacts/apis/exchange/policy.xml" <<EOF
<policies>
  <inbound>
    <set-variable name="subject" value="@(context.Request.Headers.GetValueOrDefault(&quot;Authorization&quot;, &quot;&quot;))" />
    <set-variable name="cacheKey" value="@(&quot;exchange|api://backend|read|&quot; + Convert.ToBase64String(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes((string)context.Variables[&quot;subject&quot;]))))" />
    <cache-lookup-value key="@((string)context.Variables[&quot;cacheKey&quot;])" variable-name="token" />
    <choose>
      <when condition="@(!context.Variables.ContainsKey(&quot;token&quot;))">
        <send-request response-variable-name="tokenResponse" timeout="5">
          <set-url>$base/_local/oauth/token</set-url>
          <set-method>POST</set-method>
          <set-header name="Content-Type"><value>application/x-www-form-urlencoded</value></set-header>
          <set-body>@(&quot;grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Atoken-exchange&amp;client_id=test-client&amp;client_secret=test-secret&amp;audience=api%3A%2F%2Fbackend&amp;scope=read&amp;subject_token_type=urn%3Aietf%3Aparams%3Aoauth%3Atoken-type%3Aaccess_token&amp;subject_token=&quot; + WebUtility.UrlEncode((string)context.Variables[&quot;subject&quot;]))</set-body>
        </send-request>
        <set-variable name="token" value="@((string)((IResponse)context.Variables[&quot;tokenResponse&quot;]).Body.As&lt;JObject&gt;()[&quot;access_token&quot;])" />
        <cache-store-value key="@((string)context.Variables[&quot;cacheKey&quot;])" value="@((string)context.Variables[&quot;token&quot;])" duration="3" />
      </when>
    </choose>
    <return-response><set-body>@((string)context.Variables[&quot;token&quot;])</set-body></return-response>
  </inbound>
</policies>
EOF
cat > "$test_dir/artifacts/apis/cache/policy.xml" <<'EOF'
<policies><inbound>
  <cache-lookup-value key="short" variable-name="value" default-value="miss" />
  <choose><when condition="@((string)context.Variables[&quot;value&quot;] == &quot;miss&quot;)">
    <cache-store-value key="short" value="@((string)context.Request.Headers.GetValueOrDefault(&quot;x-value&quot;, &quot;first&quot;))" duration="1" />
  </when></choose>
  <return-response><set-body>@((string)context.Variables[&quot;value&quot;])</set-body></return-response>
</inbound></policies>
EOF
cat > "$test_dir/artifacts/apis/remove/policy.xml" <<'EOF'
<policies><inbound><cache-remove-value key="short" /><return-response><set-body>removed</set-body></return-response></inbound></policies>
EOF
cat > "$test_dir/artifacts/apis/ignore/policy.xml" <<'EOF'
<policies><inbound>
  <send-request response-variable-name="response" timeout="1" ignore-error="true">
    <set-url>http://127.0.0.1:1/unreachable</set-url><set-method>GET</set-method>
  </send-request>
  <return-response><set-body>@(context.Variables.ContainsKey(&quot;response&quot;) &amp;&amp; context.Variables[&quot;response&quot;] == null ? &quot;ignored&quot; : &quot;unexpected&quot;)</set-body></return-response>
</inbound></policies>
EOF
cat > "$test_dir/artifacts/apis/copy/policy.xml" <<EOF
<policies><inbound>
  <send-request mode="copy" response-variable-name="response" timeout="5"><set-url>$base/_local/echo/copied</set-url></send-request>
  <return-response><set-body>@(((IResponse)context.Variables[&quot;response&quot;]).Body.As&lt;string&gt;())</set-body></return-response>
</inbound></policies>
EOF
cat > "$test_dir/artifacts/apis/error/policy.xml" <<EOF
<policies><inbound>
  <send-request response-variable-name="response">
    <set-url>$base/_local/oauth/token</set-url><set-method>POST</set-method>
    <set-header name="Content-Type"><value>application/x-www-form-urlencoded</value></set-header>
    <set-body>grant_type=client_credentials&amp;client_id=test-client&amp;client_secret=wrong</set-body>
  </send-request>
  <return-response><set-body>@(((IResponse)context.Variables[&quot;response&quot;]).StatusCode.ToString())</set-body></return-response>
</inbound></policies>
EOF

dotnet build "$root/ApimLocal.sln" --nologo >/dev/null
dotnet "$root/src/ApimLocal.Gateway/bin/Debug/net10.0/ApimLocal.Gateway.dll" \
  --urls "$base" --Gateway:ConfigPath="$test_dir/artifacts" \
  --Gateway:LocalSettingsPath="$test_dir/local.yaml" --Gateway:WatchConfig=false > "$test_dir/log" 2>&1 &
pid=$!
for _ in {1..100}; do
  if curl -fsS "$base/_local/status" > "$test_dir/status" 2>/dev/null; then break; fi
  if ! kill -0 "$pid" 2>/dev/null; then cat "$test_dir/log"; exit 1; fi
  sleep 0.1
done
jq -e --arg dir "$test_dir/artifacts" '.errors == [] and (.sources | index($dir) != null)' "$test_dir/status" >/dev/null || {
  cat "$test_dir/status"; cat "$test_dir/log"; exit 1;
}

request_token() {
  curl -sS -X POST "$base/_local/oauth/token" "$@"
}
claims() {
  jq -R 'split(".")[1] | gsub("-"; "+") | gsub("_"; "/") | . + ("=" * ((4 - (length % 4)) % 4)) | @base64d | fromjson'
}
token1="$(curl -fsS "$base/client")"
[[ "$token1" == "$(curl -fsS "$base/client")" ]]
echo "$token1" | claims | jq -e '.sub == "test-client" and .aud == "api://backend" and .scope == "read"' >/dev/null
subject="$(curl -fsS "$base/_local/token?sub=alice&ttl=20" | jq -r .access_token)"
alice="$(curl -fsS -H "Authorization: $subject" "$base/exchange")"
[[ "$alice" == "$(curl -fsS -H "Authorization: $subject" "$base/exchange")" ]]
echo "$alice" | claims | jq -e '.sub == "alice" and .aud == "api://backend" and .scope == "read"' >/dev/null
subject_exp="$(echo "$subject" | claims | jq -r .exp)"
alice_exp="$(echo "$alice" | claims | jq -r .exp)"
[[ "$alice_exp" -le "$subject_exp" ]]
subject2="$(curl -fsS "$base/_local/token?sub=bob" | jq -r .access_token)"
bob="$(curl -fsS -H "Authorization: $subject2" "$base/exchange")"
[[ "$alice" != "$bob" ]]
echo "$bob" | claims | jq -e '.sub == "bob"' >/dev/null

[[ "$(request_token -d 'grant_type=client_credentials&client_id=test-client&client_secret=wrong&audience=api%3A%2F%2Fbackend' | jq -r .error)" == "invalid_client" ]]
curl -sS -D "$test_dir/headers" -o /dev/null -d 'grant_type=client_credentials&client_id=test-client&client_secret=wrong' "$base/_local/oauth/token"
grep -iq '^www-authenticate: Basic ' "$test_dir/headers"
grep -iq '^cache-control: no-store' "$test_dir/headers"
[[ "$(request_token -d 'grant_type=client_credentials&client_id=test-client&client_secret=test-secret&audience=wrong' | jq -r .error)" == "invalid_target" ]]
[[ "$(request_token -d 'grant_type=client_credentials&client_id=test-client&client_secret=test-secret&audience=api%3A%2F%2Fbackend&scope=admin' | jq -r .error)" == "invalid_scope" ]]
request_token -u test-client:test-secret -d 'grant_type=client_credentials&audience=api%3A%2F%2Fbackend' | jq -e '.access_token and .expires_in == 300' >/dev/null
expired="$(curl -fsS "$base/_local/token?ttl=-120" | jq -r .access_token)"
[[ "$(request_token --data-urlencode "grant_type=urn:ietf:params:oauth:grant-type:token-exchange" --data-urlencode "client_id=test-client" --data-urlencode "client_secret=test-secret" --data-urlencode "audience=api://backend" --data-urlencode "subject_token_type=urn:ietf:params:oauth:token-type:access_token" --data-urlencode "subject_token=$expired" | jq -r .error)" == "invalid_grant" ]]
wrong_audience="$(curl -fsS "$base/_local/token?aud=wrong" | jq -r .access_token)"
for invalid in "$wrong_audience" "${subject}invalid"; do
  [[ "$(request_token --data-urlencode "grant_type=urn:ietf:params:oauth:grant-type:token-exchange" --data-urlencode "client_id=test-client" --data-urlencode "client_secret=test-secret" --data-urlencode "audience=api://backend" --data-urlencode "subject_token_type=urn:ietf:params:oauth:token-type:access_token" --data-urlencode "subject_token=$invalid" | jq -r .error)" == "invalid_grant" ]]
done

[[ "$(curl -fsS "$base/cache")" == "miss" ]]
[[ "$(curl -fsS "$base/cache")" == "first" ]]
sleep 2
[[ "$(curl -fsS -H 'x-value: second' "$base/cache")" == "miss" ]]
[[ "$(curl -fsS "$base/cache")" == "second" ]]
[[ "$(curl -fsS "$base/remove")" == "removed" ]]
[[ "$(curl -fsS "$base/cache")" == "miss" ]]
[[ "$(curl -fsS "$base/ignore")" == "ignored" ]]
[[ "$(curl -fsS "$base/error")" == "401" ]]
curl -fsS -X POST -H 'x-copy: yes' -d 'hello' "$base/copy" | jq -e '.method == "POST" and .headers["x-copy"] == "yes" and .body == "hello"' >/dev/null
cat > "$test_dir/artifacts/apis/error/policy.xml" <<'EOF'
<policies><inbound><send-request response-variable-name="result"><authentication-managed-identity resource="ignored" /></send-request></inbound></policies>
EOF
curl -fsS -X POST "$base/_local/reload" | jq -e '.reloaded == false and (.errors | any(contains("isn'\''t supported")))' >/dev/null
[[ "$(curl -fsS "$base/error")" == "401" ]]
cp "$test_dir/artifacts/apis/remove/policy.xml" "$test_dir/artifacts/apis/error/policy.xml"
curl -fsS -X POST "$base/_local/reload" | jq -e '.reloaded == true' >/dev/null
[[ "$(curl -fsS "$base/client")" != "$token1" ]]
cat > "$test_dir/local.yaml" <<'EOF'
namedValues:
  jwt-signing-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
EOF
curl -fsS -X POST "$base/_local/reload" | jq -e '.reloaded == true' >/dev/null
[[ "$(curl -s -o /dev/null -w '%{http_code}' -X POST "$base/_local/oauth/token")" == "404" ]]
echo "OAuth and policy-cache checks passed."
