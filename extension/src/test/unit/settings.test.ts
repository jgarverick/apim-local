import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import {
  RawSettings, SettingsError, findArtifactsFolder, findLocalSettings, resolvePath, resolveSettings, substitute,
} from "../../core/settings";

export function rawSettings(patch: Partial<RawSettings> = {}): RawSettings {
  return {
    mode: "local", artifactsPath: "", localSettingsPath: "", overridesPath: "", port: 8080, autoStart: false,
    generatedPath: "${workspaceFolder}/.apim-local/generated", debugExpressions: true, expressionSourceMapping: "policy", env: {},
    local: { gateway: "tool", dotnetPath: "dotnet" },
    docker: { image: "ghcr.io/jgarverick/apim-local:latest", composeFile: "", service: "apim-local" },
    attach: { url: "http://127.0.0.1:8080" },
    ...patch,
  };
}

/** Makes an APIOps-shaped folder: an apis folder and a policy.xml file. */
export function makeArtifacts(dir: string): string {
  fs.mkdirSync(path.join(dir, "apis"), { recursive: true });
  fs.writeFileSync(path.join(dir, "policy.xml"), "<policies />");
  return dir;
}

describe("settings", () => {
  let root: string;
  beforeEach(() => { root = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-test-")); });
  afterEach(() => fs.rmSync(root, { recursive: true, force: true }));

  it("substitutes workspace, home, and environment variables", () => {
    assert.strictEqual(substitute("${workspaceFolder}/a", "/ws"), "/ws/a");
    assert.strictEqual(substitute("${userHome}", "/ws"), os.homedir());
    assert.strictEqual(substitute("${env:APIM_TEST}/x", "/ws", { APIM_TEST: "v" }), "v/x");
    assert.strictEqual(substitute("${env:MISSING}", "/ws", {}), "");
  });

  it("resolves relative paths against the workspace folder", () => {
    assert.strictEqual(resolvePath("artifacts", root), path.join(root, "artifacts"));
    assert.strictEqual(resolvePath("", root), "");
    assert.strictEqual(resolvePath("~/x", root), path.join(os.homedir(), "x"));
  });

  it("finds the shallowest artifacts folder and skips build and dependency folders", () => {
    makeArtifacts(path.join(root, "node_modules", "pkg"));
    makeArtifacts(path.join(root, "deep", "er", "artifacts"));
    const expected = makeArtifacts(path.join(root, "apim", "artifacts"));
    assert.strictEqual(findArtifactsFolder(root), expected);
  });

  it("returns nothing when there's no artifacts folder", () => {
    fs.mkdirSync(path.join(root, "apis"));
    assert.strictEqual(findArtifactsFolder(root), undefined);
  });

  it("finds apim-local.yaml in the artifacts folder, then its parent", () => {
    const artifacts = makeArtifacts(path.join(root, "artifacts"));
    fs.writeFileSync(path.join(root, "apim-local.yaml"), "");
    assert.strictEqual(findLocalSettings(artifacts), path.join(root, "apim-local.yaml"));
    fs.writeFileSync(path.join(artifacts, "apim-local.yaml"), "");
    assert.strictEqual(findLocalSettings(artifacts), path.join(artifacts, "apim-local.yaml"));
  });

  it("resolves detected paths and the default generated folder", () => {
    const artifacts = makeArtifacts(path.join(root, "artifacts"));
    fs.writeFileSync(path.join(root, "apim-local.yaml"), "");
    const s = resolveSettings(rawSettings({ env: { A: "${workspaceFolder}" } }), root);
    assert.strictEqual(s.artifactsPath, artifacts);
    assert.strictEqual(s.localSettingsPath, path.join(root, "apim-local.yaml"));
    assert.strictEqual(s.generatedPath, path.join(root, ".apim-local", "generated"));
    assert.strictEqual(s.overridesPath, "");
    assert.strictEqual(s.env.A, root);
  });

  it("explains a missing artifacts folder", () => {
    assert.throws(() => resolveSettings(rawSettings(), root), (e: unknown) => e instanceof SettingsError && /apimLocal\.artifactsPath/.test((e as Error).message));
    assert.throws(() => resolveSettings(rawSettings({ artifactsPath: "nope" }), root), /doesn't exist/);
  });

  it("doesn't need artifacts in attach mode", () => {
    assert.strictEqual(resolveSettings(rawSettings({ mode: "attach" }), root).artifactsPath, "");
  });
});
