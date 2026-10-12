import { createElement } from "react";
import { createRoot } from "react-dom/client";
import { OwnedSessionPanel } from "./OwnedSessionPanel";
import { createOwnedSubmissions, createMutationCapability } from "./sessionOperations";
import { createSteeringSubmissions } from "./sessionSteering";
import { createCompactionSubmissions } from "./sessionCompaction";
import { createAbortRunSubmissions } from "./sessionAbortRun";
import { createQueueSubmissions } from "./sessionQueue";
import { createRuntimeStateReader } from "./runtimeState";
import { createDraftIndicators } from "./promptDraft";
import { createNextSendSelectionStore } from "./nextSendSelection";

const never = () => { window.nativePanelCalls++; throw new Error("A passive native panel must not call the host."); };

declare global { interface Window { nativePanelCalls: number; nativePanelAdmit: boolean; } }
window.nativePanelCalls = 0;
window.nativePanelAdmit = true;
createRoot(document.getElementById("app")!).render(createElement(OwnedSessionPanel, {
  nativeChild: true, canAdmit: () => window.nativePanelAdmit, sessionId: "native-child", epoch: "epoch", observing: false,
  submissions: createOwnedSubmissions(never, never), capability: createMutationCapability("epoch"),
  steering: createSteeringSubmissions(never), compaction: createCompactionSubmissions(never),
  abortRuns: createAbortRunSubmissions(never), queue: createQueueSubmissions(never, never),
  runtimeReader: createRuntimeStateReader(never), permissionReviewer: null,
  draftIndicators: createDraftIndicators(), selections: createNextSendSelectionStore(() => null, never),
  infoControl: createElement("button", {}, "Child information"),
}));
