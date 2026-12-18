export type HostKind = "host" | "app" | "fui" | "cli" | "native" | "remote";

export interface RelayHostEndpoint {
  id: string;
  hostType: HostKind;
  pid?: number;
  hostId?: string;
  label: string;
  projectPath?: string;
  projectName?: string;
  sessionId?: string | null;
  sessionTitle?: string | null;
  url: string;
  token: string;
  capabilities: string[];
  startedAtUtc?: string;
  isDefaultNative?: boolean;
}

export interface RemoteHostProfile {
  id: string;
  label: string;
  url: string;
  token: string;
  deviceId?: string;
  createdAtUtc: string;
  lastError?: string;
}

export type * from "../../../../src/web/src/protocol";
