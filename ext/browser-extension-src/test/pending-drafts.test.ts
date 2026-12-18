import { expect, it } from "bun:test";
import { PendingDrafts } from "../src/background/pending-drafts";

it("delivers pending screenshots once in their own window, even if two panels start together", async () => {
  const values = new Map<string, unknown>();
  const queue = new PendingDrafts({
    get: async (key: string) => ({ [key]: structuredClone(values.get(key)) }),
    set: async (data: Record<string, unknown>) => { for (const [k, v] of Object.entries(data)) values.set(k, v); },
    remove: async (key: string) => { values.delete(key); }
  } as unknown as chrome.storage.StorageArea);
  const one = { dataUrl: "one" }, two = { dataUrl: "two" }, other = { dataUrl: "other" };
  await Promise.all([queue.enqueue(1, { attachment: one }), queue.enqueue(2, { attachment: other }), queue.enqueue(1, { attachment: two })]);
  expect((await queue.drain()).attachments).toEqual([]);
  expect((await queue.drain(3)).attachments).toEqual([]);
  const [first, second] = await Promise.all([queue.drain(1), queue.drain(1)]);
  expect(first.attachments).toEqual([one, two]);
  expect(second.attachments).toEqual([]);
  expect((await queue.drain(2)).attachments).toEqual([other]);
  expect(values.size).toBe(0);
});
