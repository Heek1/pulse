import { describe, expect, it } from "vitest";
import { compareRatings, FEEDBACK_FILTERS, feedbackFilter, helpfulShare, ratingLabel } from "./feedback";

describe("ratings", () => {
  it("say in words what a thumb means", () => {
    expect(ratingLabel("up")).toBe("Helpful");
    expect(ratingLabel("down")).toBe("Not helpful");
    expect(helpfulShare({ up: 21, down: 4 })).toBe("84%");
    expect(helpfulShare({ up: 3, down: 0 })).toBe("100%");
    // Never rounded up to "all of them".
    expect(helpfulShare({ up: 9_999, down: 1 })).toBe("99.9%");
  });

  it("reads the filters the API takes, and nothing else", () => {
    expect(FEEDBACK_FILTERS.map((filter) => filter.value)).toEqual(["up", "down", "any", "comment"]);
    expect(feedbackFilter("down")).toBe("down");
    for (const other of ["", "DOWN", "none", null, undefined]) {
      expect(feedbackFilter(other)).toBeUndefined();
    }
  });

  it("calls two shares different only when chance would hardly explain it", () => {
    // 80% against 90% of 20 each is two clicks apart.
    expect(compareRatings({ up: 16, down: 4 }, { up: 18, down: 2 })).toBe("same");
    // The same shares of 400 each are not.
    expect(compareRatings({ up: 320, down: 80 }, { up: 360, down: 40 })).toBe("less");
    expect(compareRatings({ up: 360, down: 40 }, { up: 320, down: 80 })).toBe("more");
    expect(compareRatings({ up: 20, down: 0 }, { up: 30, down: 0 })).toBe("same");
    expect(compareRatings({ up: 0, down: 0 }, { up: 30, down: 5 })).toBe("same");
  });
});
