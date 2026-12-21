import { readFileSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";

const css = readFileSync(path.join(import.meta.dirname, "../app/globals.css"), "utf8");

/** A colour token of globals.css, as red, green and blue from 0 to 1. */
function token(name: string): number[] {
  const hex = new RegExp(`^\\s*${name}: #([0-9a-f]{6});`, "m").exec(css)?.[1];
  if (hex === undefined) {
    throw new Error(`${name} is not a six-digit hex colour in globals.css.`);
  }

  return [0, 2, 4].map((at) => Number.parseInt(hex.slice(at, at + 2), 16) / 255);
}

/** Relative luminance, as WCAG 2 defines it. */
function luminance(name: string): number {
  const [red = 0, green = 0, blue = 0] = token(name).map((value) => (value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4));
  return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
}

function contrast(a: string, b: string): number {
  const [light = 0, dark = 0] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (light + 0.05) / (dark + 0.05);
}

describe("text colours", () => {
  // WCAG 2.2 AA for text of any size. Rows turn --surface-hover when they are selected or pointed at.
  const grounds = ["--ground", "--surface", "--surface-raised", "--surface-hover"];

  it.each(["--text", "--text-muted"].flatMap((text) => grounds.map((ground) => [text, ground] as const)))("%s reads on %s", (text, ground) => {
    expect(contrast(text, ground)).toBeGreaterThanOrEqual(4.5);
  });
});
