import { describe, expect, it } from "vitest";
import { cacheSavingText, cacheTokensText, cacheUse } from "./promptCache";

describe("prompt cache use", () => {
  it("is null when the call read nothing from the cache and wrote nothing to it", () => {
    expect(cacheUse({ cacheReadTokens: null, cacheWriteTokens: null, cacheSavedUsd: null })).toBeNull();
    expect(cacheUse({ cacheReadTokens: 0, cacheWriteTokens: 0, cacheSavedUsd: 0 })).toBeNull();
    expect(cacheUse({})).toBeNull();
  });

  it("names what was read and written", () => {
    expect(cacheTokensText(cacheUse({ cacheReadTokens: 1_400, cacheWriteTokens: 0 })!)).toBe("1,400 read");
    expect(cacheTokensText(cacheUse({ cacheReadTokens: 0, cacheWriteTokens: 300 })!)).toBe("300 written");
    expect(cacheTokensText(cacheUse({ cacheReadTokens: 1_200, cacheWriteTokens: 300 })!)).toBe("1,200 read, 300 written");
  });

  it("says what the cache saved, or what writing to it cost", () => {
    expect(cacheSavingText(cacheUse({ cacheReadTokens: 1_400, cacheSavedUsd: 0.00266 })!)).toBe("saved $0.0027");
    expect(cacheSavingText(cacheUse({ cacheWriteTokens: 1_400, cacheSavedUsd: -0.0007 })!)).toBe("cost $0.0007 more");
    expect(cacheSavingText(cacheUse({ cacheReadTokens: 10, cacheSavedUsd: 0 })!)).toBeNull();
  });
});
