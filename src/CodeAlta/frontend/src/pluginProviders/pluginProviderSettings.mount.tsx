// Disposable page: the settings of a provider an ACP plugin runs, signed out when the page opens and ready once tested.
// Driven by pluginProviderSettings.browser.test.ts through `pluginSettingsFixture`.
import { StrictMode } from "react";
import { createRoot } from "react-dom/client";
import type { GlobalConfigProvider, GlobalConfigSavePluginProviderRequest, SandboxProfileItem } from "#neoastra";
import { ProviderSettings } from "../ProviderSettings";

const provider: GlobalConfigProvider = { key: "copilot", type: "acp", enabled: true, displayName: null, effectiveName: "Copilot", model: null,
  reasoningEffort: null, apiUrl: null, effectiveApiUrl: null, apiKeyEnv: null, hasApiKey: false,
  defaults: { displayName: "Copilot", model: null, reasoningEffort: null, apiUrl: null, apiKeyEnv: null }, icon: null, color: null, anthropicApiKey: null,
  permissionMode: null, configDir: null, command: null, environment: null, modelsOrder: null, plugin: { iconData: null, tag: null, values: [] } };
// Its plugin only declares settings (an API key): nothing to sign in to, and no command to describe.
const keyOnly: GlobalConfigProvider = { ...provider, key: "keyonly", type: "keyonly", effectiveName: "Key only", defaults: { ...provider.defaults, displayName: "Key only" } };
const codex: GlobalConfigProvider = { ...provider, key: "personal", type: "codex-cli", effectiveName: "Codex CLI", defaults: { ...provider.defaults, displayName: "Codex CLI" } };
const field = { description: null, placeholder: null, advanced: true, readOnly: false };
const state = { revision: 0, mode: null as string | null, sandbox: "workspace", modelSandbox: null as string | null, probes: 0, details: 0, updated: false, duplicated: [] as string[], saved: [] as GlobalConfigSavePluginProviderRequest[] };
const result = { status: "ok", message: null, revision: "revision", line: null, column: null, providersApplied: 1, key: null };
const config = {
  providers: async () => ({ status: "ok", revision: `revision-${state.revision}`, defaultProvider: "copilot", startingProvider: "copilot", providers: [provider, keyOnly, codex],
    providerTypes: ["acp", "keyonly", "codex-cli"], reasoningEfforts: [], permissionModes: [], typeDefaults: [], builtIn: [], unsupported: [],
    pluginTypes: [{ type: "acp", name: "ACP agent", tag: null, catalogTitle: null, hasAccount: true, hasCatalog: false, modelsOrder: "provider", permissionModes: [], settings: [] },
      { type: "codex-cli", name: "Codex CLI", tag: "Codex", catalogTitle: null, hasAccount: true, hasCatalog: false, modelsOrder: "provider", permissionModes: ["default", "acceptEdits"], settings: [
        { ...field, key: "native_mode", kind: "boolean", label: "Native Codex mode" },
        { ...field, key: "codex_home", kind: "path", label: "Codex home", placeholder: "~/.alta/plugin-data/codex-cli/personal" },
        { ...field, key: "single_model_id", kind: "text", label: "Single selectable model" },
        { ...field, key: "models_include_regex", kind: "text", label: "Model filter (regular expression)" },
      ] },
      { type: "keyonly", name: "Key only", tag: null, catalogTitle: null, hasAccount: false, hasCatalog: false, modelsOrder: "provider", permissionModes: [], settings: [] }] }),
  saveProvider: async () => result, deleteProvider: async () => result, addBuiltInProvider: async () => result,
  duplicateProvider: async (request: { key: string | null }) => { state.duplicated.push(request.key ?? ""); return { ...result, key: "copilot-2" }; },
};
const plugins = {
  pluginProviderDetails: async (request: { key: string }) => {
    state.details++;
    if (request.key === "keyonly") return { status: "ok", summary: null, detail: null, update: null, signInMethods: [] };
    return { status: "ok", summary: state.updated ? "copilot-1.0.2 --acp" : "copilot --acp", detail: null, update: state.updated ? null : "1.0.2", signInMethods: [] };
  },
  savePluginProvider: async (request: GlobalConfigSavePluginProviderRequest) => { state.saved.push(request); return result; }, pluginCatalog: async () => { throw new Error("Not in this page."); },
  installPluginProvider: async () => { throw new Error("Not in this page."); },
  updatePluginProvider: async () => (async function* () {
    state.updated = true;
    yield { state: "done", message: null, received: null, total: null, key: "copilot", status: "ok" };
  })(),
  pluginProviderSignIn: async () => { throw new Error("Not in this page."); },
} as unknown as NonNullable<Parameters<typeof ProviderSettings>[0]["plugins"]>;
Object.assign(window, { pluginSettingsFixture: state });

createRoot(document.getElementById("root")!).render(<StrictMode><ProviderSettings epoch="epoch" config={config} plugins={plugins}
  readModels={async () => ({ status: "ok", models: [{ id: "gpt-example", name: "Example" }] }) as never}
  codeMode={{
    codeModeProvider: async () => ({ status: "ok", provider: state.mode, allSessions: "on", models: [] }),
    saveCodeModeScope: async request => {
      state.mode = request.mode;
      state.revision++;
      return { status: "ok", message: null };
    },
  }}
  sandbox={{
    read: async () => ({ status: "ok", allSessions: null, profiles: [{ name: "workspace" }, { name: "strict" }] as SandboxProfileItem[],
      scopes: [{ kind: "provider", id: "personal", name: "Codex CLI", modelId: null, profile: state.sandbox },
        ...state.modelSandbox ? [{ kind: "model", id: "personal", name: "Codex CLI", modelId: "gpt-example", profile: state.modelSandbox }] : []],
      availability: { available: true, backend: "Test", reason: null, setup: null, networks: [] } }),
    setScope: async request => {
      if (request.kind === "model") state.modelSandbox = request.sandbox;
      else state.sandbox = request.sandbox ?? "";
      state.revision++;
      return { status: "ok", message: null };
    },
  }}
  // Signed out when the page opens: the form says so above its fields.
  readRuntime={async () => ({ status: "ok", epoch: "epoch", truncated: false,
    providers: [{ id: "copilot", availability: state.probes > 0 ? "Ready" : "Failed", reason: state.probes > 0 ? null : "acp-signed-out", capabilities: null }] }) as never}
  probe={async request => { state.probes++; return { status: "ok", epoch: "epoch", providerId: request.providerId, availability: "Ready", reason: null }; }}
  filesApi={{ list: async () => ({ status: "ok", platform: "windows", locations: [] }), open: async () => ({ status: "ok" }), reveal: async () => ({ status: "ok" }) }}
  onOpenModels={() => {}} onOpenConfiguration={() => {}} /></StrictMode>);
