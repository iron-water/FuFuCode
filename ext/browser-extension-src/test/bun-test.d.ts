declare module "bun:test" {
  export function describe(name: string, fn: () => void): void;
  export function it(name: string, fn: () => void | Promise<void>): void;
  interface Matchers<Result> {
    toBe(expected: unknown): Result;
    toContain(expected: unknown): Result;
    toBeNull(): Result;
    toEqual(expected: unknown): Result;
    toThrow(expected?: string | RegExp): Result;
  }
  export function expect(value: unknown): Matchers<void> & {
    not: Matchers<void>;
    rejects: Matchers<Promise<void>>;
    resolves: Matchers<Promise<void>>;
  };
}
