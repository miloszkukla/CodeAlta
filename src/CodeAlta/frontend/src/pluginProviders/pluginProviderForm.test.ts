import assert from "node:assert/strict";
import test from "node:test";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { GlobalConfigPluginProviderType, GlobalConfigProvider } from "#neoastra";
import { locales, translate } from "../localization";
import { ShellLanguageContext } from "../shellLanguage";
import { PluginProviderFields } from "./PluginProviderFields";
import { providerForm, providerFormAfterUpdate, providerFormDirty, providerProblem, isSignedOut } from "../providerForm";
import { providerBrand } from "../brands";
import { downloadSize, nativeCodexMode, pluginFieldValues, pluginFieldsProblem, pluginSettingsOf, pluginSettingValues, pluginType, samePluginFieldValues } from "./pluginProviderForm";
import { terminalCommandLine } from "./terminalCommand";

const acp: GlobalConfigPluginProviderType = {
  type: "acp", name: "ACP agent", tag: "ACP", permissionModes: ["default", "acceptEdits", "bypassPermissions"], hasCatalog: true, catalogTitle: "ACP registry", hasAccount: true, modelsOrder: "name_version",
  settings: [
    { key: "command", label: "Command", kind: "path", description: null, placeholder: "npx", advanced: false, readOnly: false },
    { key: "arguments", label: "Arguments", kind: "list", description: null, placeholder: null, advanced: false, readOnly: false },
    { key: "env", label: "Environment", kind: "map", description: null, placeholder: null, advanced: true, readOnly: false },
    { key: "agent_version", label: "Version", kind: "text", description: null, placeholder: null, advanced: true, readOnly: true },
  ],
};

const copilot: GlobalConfigProvider = {
  key: "github-copilot-cli", type: "acp", enabled: true, displayName: "Copilot", effectiveName: "Copilot", model: null, reasoningEffort: null, apiUrl: null,
  effectiveApiUrl: null, apiKeyEnv: null, hasApiKey: false, defaults: { displayName: null, model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null },
  icon: null, color: null, anthropicApiKey: null, permissionMode: null, configDir: null, command: null, environment: null, modelsOrder: null,
  plugin: {
    tag: "ACP", iconData: "data:image/svg+xml;base64,PHN2Zy8+",
    values: [
      { key: "command", text: "npx" },
      { key: "arguments", list: ["--yes", "@github/copilot@1.0.103", "--acp"] },
      { key: "env", map: [{ name: "DEBUG", value: "1" }] },
      { key: "agent_version", text: "1.0.103" },
    ],
  },
};

test("the settings of a provider of a plugin are edited as lines", () => {
  const values = pluginFieldValues(copilot);
  assert.deepEqual(values, { command: "npx", arguments: "--yes\n@github/copilot@1.0.103\n--acp", env: "DEBUG=1", agent_version: "1.0.103" });
  assert.deepEqual(providerForm(copilot, null, ["acp"]).plugin, values);
  assert.equal(pluginType([acp], "acp"), acp);
  assert.equal(pluginType([acp], "openai-chat"), null);
});

test("the settings are sent back by kind, without the read-only ones and the blank lines", () => {
  const sent = pluginSettingValues(acp, { command: "  copilot ", arguments: "--acp\n\n  ", env: "A=1\nB = two=2\n\n", agent_version: "9" });
  assert.deepEqual(sent, [
    { key: "command", text: "copilot" },
    { key: "arguments", list: ["--acp"] },
    { key: "env", map: [{ name: "A", value: "1" }, { name: "B", value: " two=2" }] },
  ]);
  assert.deepEqual(pluginSettingValues(acp, {})[0], { key: "command", text: null });
  assert.equal(pluginFieldsProblem(acp, { env: "=1" }), "A line of the environment has no name before =.");
  assert.equal(pluginFieldsProblem(acp, { env: "A=1" }), null);
});

test("a form of a provider of a plugin is dirty only when a value changed", () => {
  const form = providerForm(copilot, null, ["acp"]);
  assert.equal(providerFormDirty({ ...form, plugin: { ...form.plugin } }, form), false);
  assert.equal(providerFormDirty({ ...form, plugin: { ...form.plugin, command: "copilot" } }, form), true);
  assert.equal(samePluginFieldValues({ a: "" }, {}), true);
});

test("a provider update preserves edits but takes the newly installed command and version", () => {
  const before = providerForm(copilot, null, ["acp"]);
  const edited = { ...before, displayName: "My provider", plugin: { ...before.plugin, env: "DEBUG=0", data_directory: "" } };
  const updated = { ...before, plugin: { ...before.plugin, arguments: "--yes\n@github/copilot@1.0.104\n--acp", agent_version: "1.0.104", data_directory: "/cache/new" } };
  assert.deepEqual(providerFormAfterUpdate(before, edited, updated),
    { ...updated, displayName: "My provider", plugin: { ...updated.plugin, env: "DEBUG=0" } });
});

test("an agent that is not signed in or not installed is said so", () => {
  assert.equal(isSignedOut("acp-signed-out"), true);
  assert.match(providerProblem("acp-signed-out")!, /not signed in/);
  assert.match(providerProblem("acp-not-installed")!, /was not found/);
  assert.match(providerProblem("acp-unavailable")!, /did not start/);
});

test("a Codex CLI provider that is not signed in or has no Codex is said so", () => {
  assert.equal(isSignedOut("codex-cli-signed-out"), true);
  assert.match(providerProblem("codex-cli-signed-out")!, /not signed in/);
  assert.match(providerProblem("codex-cli-not-found")!, /could not find or download Codex/);
  assert.match(providerProblem("codex-cli-unavailable")!, /did not start/);
  assert.deepEqual(providerBrand({ key: "codex-work", type: "codex-cli", name: "Codex CLI" }), { icon: "codex" });
});

test("native Codex exposes discovery filters in Advanced and saves them separately from model visibility", () => {
  const field = { description: null, placeholder: null, advanced: true, readOnly: false };
  const codex = { ...acp, type: "codex-cli", settings: [
    { ...field, key: "native_mode", kind: "boolean", label: "Native Codex mode" },
    { ...field, key: "codex_home", kind: "path", label: "Codex home" },
    { ...field, key: "single_model_id", kind: "text", label: "Single selectable model" },
    { ...field, key: "models_include_regex", kind: "text", label: "Model filter (regular expression)" },
  ] };
  const native = { native_mode: "true", codex_home: "~/work", single_model_id: " gpt-example ", models_include_regex: "^gpt-" };
  const managed = { ...native, native_mode: "false" };
  assert.equal(nativeCodexMode("codex-cli", native), true);
  assert.equal(nativeCodexMode("codex-cli", managed), false);
  assert.equal(nativeCodexMode("acp", native), false);
  assert.deepEqual(pluginSettingsOf(codex, "advanced", native).map(s => s.key), ["native_mode", "codex_home", "single_model_id", "models_include_regex"]);
  assert.deepEqual(pluginSettingsOf(codex, "advanced", managed).map(s => s.key), ["native_mode", "codex_home"]);
  for (const locale of locales) {
    const markup = renderToStaticMarkup(createElement(ShellLanguageContext.Provider, { value: { locale, choice: locale, setLanguage: () => {} } },
      createElement(PluginProviderFields, { epoch: "epoch", type: codex, part: "advanced", values: native, disabled: false, onChange: () => {} })));
    assert.ok(markup.includes(translate(locale, "Single selectable model")));
    assert.ok(markup.includes(translate(locale, "Model filter (regular expression)")));
    assert.ok(markup.includes('placeholder="~/.codex"') && markup.includes('value="~/work"'));
  }
  assert.deepEqual(pluginSettingValues(codex, native), [
    { key: "native_mode", flag: true }, { key: "codex_home", text: "~/work" },
    { key: "single_model_id", text: "gpt-example" }, { key: "models_include_regex", text: "^gpt-" },
  ]);
  // An ordinary managed save leaves file-only values alone. Switching away from native clears its model override.
  assert.deepEqual(pluginSettingValues(codex, managed, managed), [{ key: "native_mode", flag: false }, { key: "codex_home", text: "~/work" }]);
  assert.deepEqual(pluginSettingValues(codex, managed, native).slice(2), [
    { key: "single_model_id", text: null }, { key: "models_include_regex", text: null },
  ]);
});

test("an agent of no known brand is shown with the icon of its plugin, a known one with its logo", () => {
  assert.deepEqual(providerBrand({ key: "cursor", type: "acp", name: "Cursor", iconData: copilot.plugin!.iconData }), { icon: null, image: copilot.plugin!.iconData! });
  assert.deepEqual(providerBrand({ key: "github-copilot-cli", type: "acp", name: "Copilot", iconData: copilot.plugin!.iconData }), { icon: "githubcopilot" });
  // A picture that is not the SVG the host rebuilt is not drawn.
  assert.deepEqual(providerBrand({ key: "cursor", type: "acp", iconData: "javascript:alert(1)" }), { icon: null });
});

test("a Copilot SDK probe explains whether to sign in, check the download, or check the command", () => {
  assert.equal(isSignedOut("copilot-sdk-signed-out"), true);
  assert.match(providerProblem("copilot-sdk-signed-out")!, /not signed in/);
  assert.match(providerProblem("copilot-sdk-not-found")!, /could not find or download Copilot/);
  assert.match(providerProblem("copilot-sdk-unavailable")!, /Check its command/);
});

test("the sign-in command is written for the shell of the system", () => {
  assert.equal(terminalCommandLine(["C:\\Program Files\\copilot.exe", "login"], [], true), "& 'C:\\Program Files\\copilot.exe' login");
  assert.equal(terminalCommandLine(["npx", "--yes", "@scope/agent@1.0", "--login"], [{ name: "A", value: "x y" }], true), "$env:A='x y'; npx --yes @scope/agent@1.0 --login");
  assert.equal(terminalCommandLine(["/usr/bin/agent", "log in"], [{ name: "A", value: "1" }], false), "A=1 /usr/bin/agent 'log in'");
  assert.equal(terminalCommandLine(["agent", "--login"], [{ name: "BAD;NAME", value: "1" }, { name: "NEWLINE", value: "a\nb" }, { name: "GOOD_1", value: "ok" }], true), "$env:GOOD_1='ok'; agent --login");
  assert.equal(terminalCommandLine(["copilot", "login"], [{ name: "COPILOT_HOME", value: "C:\\Users\\me\\.alta\\plugin-data\\acp\\copilot-2" }], true), "$env:COPILOT_HOME='C:\\Users\\me\\.alta\\plugin-data\\acp\\copilot-2'; copilot login");
  assert.equal(terminalCommandLine(["copilot", "login"], [{ name: "COPILOT_HOME", value: "C:\\Users\\O\u2019Connor\\copilot" }], true), "$env:COPILOT_HOME='C:\\Users\\O\u2019\u2019Connor\\copilot'; copilot login");
  assert.equal(terminalCommandLine([], [], false), "");
});

test("a download is counted in KB or MB", () => {
  assert.equal(downloadSize(0), "0 KB");
  assert.equal(downloadSize(2048), "2 KB");
  assert.equal(downloadSize(5 * 1024 * 1024), "5.0 MB");
});
