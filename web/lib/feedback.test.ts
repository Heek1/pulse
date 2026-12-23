import { describe, expect, it } from "vitest";
import {
  compareRatings,
  FEEDBACK_FILTERS,
  feedbackFilter,
  helpfulShare,
  ratedDays,
  ratingLabel,
  ratingsText,
  ratingsWindow,
} from "./feedback";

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

describe("ratings over a window", () => {
  const now = Date.parse("2026-12-22T15:30:00Z");

  it("covers whole UTC days, today included", () => {
    expect(ratingsWindow(7, now)).toEqual({ from: "2026-12-16T00:00:00.000Z", to: "2026-12-22T15:30:00.000Z", interval: "1d" });
  });

  it("puts the share and the number of ratings in a sentence", () => {
    expect(ratingsText({ up: 900, down: 300, comments: 140 }, 7)).toBe(
      "People rated 1,200 answers of the last 7 days and found 75% helpful. 140 ratings came with a comment.",
    );
    expect(ratingsText({ up: 1, down: 0, comments: 1 }, 30)).toBe(
      "People rated 1 answer of the last 30 days and found 100% helpful. 1 rating came with a comment.",
    );
    expect(ratingsText({ up: 3, down: 1, comments: 0 }, 14)).toBe("People rated 4 answers of the last 14 days and found 75% helpful.");
  });

  it("gives every day a share, and none to a day without ratings", () => {
    const days = ratedDays({
      ...ratingsWindow(3, now),
      up: 4,
      down: 1,
      comments: 0,
      series: [
        { at: "2026-12-20T00:00:00Z", up: 3, down: 1 },
        { at: "2026-12-22T00:00:00Z", up: 1, down: 0 },
      ],
    });
    expect(days).toEqual({
      times: [20, 21, 22].map((day) => Date.UTC(2026, 11, day)),
      shares: [0.75, null, 1],
      counts: [4, 0, 1],
    });
  });
});
