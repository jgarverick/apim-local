// Integration tests: runs VS Code against test-fixtures/workspace with this extension loaded.
// Set APIM_LOCAL_GATEWAY to a built ApimLocal.Gateway.dll (CI builds it first).
import { defineConfig } from "@vscode/test-cli";

export default defineConfig({
  files: "out/test/integration/**/*.test.js",
  workspaceFolder: "test-fixtures/workspace",
  mocha: { ui: "tdd", timeout: 120000 },
  launchArgs: ["--disable-extensions"],
});
