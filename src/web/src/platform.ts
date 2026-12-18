import type { ComponentType } from "preact";
import type { RelayMessage } from "./session-events";
import type {
  DiagnosticConsoleError, DiagnosticNetworkFailure, InspectProResult,
  PendingConfirmationRequest, RecordedStep, ShortcutWorkflow, TabBrief
} from "./protocol";

// Transport credentials and the agent command dispatcher stay in the extension worker.
export interface WebHost {
  id: string;
  hostType: "host" | "app" | "fui" | "cli" | "native" | "remote";
  label: string;
  url: string;
  sessionId?: string | null;
  sessionTitle?: string | null;
}

type Recording = { recording: boolean; steps: RecordedStep[] };
type Image = { data: string; mimeType: string; caption?: string };
type Attachment = { dataUrl: string; note?: string };
type Draft = { title: string; url: string; kind?: string; content: string; images?: Image[] };

export type WebEvent =
  | ({ t: "relay:frame" } & RelayMessage)
  | { t: "session:deleted"; sessionId: string; hostId: string }
  | { t: "native:state"; connected: boolean; error?: string | null }
  | { t: "tab:activeChanged"; tabs: TabBrief[] }
  | { t: "teach:state"; state: Recording }
  | { t: "reverse:confirmRequested"; request: PendingConfirmationRequest }
  | { t: "reverse:confirmClosed"; confirmId: string }
  | ({ t: "draft:attachment"; hostId: string | null; sessionId: string | null } & Attachment)
  | { t: "draft:inspect"; hostId: string | null; sessionId: string | null; inspect: InspectProResult }
  | { t: "draft:collect"; payload: Draft };

export interface PanelInit {
  hosts: WebHost[]; selectedHostId: string | null; activeSessionId: string | null;
  nativeConnected: boolean; nativeError: string | null; tabs: TabBrief[];
  teachState: Recording; shortcuts: ShortcutWorkflow[]; customSensitiveDomains: string[];
  pendingDrafts: { attachments: Attachment[]; inspect?: InspectProResult | null };
}

export interface WebApi {
  selectHost(id: string): Promise<WebHost | null>;
  workspaceTree(): Promise<unknown>;
  getModels(id: string): Promise<unknown>;
  createSession(project: string, name?: string): Promise<unknown>;
  openSession(id: string): Promise<unknown>;
  getSnapshot(id: string): Promise<unknown>;
  getEntries(id: string, before: string, limit: number): Promise<unknown>;
  forkSession(id: string): Promise<unknown>;
  patchSession(id: string, name: string): Promise<unknown>;
  deleteSession(id: string): Promise<unknown>;
  sendPrompt(id: string, text: string, images: Image[], steer: boolean, followUp: boolean): Promise<unknown>;
  stopSession(id: string): Promise<unknown>;
  dequeueLast(id: string): Promise<unknown>;
  setModel(id: string, provider: string, model: string): Promise<unknown>;
  setThinking(id: string, level: string): Promise<unknown>;
  setMode(id: string, mode: string): Promise<unknown>;
  compactSession(id: string): Promise<unknown>;
  uiResponse(id: string, requestId: string, decision?: string, value?: string, cancelled?: boolean): Promise<unknown>;
  gitChanges(project: string): Promise<unknown>;
  gitDiff(project: string, file: string): Promise<unknown>;

  // Explicit user interactions with the browser shell.
  openFullTab(): Promise<unknown>;
  listTabs(): Promise<TabBrief[]>;
  takeOverTab(tabId: number, sessionId: string, label: string): Promise<TabBrief[]>;
  inspectPro(tabId?: number): Promise<InspectProResult | { cancelled: true }>;
  captureRegion(tabId?: number): Promise<{ cancelled?: boolean; dataUrl?: string; note?: string }>;
  collectMarkdown(tabId?: number, scope?: "selection"): Promise<{ title: string; url: string; content: string }>;
  panelCollect(draft: Draft): Promise<{ ok: boolean; message?: string }>;
  toggleErrorCapture(tabId?: number): Promise<{ attached: boolean }>;
  getDiagnostics(tabId?: number): Promise<{ consoleErrors: DiagnosticConsoleError[]; networkFailures: DiagnosticNetworkFailure[] }>;
  exportGif(id: string): Promise<{ dataUrl: string; frameCount: number }>;
  decideConfirm(id: string, approved: boolean): Promise<boolean>;
  saveShortcut(shortcut: Partial<ShortcutWorkflow>): Promise<ShortcutWorkflow[]>;
}

export interface WebPlatform {
  rpc: WebApi;
  initPanel(): Promise<PanelInit>;
  subscribe(listener: (event: WebEvent) => void): () => void;
  SettingsModal: ComponentType<{
    open: boolean; hosts: WebHost[]; nativeConnected: boolean; nativeError: string | null;
    sensitiveDomains: string[]; onReload: () => Promise<void>; onClose: () => void;
  }>;
  TeachModal: ComponentType<Recording & {
    open: boolean; activeUrl: string; onSave: (shortcut: Partial<ShortcutWorkflow>) => Promise<void>; onClose: () => void;
  }>;
}
