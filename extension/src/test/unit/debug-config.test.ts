import * as assert from "assert";
import {
  VSDBG_FALLBACK_BASE, dockerAttachConfig, isMicrosoftVsCode, localAttachConfig, vsdbgBaseFromScript, vsdbgRuntimeId, vsdbgUrl,
} from "../../core/debugConfig";

describe("debug configurations", () => {
  it("attaches locally by process ID, stopping only in expressions", () => {
    assert.deepStrictEqual(localAttachConfig(4242), { type: "coreclr", request: "attach", name: "APIM Local: gateway", processId: 4242, justMyCode: true, apimLocal: true });
  });

  it("attaches in a container through docker exec, mapping container paths to the workspace", () => {
    const c = dockerAttachConfig({ containerId: "abc", processId: 1, workspaceFolder: "C:\\ws", pathMap: { "/config": "C:\\ws\\artifacts", "/apim-local/generated": "C:\\ws\\.apim-local\\generated" } });
    assert.deepStrictEqual(c.pipeTransport, { pipeCwd: "C:\\ws", pipeProgram: "docker", pipeArgs: ["exec", "-i", "abc"], debuggerPath: "/vsdbg/vsdbg", quoteArgs: false });
    assert.deepStrictEqual(c.sourceFileMap, { "/config": "C:\\ws\\artifacts", "/apim-local/generated": "C:\\ws\\.apim-local\\generated" });
    assert.strictEqual(c.processId, 1);
  });

  it("needs no source map when the container sees the workspace's own paths", () => {
    const c = dockerAttachConfig({ containerId: "abc", processId: 1, workspaceFolder: "/ws", pathMap: { "/ws/artifacts": "/ws/artifacts", "/ws/gen": "/ws/gen" } });
    assert.strictEqual(c.sourceFileMap, undefined);
  });

  it("picks the vsdbg runtime for the container", () => {
    assert.strictEqual(vsdbgRuntimeId("x86_64\n", false), "linux-x64");
    assert.strictEqual(vsdbgRuntimeId("aarch64", false), "linux-arm64");
    assert.strictEqual(vsdbgRuntimeId("x86_64", true), "linux-musl-x64");
    assert.strictEqual(vsdbgRuntimeId("aarch64", true), "linux-musl-arm64");
    assert.strictEqual(vsdbgRuntimeId("s390x", false), undefined);
  });

  it("reads the download base from Microsoft's script", () => {
    assert.strictEqual(vsdbgBaseFromScript('x=1\n__MetaBaseUrl=https://download.visualstudio.microsoft.com/download/pr/abc-123\n'), "https://download.visualstudio.microsoft.com/download/pr/abc-123");
    assert.strictEqual(vsdbgBaseFromScript('__MetaBaseUrl="https://download.visualstudio.microsoft.com/download/pr/q"\n'), "https://download.visualstudio.microsoft.com/download/pr/q");
    assert.strictEqual(vsdbgBaseFromScript("__MetaBaseUrl=https://example.com/evil\n"), undefined, "only Microsoft's download host");
    assert.strictEqual(vsdbgUrl(VSDBG_FALLBACK_BASE + "/", "linux-arm64"), VSDBG_FALLBACK_BASE + "/vsdbg-linux-arm64.tar.gz");
  });

  it("recognizes Microsoft's builds of VS Code", () => {
    assert.ok(isMicrosoftVsCode("Visual Studio Code"));
    assert.ok(isMicrosoftVsCode("Visual Studio Code - Insiders"));
    assert.ok(!isMicrosoftVsCode("VSCodium"));
    assert.ok(!isMicrosoftVsCode("Cursor"));
  });
});
