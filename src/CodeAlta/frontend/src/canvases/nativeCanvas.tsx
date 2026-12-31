// One plugin canvas in the temporary Chromium context of an Avalonia window. There is no
// NeoAstra desktop connection. The native owner polls this queue and binds every message
// to the instance it opened, regardless of what the module puts on the page.
import { createRoot } from "react-dom/client";
import { PluginHtml } from "../PluginHtml";
import { createCanvasRpc, type CanvasRpcCarrier, type CanvasRpcListener, type CanvasRpcOpened } from "./canvasRpc";
import "normalize.css";
import "@blueprintjs/core/lib/css/blueprint.css";
import "katex/dist/katex.min.css";
import "../style.css";
import "./canvases.css";

type View = {
  pluginKey: string; canvasId: string; instanceId: string; spaceId: string | null;
  projectId: string | null; sessionId: string | null; key: string | null;
  html: string; actions: boolean; script: string; input: string | null; layout: string | null;
};

type Incoming =
  | { kind: "view"; view: View }
  | { kind: "reply"; id: number; status: string; connection: string | null; maximumFrameBytes: number }
  | { kind: "rpc"; connection: string; frames: string[] }
  | { kind: "rpcClosed"; connection: string; reason: string };

type Request = { kind: "open" } | { kind: "close"; connection: string } |
  { kind: "send"; connection: string; frames: readonly string[] };

const output: object[] = [];
const waiting = new Map<number, (answer: CanvasRpcOpened) => void>();
let sequence = 0;
let listener: CanvasRpcListener | null = null;
const ask = (request: Request): Promise<CanvasRpcOpened> => new Promise(resolve => {
  if (output.length >= 128 || waiting.size >= 128) {
    resolve({ status: "unreachable", connection: null, maximumFrameBytes: 0 });
    return;
  }
  const id = ++sequence;
  waiting.set(id, resolve);
  output.push({ ...request, id });
});

const carrier: CanvasRpcCarrier = {
  open: () => ask({ kind: "open" }),
  send: async (_, connection, frames) => (await ask({ kind: "send", connection, frames })).status,
  close: async (_, connection) => { await ask({ kind: "close", connection }); },
  listen: (_, next) => {
    listener = next;
    return () => { if (next === listener) listener = null; };
  },
};
const tab = {
  setTitle(value: string | null) { if (output.length < 128) output.push({ kind: "title", value }); },
  setStatus(value: string | null) { if (output.length < 128) output.push({ kind: "status", value }); },
  setBadge(value: string | null) { if (output.length < 128) output.push({ kind: "badge", value }); },
};

const root = createRoot(document.getElementById("root")!);
let controller: ReturnType<typeof createCanvasRpc> | undefined;
function show(view: View) {
  const { pluginKey, canvasId, instanceId, spaceId, projectId, sessionId, key } = view;
  if (!controller) {
    controller = createCanvasRpc({ carrier, instanceId });
    controller.attach();
    controller.setVisible(true);
  }
  const onAction = (action: string, value: string | null, values: Record<string, string>) => {
    if (output.length < 128) output.push({ kind: "action", action, value, values });
  };
  const input = view.input ? JSON.parse(view.input) : null;
  root.render(<div className="canvas-panel" data-layout={view.layout}>
    <PluginHtml className="canvas-html" html={view.html} pluginKey={pluginKey} pane={{ projectId, sessionId }}
      onAction={view.actions ? onAction : undefined}
      script={{ path: view.script, visible: true, rpc: controller.rpc, tab, context: { canvasId, instanceId, spaceId, key, input } }} />
  </div>);
}

function exchange(messages: Incoming[]): object[] {
  for (const message of messages) {
    switch (message.kind) {
      case "view": show(message.view); break;
      case "reply":
        waiting.get(message.id)?.(message);
        waiting.delete(message.id);
        break;
      case "rpc": listener?.frames(message.connection, message.frames); break;
      case "rpcClosed": listener?.closed(message.connection, message.reason); break;
    }
  }
  return output.splice(0, 32);
}

Object.defineProperty(window, "codeAltaCanvas", { value: exchange });
window.addEventListener("pagehide", () => { root.unmount(); controller?.detach(); }, { once: true });
