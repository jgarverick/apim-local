import * as assert from "assert";
import * as fs from "fs";
import * as os from "os";
import * as path from "path";
import {
  GatewayNotFoundError, KEY_ENV, composeArgs, hostUser, containerName, dockerRunArgs, dockerRunEnv, findTool, gatewayArgs, localCommand, parseDockerPort,
} from "../../core/commands";
import { ResolvedSettings, resolveSettings } from "../../core/settings";
import { makeArtifacts, rawSettings } from "./settings.test";

describe("command lines", () => {
  let root: string;
  let s: ResolvedSettings;
  beforeEach(() => {
    root = fs.mkdtempSync(path.join(os.tmpdir(), "apim-local-test-"));
    makeArtifacts(path.join(root, "artifacts"));
    fs.writeFileSync(path.join(root, "apim-local.yaml"), "");
    s = resolveSettings(rawSettings({ overridesPath: "configuration.local.yaml" }), root);
  });
  afterEach(() => fs.rmSync(root, { recursive: true, force: true }));

  it("passes the paths and port as arguments", () => {
    assert.deepStrictEqual(gatewayArgs(s, 0), [
      "--artifacts", path.join(root, "artifacts"),
      "--settings", path.join(root, "apim-local.yaml"),
      "--overrides", path.join(root, "configuration.local.yaml"),
      "--generated", path.join(root, ".apim-local", "generated"),
      "--port", "0",
    ]);
  });

  describe("localCommand", () => {
    it("prefers the global tool", () => {
      const cl = localCommand(s, 8080, "k", { globalTool: "/tools/apim-local", localTool: true });
      assert.strictEqual(cl.command, "/tools/apim-local");
      assert.strictEqual(cl.args[0], "--artifacts");
    });

    it("uses the workspace's local tool next", () => {
      const cl = localCommand(s, 8080, "k", { localTool: true });
      assert.deepStrictEqual([cl.command, ...cl.args.slice(0, 4)], ["dotnet", "tool", "run", "apim-local", "--"]);
    });

    it("explains how to install the tool when it's missing", () => {
      assert.throws(() => localCommand(s, 8080, "k", { localTool: false }), (e: unknown) => e instanceof GatewayNotFoundError && /dotnet tool install --global apim-local/.test((e as Error).message));
    });

    it("runs a DLL with dotnet", () => {
      const dll = path.join(root, "ApimLocal.Gateway.dll");
      fs.writeFileSync(dll, "");
      const cl = localCommand({ ...s, local: { gateway: "ApimLocal.Gateway.dll", dotnetPath: "/usr/bin/dotnet" } }, 8080, "k");
      assert.deepStrictEqual([cl.command, cl.args[0]], ["/usr/bin/dotnet", dll]);
    });

    it("runs a project with dotnet run", () => {
      const proj = path.join(root, "ApimLocal.Gateway.csproj");
      fs.writeFileSync(proj, "");
      const cl = localCommand({ ...s, local: { gateway: proj, dotnetPath: "dotnet" } }, 8080, "k");
      assert.deepStrictEqual(cl.args.slice(0, 4), ["run", "--project", proj, "--"]);
    });

    it("rejects a missing or unknown gateway path", () => {
      assert.throws(() => localCommand({ ...s, local: { gateway: "missing.dll", dotnetPath: "dotnet" } }, 8080, "k"), /doesn't exist/);
      fs.writeFileSync(path.join(root, "gateway.exe"), "");
      assert.throws(() => localCommand({ ...s, local: { gateway: "gateway.exe", dotnetPath: "dotnet" } }, 8080, "k"), /must be "tool"/);
    });

    it("keeps the key out of the command line", () => {
      const cl = localCommand(s, 8080, "secret-key", { localTool: true });
      assert.ok(!cl.args.join(" ").includes("secret-key"));
      assert.strictEqual(cl.env[KEY_ENV], "secret-key");
    });
  });

  it("finds a global tool on PATH and a local tool in the manifest", () => {
    const bin = path.join(root, "bin");
    fs.mkdirSync(bin);
    const exe = path.join(bin, process.platform === "win32" ? "apim-local.exe" : "apim-local");
    fs.writeFileSync(exe, "");
    fs.mkdirSync(path.join(root, ".config"));
    fs.writeFileSync(path.join(root, ".config", "dotnet-tools.json"), JSON.stringify({ version: 1, tools: { "apim-local": { version: "0.1.0" } } }));
    assert.deepStrictEqual(findTool(root, bin), { globalTool: exe, localTool: true });
    assert.deepStrictEqual(findTool(path.join(root, "artifacts"), ""), { globalTool: undefined, localTool: false });
  });

  describe("docker", () => {
    const mounts = (args: string[]) => args.flatMap((a, i) => (a === "--mount" ? [args[i + 1]] : []));

    it("mounts the workspace at its own paths on macOS and Linux, publishes on 127.0.0.1, and maps the host", () => {
      const args = dockerRunArgs(s, 8080, "k", "", "linux");
      const pairs = (flag: string) => args.flatMap((a, i) => (a === flag ? [args[i + 1]] : []));
      assert.deepStrictEqual(pairs("--publish"), ["127.0.0.1:8080:8080"]);
      const a = path.join(root, "artifacts"), g = path.join(root, ".apim-local", "generated"), l = path.join(root, "apim-local.yaml"), o = path.join(root, "configuration.local.yaml");
      assert.deepStrictEqual(mounts(args), [
        `type=bind,source=${a},target=${a},readonly`,
        `type=bind,source=${g},target=${g}`,
        `type=bind,source=${l},target=${l},readonly`,
        `type=bind,source=${o},target=${o},readonly`,
      ]);
      assert.deepStrictEqual(pairs("--add-host"), ["host.docker.internal:host-gateway"]);
      assert.strictEqual(args.at(-1), "ghcr.io/jgarverick/apim-local:latest");
      assert.strictEqual(pairs("--name")[0], containerName(root));
      const env = dockerRunEnv(s, "k", "linux");
      assert.strictEqual(env.Gateway__ConfigPath, a);
      assert.strictEqual(env.Gateway__GeneratedPath, g);
    });

    it("mounts under /config and /settings on Windows", () => {
      assert.deepStrictEqual(mounts(dockerRunArgs(s, 8080, "k", "", "win32")).map(m => m.split(",target=")[1]),
        ["/config,readonly", "/apim-local/generated", "/settings/apim-local.yaml,readonly", "/settings/overrides.yaml,readonly"]);
      const env = dockerRunEnv(s, "k", "win32");
      assert.deepStrictEqual([env.Gateway__ConfigPath, env.Gateway__GeneratedPath, env.Gateway__LocalSettingsPath, env.Gateway__OverridesPath],
        ["/config", "/apim-local/generated", "/settings/apim-local.yaml", "/settings/overrides.yaml"]);
    });

    it("runs as the host user on Linux only", () => {
      assert.deepStrictEqual(dockerRunArgs(s, 8080, "k", "1000:1000").filter((a, i, all) => all[i - 1] === "--user"), ["1000:1000"]);
      assert.ok(!dockerRunArgs(s, 8080, "k", "").includes("--user"));
      assert.strictEqual(hostUser("win32"), undefined);
      assert.strictEqual(hostUser("darwin"), undefined);
    });

    it("lets Docker choose the host port for port 0", () => {
      assert.ok(dockerRunArgs(s, 0, "k").includes("127.0.0.1::8080"));
    });

    it("passes the key and paths through the environment by name only", () => {
      const args = dockerRunArgs(s, 8080, "secret-key");
      assert.ok(!args.join(" ").includes("secret-key"));
      const env = dockerRunEnv(s, "secret-key");
      assert.strictEqual(env[KEY_ENV], "secret-key");
      assert.strictEqual(env.Gateway__ExpressionSourceMapping, "policy", "breakpoints go in policy XML by default");
      for (const name of Object.keys(env)) assert.ok(args.includes(name), `--env ${name}`);
    });

    it("names the container per workspace", () => {
      assert.strictEqual(containerName("/a"), containerName("/a"));
      assert.notStrictEqual(containerName("/a"), containerName("/b"));
      assert.match(containerName("/a"), /^apim-local-[0-9a-f]{8}$/);
    });

    it("builds compose commands with the resolved file", () => {
      const c = composeArgs({ ...s, docker: { ...s.docker, composeFile: "docker-compose.yml" } }, "up", "--detach", "apim-local");
      assert.deepStrictEqual(c, ["compose", "--file", path.join(root, "docker-compose.yml"), "up", "--detach", "apim-local"]);
    });

    it("parses docker port output", () => {
      assert.strictEqual(parseDockerPort("127.0.0.1:49153\n"), 49153);
      assert.strictEqual(parseDockerPort("0.0.0.0:8080\n[::]:8080\n"), 8080);
      assert.strictEqual(parseDockerPort(""), undefined);
    });
  });
});
