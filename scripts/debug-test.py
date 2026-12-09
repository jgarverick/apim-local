#!/usr/bin/env python3
"""
End-to-end test for debugging policy expressions.

Attaches netcoredbg (https://github.com/Samsung/netcoredbg) to a running gateway over the
Debug Adapter Protocol, sets breakpoints in the generated expression sources, sends requests
that hit them, and checks that the debugger stops with `context` and locals available. Then it
edits a policy so the gateway hot reloads, and checks that a breakpoint stops in the new code.

netcoredbg binds a source file to the first module that contains it and doesn't rebind it to a newer
module with the same file within one session, so the test starts a new debugger session after the
reload. Visual Studio and the VS Code C# debugger rebind breakpoints when a module loads.

With --mapping policy, the test sets breakpoints in the policy XML instead, for a gateway running
with Gateway:ExpressionSourceMapping=policy.

Requires the sample configuration, Python 3.9+, and no third-party packages.

  python3 scripts/debug-test.py --netcoredbg /path/to/netcoredbg --pid <gateway process id> [--mapping policy]

Run it from the repository root. The gateway must be running with Gateway:DebugExpressions=true
(the default) so locals aren't optimized away.
"""
import argparse
import json
import os
import pathlib
import re
import subprocess
import sys
import threading
import time
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parent.parent
POLICY = ROOT / "config/apis/shop/operations/get-order/policy.xml"


def attach(debugger, pid):
    dap = Dap(debugger)
    dap.request("initialize", {"adapterID": "coreclr", "linesStartAt1": True, "columnsStartAt1": True, "pathFormat": "path"})
    dap.request("attach", {"processId": pid})
    dap.wait_event("initialized")
    return dap


class Dap:
    """Minimal Debug Adapter Protocol client over stdio."""

    def __init__(self, debugger):
        self.proc = subprocess.Popen([debugger, "--interpreter=vscode"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        self.seq = 0
        self.responses = {}
        self.events = []
        self.cv = threading.Condition()
        threading.Thread(target=self._reader, daemon=True).start()

    def _reader(self):
        stream = self.proc.stdout
        while True:
            header = b""
            while not header.endswith(b"\r\n\r\n"):
                ch = stream.read(1)
                if not ch:
                    return
                header += ch
            length = int(re.search(rb"Content-Length: (\d+)", header).group(1))
            msg = json.loads(stream.read(length))
            with self.cv:
                if msg["type"] == "response":
                    self.responses[msg["request_seq"]] = msg
                elif msg["type"] == "event":
                    self.events.append(msg)
                self.cv.notify_all()

    def request(self, command, args=None, timeout=30):
        self.seq += 1
        seq = self.seq
        body = json.dumps({"seq": seq, "type": "request", "command": command, "arguments": args or {}}).encode()
        self.proc.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
        self.proc.stdin.flush()
        with self.cv:
            if not self.cv.wait_for(lambda: seq in self.responses, timeout):
                raise TimeoutError(f"No response to {command}")
            res = self.responses.pop(seq)
        if not res.get("success"):
            raise RuntimeError(f"{command} failed: {res.get('message')}")
        return res.get("body", {})

    def wait_event(self, name, timeout=30, predicate=lambda e: True):
        deadline = time.monotonic() + timeout
        with self.cv:
            while True:
                for i, e in enumerate(self.events):
                    if e["event"] == name and predicate(e):
                        return self.events.pop(i)
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise TimeoutError(f"No {name} event")
                self.cv.wait(remaining)

    def close(self):
        try:
            self.request("disconnect", {"terminateDebuggee": False}, timeout=10)
        except Exception:
            pass
        self.proc.kill()


def http(base, path, headers):
    req = urllib.request.Request(base + path, headers=headers)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()


def find_line(path, needle):
    for i, line in enumerate(path.read_text().splitlines(), 1):
        if needle in line:
            return i
    raise LookupError(f"'{needle}' not found in {path}")


def evaluate(dap, frame_id, expression):
    return dap.request("evaluate", {"expression": expression, "frameId": frame_id, "context": "watch"})["result"]


results = []


def check(name, ok, detail=""):
    results.append(ok)
    print(f"  {'ok  ' if ok else 'FAIL'}  {name}{(': ' + detail) if detail else ''}")


def hit_breakpoint(dap, base, headers, path, label):
    """Sends a request in the background and waits for the debugger to stop. Returns (thread, frame, result holder)."""
    holder = {}
    t = threading.Thread(target=lambda: holder.update(response=http(base, path, headers)), daemon=True)
    t.start()
    stopped = dap.wait_event("stopped", timeout=30)
    thread_id = stopped["body"]["threadId"]
    frame = dap.request("stackTrace", {"threadId": thread_id, "levels": 5})["stackFrames"][0]
    check(f"{label}: stopped at a breakpoint", stopped["body"].get("reason") == "breakpoint", stopped["body"].get("reason", ""))
    return thread_id, frame, holder, t


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--netcoredbg", required=True, help="Path to the netcoredbg executable")
    ap.add_argument("--pid", type=int, required=True, help="Process ID of the running gateway")
    ap.add_argument("--base-url", default="http://localhost:8080")
    ap.add_argument("--generated", default=str(ROOT / ".apim-local/generated"), help="Generated expression sources folder")
    ap.add_argument("--mapping", choices=["generated", "policy"], default="generated",
                    help="Where breakpoints go: the generated .g.cs files, or the policy XML (Gateway:ExpressionSourceMapping=policy)")
    args = ap.parse_args()

    base = args.base_url
    generated = pathlib.Path(args.generated)
    policy_mode = args.mapping == "policy"
    # The file breakpoints go in, and the text that identifies each breakpoint line in it.
    op_file = POLICY if policy_mode else generated / "apis/shop/operations/get-order.g.cs"
    set_var_text = 'value="@(context.Request.MatchedParameters["orderId"])"' if policy_mode else 'return context.Request.MatchedParameters["orderId"]'
    print(f"Breakpoints go in {op_file.relative_to(ROOT) if policy_mode else op_file}")
    token = json.loads(http(base, "/_local/token?sub=debug-test", {})[1])["access_token"]
    headers = {"Ocp-Apim-Subscription-Key": "local-dev-key", "Authorization": "Bearer " + token}
    original_policy = POLICY.read_text()

    print(f"Attaching netcoredbg to process {args.pid}")
    dap = attach(args.netcoredbg, args.pid)
    try:

        # 1. Breakpoints in two generated methods: a one-line @(...) and a multi-line @{...} block.
        set_var_line = find_line(op_file, set_var_text)
        # Break on the line after "var jwt = ..." so both block locals are assigned.
        body_line = find_line(op_file, "var jwt = (Jwt)context.Variables")
        bps = dap.request("setBreakpoints", {"source": {"path": str(op_file)}, "breakpoints": [{"line": set_var_line}, {"line": body_line + 1}]})["breakpoints"]
        dap.request("configurationDone")
        # Breakpoints in already-loaded modules may verify immediately or through a later breakpoint event.
        verified = all(b.get("verified") for b in bps)
        if not verified:
            try:
                dap.wait_event("breakpoint", timeout=5, predicate=lambda e: e["body"]["breakpoint"].get("verified"))
                verified = True
            except TimeoutError:
                pass
        check("breakpoints bind to the expression assembly", verified, f"lines {set_var_line} and {body_line + 1} in {op_file.name}")

        # 2. Hit the @(...) expression and inspect context.
        thread_id, frame, holder, t = hit_breakpoint(dap, base, headers, "/shop/orders/42", "set-variable expression")
        check("top frame is the generated method", frame["name"].endswith("Line9_SetVariable(ApimLocal.Context.GatewayContext context)") or "Line9_SetVariable" in frame["name"], frame["name"])
        check(f"frame maps to the {'policy' if policy_mode else 'generated'} source", frame.get("source", {}).get("path") == str(op_file) and frame["line"] == set_var_line,
              f"{pathlib.Path(frame.get('source', {}).get('path', '?')).name}:{frame.get('line')}")
        scopes = dap.request("scopes", {"frameId": frame["id"]})["scopes"]
        names = [v["name"] for s in scopes for v in dap.request("variables", {"variablesReference": s["variablesReference"]})["variables"]]
        check("context is visible as a variable", "context" in names, ", ".join(names))
        value = evaluate(dap, frame["id"], 'context.Request.MatchedParameters["orderId"]')
        check("evaluate context.Request.MatchedParameters[\"orderId\"]", value.strip('"') == "42", value)
        check("evaluate context.Request.Method", evaluate(dap, frame["id"], "context.Request.Method").strip('"') == "GET")
        dap.request("continue", {"threadId": thread_id})

        # 3. The same request continues to the outbound @{...} block, with locals declared in the expression.
        stopped = dap.wait_event("stopped", timeout=30)
        thread_id = stopped["body"]["threadId"]
        frame = dap.request("stackTrace", {"threadId": thread_id, "levels": 5})["stackFrames"][0]
        check("set-body block: stopped at a breakpoint", "Line28_SetBody" in frame["name"], frame["name"])
        check("evaluate local jwt.Subject", evaluate(dap, frame["id"], "jwt.Subject").strip('"') == "debug-test")
        check("evaluate local echo[\"path\"]", "/api/v2/orders/42" in evaluate(dap, frame["id"], 'echo["path"].ToString()'))
        dap.request("continue", {"threadId": thread_id})
        t.join(30)
        check("request completes after continuing", holder.get("response", (0,))[0] == 200, str(holder.get("response", ("none",))[0]))

        # 4. Hot reload: change the expression, wait for a new generation, and hit the breakpoint again.
        before = json.loads(http(base, "/_local/api/config", {})[1])["expressionGeneration"]
        POLICY.write_text(original_policy.replace('MatchedParameters["orderId"]', 'MatchedParameters["orderId"].ToUpperInvariant()'))
        for _ in range(40):
            time.sleep(0.25)
            after = json.loads(http(base, "/_local/api/config", {})[1])["expressionGeneration"]
            if after != before:
                break
        check("policy edit hot reloads into a new generation", after != before, f"{before} → {after}")
        status, body = http(base, "/shop/orders/abc", headers)
        check("the new generation's code runs", status == 200 and json.loads(body).get("orderId") == "ABC", body[:60])

        # New debugger session, once the old generation has unloaded (see the note at the top).
        dap.close()
        time.sleep(7)
        dap = attach(args.netcoredbg, args.pid)
        new_line = find_line(op_file, 'MatchedParameters["orderId"].ToUpperInvariant()')
        dap.request("setBreakpoints", {"source": {"path": str(op_file)}, "breakpoints": [{"line": new_line}]})
        dap.request("configurationDone")
        thread_id, frame, holder, t = hit_breakpoint(dap, base, headers, "/shop/orders/abc", "after reload")
        check("frame is in the new generation's code", frame["line"] == new_line and "Line9_SetVariable" in frame["name"], f"{frame['name']} line {frame['line']}")
        check("evaluate in the new generation", evaluate(dap, frame["id"], 'context.Request.MatchedParameters["orderId"]').strip('"') == "abc")
        dap.request("setBreakpoints", {"source": {"path": str(op_file)}, "breakpoints": []})
        dap.request("continue", {"threadId": thread_id})
        t.join(30)
        check("request completes after reload", holder.get("response", (0,))[0] == 200)
    finally:
        POLICY.write_text(original_policy)
        dap.close()

    # 5. Once the debugger detaches and the reload settles, only one expression assembly stays loaded.
    time.sleep(8)
    loaded = json.loads(http(base, "/_local/api/config", {})[1])["loadedExpressionAssemblies"]
    check("old generations unload after detaching", loaded == 1, f"{loaded} loaded")

    passed = sum(results)
    print(f"\n{passed} passed, {len(results) - passed} failed")
    sys.exit(0 if passed == len(results) else 1)


if __name__ == "__main__":
    main()
