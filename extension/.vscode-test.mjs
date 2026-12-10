// Integration tests: VS Code against test-fixtures/workspace with this extension loaded.
// Set APIM_LOCAL_GATEWAY to a built ApimLocal.Gateway.dll (CI builds it first).
//   npm run test:integration   the extension alone, with other extensions turned off
//   npm run test:debug         debugging, with the C# extension installed
import { defineConfig } from "@vscode/test-cli";

export default defineConfig([
  {
    label: "integration",
    files: "out/test/integration/**/*.test.js",
    workspaceFolder: "test-fixtures/workspace",
    mocha: { ui: "tdd", timeout: 120000 },
    launchArgs: ["--disable-extensions"],
  },
  {
    label: "debug",
    files: "out/test/debug/**/*.test.js",
    workspaceFolder: "test-fixtures/workspace",
    installExtensions: ["ms-dotnettools.csharp"],
    mocha: { ui: "tdd", timeout: 180000 },
  },
]);
