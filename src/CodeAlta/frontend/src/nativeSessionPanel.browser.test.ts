import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import { build } from "esbuild";
import { browserBaseArgs, browserExecutable, waitForBrowserPort } from "./browserTarget";

test("native child panels expose targeted stop and information without editing controls or prompt effects", { skip: !browserExecutable, timeout: 30_000 }, async () => {
  const root = await mkdtemp(join(tmpdir(), "codealta-native-panel-"));
  let browser: ReturnType<typeof spawn> | undefined; let socket: WebSocket | undefined;
  try {
    await build({ entryPoints: [fileURLToPath(new URL("./nativeSessionPanel.mount.tsx", import.meta.url))], outfile: join(root, "fixture.js"),
      bundle: true, platform: "browser", format: "iife", loader: { ".css": "empty" },
      plugins: [{ name: "isolated-native-panel", setup(bundle) {
        bundle.onResolve({ filter: /^#neoastra$/ }, () => ({ path: fileURLToPath(new URL("./demo-api.ts", import.meta.url)) }));
        bundle.onResolve({ filter: /^monaco-editor\/.*\?worker$/ }, args => ({ path: args.path, namespace: "fixture-worker" }));
        bundle.onLoad({ filter: /.*/, namespace: "fixture-worker" }, () => ({ loader: "js", contents: "export default class extends Worker {}" }));
      } }] });
    const page = join(root, "fixture.html");
    await writeFile(page, '<!doctype html><div id="app"></div><script src="fixture.js"></script>');
    browser = spawn(browserExecutable!, [...browserBaseArgs, `--user-data-dir=${join(root, "profile")}`, "--remote-debugging-port=0", "about:blank"], { stdio: ["ignore", "ignore", "pipe"], windowsHide: true });
    const port = await waitForBrowserPort(join(root, "profile"), browser);
    const pages: { type?: string; webSocketDebuggerUrl?: string }[] = await (await fetch(`http://127.0.0.1:${port}/json/list`, { signal: AbortSignal.timeout(5000) })).json();
    const tab = pages.find(value => value.type === "page"); assert.ok(tab?.webSocketDebuggerUrl);
    socket = new WebSocket(tab.webSocketDebuggerUrl);
    await new Promise<void>((resolve, reject) => { socket!.addEventListener("open", () => resolve(), { once: true }); socket!.addEventListener("error", () => reject(Error("browser unavailable")), { once: true }); });
    let sequence = 0;
    const command = (method: string, params: object = {}) => new Promise<{ result?: { value?: unknown }; exceptionDetails?: unknown }>((resolve, reject) => {
      const id = ++sequence; const timer = setTimeout(() => reject(Error(`browser ${method} timed out`)), 5000);
      const reply = (event: MessageEvent) => {
        const message = JSON.parse(String(event.data)); if (message.id !== id) return;
        socket!.removeEventListener("message", reply); clearTimeout(timer);
        if (message.error || message.result?.exceptionDetails) reject(Error(JSON.stringify(message))); else resolve(message.result ?? {});
      };
      socket!.addEventListener("message", reply); socket!.send(JSON.stringify({ id, method, params }));
    });
    const evaluate = async (expression: string) => (await command("Runtime.evaluate", { expression, returnByValue: true, awaitPromise: true })).result?.value;
    await command("Page.navigate", { url: pathToFileURL(page).href });
    assert.equal(await evaluate("new Promise(resolve=>{const end=Date.now()+5000;const check=()=>{if(document.querySelector('.native-session-controls'))resolve(true);else if(Date.now()>end)resolve(false);else setTimeout(check,20)};check()})"), true);
    assert.match(String(await evaluate("document.body.textContent")), /Native Codex child.*Child information/s);
    assert.equal(await evaluate("!!document.querySelector('[aria-label=\"Cancel observed run\"]')"), true);
    assert.equal(await evaluate("document.querySelectorAll('textarea,[contenteditable],.composer-queue-strip,.provider-chooser').length"), 0);
    for (const admit of [false, true]) {
      assert.deepEqual(await evaluate(`(() => {
        window.nativePanelAdmit = ${admit};
        for (const command of ["send", "clearQueue", "nextPrompt"])
          window.dispatchEvent(new CustomEvent("codealta:composer", { detail: command }));
        return ["draft", "send", "enqueue", "steer", "compact"].map(kind => {
          const request = { kind, sessionId: "native-child", text: "forbidden native input", result: false };
          window.dispatchEvent(new CustomEvent("codealta:plugin", { detail: request }));
          return { handled: request.handled === true, accepted: request.result, completed: !!request.completion };
        });
      })()`), Array.from({ length: 5 }, () => ({ handled: true, accepted: false, completed: false })));
    }
    assert.equal(await evaluate("window.nativePanelCalls"), 0);
  } finally {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify({ id: 9999, method: "Browser.close" }));
    socket?.close();
    if (browser && browser.exitCode === null && browser.signalCode === null) {
      await new Promise<void>((resolve, reject) => {
        const timer = setTimeout(() => { browser!.kill("SIGKILL"); reject(Error("Owned browser did not exit.")); }, 5000);
        browser!.once("exit", () => { clearTimeout(timer); resolve(); });
        browser!.kill();
      });
    }
    await rm(root, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 });
  }
});
