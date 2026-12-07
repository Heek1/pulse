import { describe, expect, it } from "vitest";
import * as wire from "../src/wire.js";

describe("toJson", () => {
  it("copies values into plain JSON", () => {
    class Message {
      _secret = "hidden";
      constructor(readonly role: string) {}
    }

    const value = {
      text: "hi",
      when: new Date("2026-12-07T10:00:00Z"),
      big: 10n,
      infinite: Number.POSITIVE_INFINITY,
      bytes: new Uint8Array(3),
      set: new Set([1, 2]),
      map: new Map<unknown, unknown>([[1, "one"]]),
      error: new TypeError("bad"),
      message: new Message("user"),
      dropped: undefined,
      fn: () => 1,
      list: [undefined, () => 1],
    };
    expect(wire.toJson(value)).toEqual({
      text: "hi",
      when: "2026-12-07T10:00:00.000Z",
      big: "10",
      infinite: "Infinity",
      bytes: "<3 bytes>",
      set: [1, 2],
      map: { "1": "one" },
      error: { name: "TypeError", message: "bad" },
      message: { role: "user" },
      list: [null, null],
    });
  });

  it("survives cycles, deep nesting and broken strings", () => {
    const cycle: Record<string, unknown> = { name: "a" };
    cycle.self = cycle;
    expect(wire.toJson(cycle)).toEqual({ name: "a", self: "[Circular]" });

    let deep: unknown = "bottom";
    for (let level = 0; level < 30; level++) {
      deep = [deep];
    }

    expect(JSON.stringify(wire.toJson(deep))).toContain("…");
    expect(wire.toJson("half \ud800 pair")).toBe("half � pair");
  });

  it("copies, so later changes do not reach the span", () => {
    const history = [{ role: "user", content: "hi" }];
    const copy = wire.toJson(history);
    history.push({ role: "assistant", content: "hello" });
    expect(copy).toHaveLength(1);
  });
});

describe("content", () => {
  it("replaces values over 32 KiB with a truncation marker and a masked preview", () => {
    const masking = { maskTree: (value: wire.Json) => (typeof value === "string" ? value.replaceAll("secret", "<x>") : value) };
    const big = `secret ${"a".repeat(40_000)}`;
    const marker = wire.content(big, masking, {}) as Record<string, unknown>;
    expect(marker.pulseTruncated).toBe(true);
    expect(marker.originalBytes).toBe(wire.byteLength(JSON.stringify(big)));
    expect(marker.preview).toMatch(/^"<x> a+$/);
    expect((marker.preview as string).length).toBe(1024);
  });

  it("keeps small values whole", () => {
    expect(wire.content({ a: 1 }, null, {})).toEqual({ a: 1 });
  });
});

describe("limits", () => {
  it("keeps at most 64 scalar attributes", () => {
    const many = Object.fromEntries(Array.from({ length: 70 }, (_, index) => [`k${index}`, index]));
    expect(Object.keys(wire.attributes(many) ?? {})).toHaveLength(64);
    expect(wire.attributes({ list: [1, 2] as unknown, nan: Number.NaN, none: undefined })).toEqual({
      list: "1,2",
      nan: "NaN",
      none: null,
    });
    expect(wire.attributes({})).toBeUndefined();
  });

  it("keeps 20 distinct tags of 64 characters", () => {
    const tags = wire.tags(["a", "a", " b ", "", "x".repeat(80), ...Array.from({ length: 30 }, (_, index) => `t${index}`)]);
    expect(tags?.slice(0, 3)).toEqual(["a", "b", "x".repeat(64)]);
    expect(tags).toHaveLength(20);
  });

  it("cleans free text and identifiers", () => {
    expect(wire.text("  a\nb\u0000c ", 256)).toBe("a b c");
    expect(wire.text("   ", 256)).toBeUndefined();
    expect(wire.token(" gpt 5 ", 128)).toBe("gpt-5");
    expect(wire.tokenCount(-1)).toBeUndefined();
    expect(wire.tokenCount(1.5)).toBeUndefined();
    expect(wire.tokenCount(20_000_000)).toBe(10_000_000);
  });

  it("never cuts a surrogate pair in half", () => {
    expect(wire.cut("ab😀", 3)).toBe("ab");
  });
});
