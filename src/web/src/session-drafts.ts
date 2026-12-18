import type { DraftImage } from "./Composer";
import type { InspectProResult, TabAttachMode } from "./protocol";

interface Draft {
  text: string;
  attachments: DraftImage[];
  inspect: InspectProResult | null;
  tabMode: TabAttachMode;
  pinnedTabId: number | null;
  multiTabIds: number[];
}

export const emptyDraft: Draft = {
  text: "", attachments: [], inspect: null, tabMode: "follow", pinnedTabId: null, multiTabIds: []
};

const key = (host: string | null, session?: string) => JSON.stringify([host, session]);

// Drafts live only as long as the document. No page text or screenshots are persisted to disk.
export class SessionDrafts {
  private saved = new Map<string, Draft>();
  private active = key(null);
  constructor(private publish: (draft: Draft) => void) {}

  select(host: string | null, session?: string) {
    const target = key(host, session);
    if (this.active === target) return;
    this.active = target;
    let draft = this.saved.get(target) ?? emptyDraft;
    // A picker can finish before the first session opens. Bind it once on this host only.
    const pending = session && this.saved.get(key(host));
    if (pending) {
      this.saved.delete(key(host));
      draft = draft === emptyDraft ? pending : {
        ...draft, text: [draft.text, pending.text].filter(Boolean).join("\n"),
        attachments: [...draft.attachments, ...pending.attachments], inspect: pending.inspect ?? draft.inspect
      };
      this.saved.set(target, draft);
    }
    this.publish(draft);
  }

  matches(host: string | null, session?: string) {
    return this.active === key(host, session);
  }

  forget(host: string | null, session: string) {
    this.saved.delete(key(host, session));
  }

  private field<K extends keyof Draft>(name: K) {
    return (value: Draft[K] | ((old: Draft[K]) => Draft[K])) => {
      const draft = this.saved.get(this.active) ?? emptyDraft;
      const next = { ...draft, [name]: typeof value === "function" ? value(draft[name]) : value };
      this.saved.set(this.active, next);
      this.publish(next);
    };
  }

  readonly setDraft = this.field("text");
  readonly setAttachments = this.field("attachments");
  readonly setInspectResult = this.field("inspect");
  readonly setTabMode = this.field("tabMode");
  readonly setPinnedTabId = this.field("pinnedTabId");
  readonly setMultiTabIds = this.field("multiTabIds");
}
