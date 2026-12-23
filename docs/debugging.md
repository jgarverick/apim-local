# Debug policy expressions

The gateway turns each policy file's expressions into a C# source file under
`.apim-local/generated`, next to your artifacts folder. Each expression becomes one static method,
named after its line and policy, with a comment that points back to the policy:

```csharp
// apis/shop/operations/get-order/policy.xml:9 > inbound > set-variable
public static object Line9_SetVariable(GatewayContext context)
{
    return context.Request.MatchedParameters["orderId"];
}
```

The folder mirrors the artifacts layout, so `apis/shop/operations/get-order/policy.xml` becomes
`apis/shop/operations/get-order.g.cs`. All files compile into one assembly per generation. The
gateway writes it to `.apim-local/generated/bin/` with its PDB next to it, and loads it into a
collectible `AssemblyLoadContext`. Debuggers find the symbols there the same way they do for any
other DLL.

## Debug in VS Code

The repository includes `.vscode/launch.json` and `.vscode/tasks.json` for the
[C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp).

1.  In **Run and Debug**, select **Gateway (launch)** and press F5. The task builds the gateway
    and starts it under the debugger. To debug a gateway that's already running, use
    **Gateway (attach)** instead and pick the `ApimLocal.Gateway` process.
1.  After the gateway loads its configuration, open the generated file for the policy, such as
    `.apim-local/generated/apis/shop/operations/get-order.g.cs`, and set a breakpoint in a method.
1.  Send a request that runs the policy, from the control surface's **Console** or with curl. The
    debugger stops in the expression, with `context` and your locals available.

To debug a gateway that Aspire runs, see
[Attach and debug from VS Code](aspire.md#attach-and-debug-from-vs-code).

In Visual Studio or Rider, open `ApimLocal.sln`, start the gateway with the debugger, and follow
the same steps. You can also put `System.Diagnostics.Debugger.Break();` in an `@{...}` block.

Exceptions thrown by an expression include the generated file and line in their stack trace,
which the gateway writes to its log.

## Break in the policy XML

To set breakpoints in the policy files themselves instead of the generated files, set
`Gateway:ExpressionSourceMapping` to `policy`. The gateway then wraps each expression in `#line`
directives that point at its lines in the policy file, and hides the generated method's braces
from the debugger:

```csharp
public static object Line9_SetVariable(GatewayContext context)
#line hidden
{
#line 9 "/path/to/artifacts/apis/shop/operations/get-order/policy.xml"
    return context.Request.MatchedParameters["orderId"];
#line hidden
}
#line default
```

The debugger stops on the policy line where the expression's code starts, and steps through a
multi-line `@{...}` block line by line. Locals, `context`, and hot reload work the same way as with
the generated files.

1.  In VS Code, set `"debug.allowBreakpointsEverywhere": true` in your settings, because VS Code
    doesn't allow breakpoints in XML files otherwise.
1.  Select **Gateway (launch, break in policy XML)** in **Run and Debug** and press F5.
1.  Set a breakpoint on the line of an expression in a `policy.xml` file. For an `@{...}` block,
    use a line of code inside the block, not the line with `@{`.

`GET /_local/api/expressions` reports the line each expression's code starts on as `codeLine`.

> [!NOTE]
> The PDB records the policy path as the gateway sees it. In Docker, that's a path under
> `/config`, so map it to your local folder with the debugger's source file map. The
> end-to-end test covers netcoredbg. The VS Code C# debugger and Visual Studio aren't tested yet.

## Hot reload and breakpoints

Editing a policy doesn't need a restart. On reload, the gateway regenerates the sources, compiles
them in the running process, loads the new generation, and unloads the old one after in-flight
requests finish. If the expressions didn't change, for example after an edit to
`apim-local.yaml`, the gateway reuses the existing assembly.

Only the generated files whose policies changed are rewritten, so breakpoints in other files keep
their lines. If you edit the policy that holds a breakpoint, set the breakpoint again in the
regenerated file. The PDB embeds each generation's source, so the debugger always shows the code
that's actually running.

Debuggers differ in how they handle a new generation within one debugging session. Visual Studio
and the VS Code C# debugger rebind breakpoints when a module loads. netcoredbg binds a source file
to the first module that contains it, so after a reload, start a new netcoredbg session to break
in the new code.

> [!NOTE]
> Generated files are rewritten on every reload, so edit the policy XML, not the `.g.cs` file. Add
> `.apim-local/` to your repository's `.gitignore`.

## Test debugging end to end

`scripts/debug-test.py` checks the whole debugging path with
[netcoredbg](https://github.com/Samsung/netcoredbg), an open-source .NET debugger that speaks the
Debug Adapter Protocol. It attaches to a running gateway, sets breakpoints in the generated
sources, sends requests, and checks that the debugger stops with `context` and locals available.
Then it edits a policy, waits for the hot reload, and checks that a breakpoint stops in the new
generation.

1.  Download netcoredbg for your platform from its
    [releases page](https://github.com/Samsung/netcoredbg/releases).
1.  Start the gateway with the sample configuration.
1.  From the repository root, run the test with the gateway's process ID:

    ```bash
    python3 scripts/debug-test.py --netcoredbg /path/to/netcoredbg --pid <gateway process id>
    ```

    For a gateway started with `Gateway:ExpressionSourceMapping=policy`, add `--mapping policy`
    to set the breakpoints in the policy XML instead.

The script needs Python 3.9 or later and no other packages. It restores the policy file it edits.
