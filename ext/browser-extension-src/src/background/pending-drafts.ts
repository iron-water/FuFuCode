import type { InspectProResult } from "../shared/protocol";

type Attachment = { dataUrl: string; note?: string; title?: string; url?: string };
interface PendingDraftQueue { attachments: Attachment[]; inspect?: InspectProResult | null }
type Patch = { attachment: Attachment } | { inspect: InspectProResult };
type Store = Pick<chrome.storage.StorageArea, "get" | "set" | "remove">;

// Only used for user-initiated pickers that started without an open panel in that window.
// Serialize read/update/remove so two documents starting together cannot both claim the same image.
export class PendingDrafts {
  private tail = Promise.resolve();
  constructor(private store: Store) {}

  private access(windowId: number, patch?: Patch) {
    const key = `fufucode.pendingDrafts.${windowId}`;
    const task = this.tail.then(async () => {
      const value = (await this.store.get(key))[key] as PendingDraftQueue | undefined;
      const current = value ?? { attachments: [] };
      if (patch) {
        if ("attachment" in patch) current.attachments = [...current.attachments, patch.attachment].slice(-8);
        else current.inspect = patch.inspect;
        await this.store.set({ [key]: current });
      } else if (value) await this.store.remove(key);
      return current;
    });
    this.tail = task.then(() => {}, () => {});
    return task;
  }

  enqueue(windowId: number, patch: Patch) { return this.access(windowId, patch); }
  drain(windowId?: number): Promise<PendingDraftQueue> {
    return windowId === undefined ? Promise.resolve({ attachments: [] }) : this.access(windowId);
  }
}
