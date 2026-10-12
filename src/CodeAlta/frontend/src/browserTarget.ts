import { existsSync } from "node:fs";
import type { ChildProcess } from "node:child_process";
import { readFile } from "node:fs/promises";
import { join } from "node:path";

/** The browser the `*.browser.test.ts` files drive: Edge first, then Chrome/Chromium, or undefined when none is installed. */
export const browserExecutable: string | undefined =
  ["C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe", "C:/Program Files/Microsoft/Edge/Application/msedge.exe",
    "/usr/bin/microsoft-edge", "/usr/bin/microsoft-edge-stable", "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
    "C:/Program Files/Google/Chrome/Application/chrome.exe", "C:/Program Files (x86)/Google/Chrome/Application/chrome.exe",
    "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable",
    "/usr/bin/chromium", "/usr/bin/chromium-browser", "/opt/google/chrome/chrome"].find(existsSync);

/**
 * What every one of those files starts the browser with, before its own options, its `--user-data-dir` and its
 * `--remote-debugging-port`.
 *
 * `--guest` is there for more than tidiness. A profile that has never signed in makes Edge ask the operating
 * system for an identity when it starts, and on Windows that is an interactive logon for the account the tests
 * run as. Where that account is a local one it has no password Edge can present, so the attempt fails and
 * counts as a wrong password (event 4625, `msedge.exe` as the caller). Each of these files starts a browser of
 * its own and the runner starts them together, so one `npm test` spent a dozen failed logons in seconds, which
 * is enough to trip a ten-attempt account lockout policy and lock the user out of their own machine. Guest mode
 * carries no profile identity, so nothing is asked of the operating system.
 */
export const browserBaseArgs: readonly string[] = Object.freeze([
  "--headless=new",
  "--disable-gpu",
  "--no-first-run",
  "--disable-background-networking",
  "--disable-extensions",
  ...(browserExecutable?.endsWith("msedge.exe") ? ["--edge-skip-compat-layer-relaunch"] : []),
  "--guest",
]);

/** Waits through missing/partial port files, with a real deadline and bounded launch diagnostics. */
export async function waitForBrowserPort(profile: string, browser: ChildProcess, timeoutMs = 5000): Promise<string> {
  let stderr = "", probe = "not read", launchError: Error | undefined;
  let exitCode = browser.exitCode, signal = browser.signalCode;
  const capture = (chunk: Buffer | string) => { stderr = (stderr + chunk.toString()).slice(-4096); };
  const failed = (error: Error) => { launchError = error; };
  const exited = (code: number | null, endedBy: NodeJS.Signals | null) => { exitCode = code; signal = endedBy; };
  browser.on("error", failed);
  browser.on("exit", exited);
  browser.stderr?.on("data", capture);
  const failure = (reason: string) => new Error(`Browser startup ${reason}; pid=${browser.pid ?? "none"}; exit=${exitCode ?? "none"}; signal=${signal ?? "none"}; profile=${profile}; ${probe}\n${stderr}`, { cause: launchError });
  try {
    const deadline = performance.now() + timeoutMs;
    while (performance.now() < deadline) {
      if (launchError) throw failure(`failed: ${launchError.message}`);
      // Edge's launcher may exit successfully while the browser it started is still coming up.
      if (exitCode !== null && exitCode !== 0 || signal !== null) throw failure("exited before readiness");
      try {
        const lines = (await readFile(join(profile, "DevToolsActivePort"), "utf8")).split(/\r?\n/);
        const port = lines[0];
        if (/^\d+$/.test(port) && Number(port) > 0 && Number(port) <= 65535 && lines[1]?.startsWith("/devtools/browser/")) return port;
        probe = "DevToolsActivePort is empty or incomplete";
      } catch (error) { probe = `DevToolsActivePort read: ${(error as NodeJS.ErrnoException).code ?? "failed"}`; }
      // Delay on empty/partial files too: an attempt counter otherwise expires in milliseconds.
      await new Promise(resolve => setTimeout(resolve, Math.min(50, Math.max(0, deadline - performance.now()))));
    }
    throw failure(`timed out after ${timeoutMs} ms`);
  } finally {
    browser.off("error", failed);
    browser.off("exit", exited);
    browser.stderr?.off("data", capture);
    browser.stderr?.resume(); // Keep the pipe drained after readiness without retaining its contents.
  }
}
