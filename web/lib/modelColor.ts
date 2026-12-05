/**
 * Model colours: the same model has the same colour on every page, so the
 * colour comes from a hash of the name rather than from a model's rank.
 *
 * Any two models can meet, so the palette is checked on every pair, not only
 * on neighbours: each pair is told apart with normal vision (OKLab ΔE ≥ 16.8)
 * and stays above the colour-blind floor (ΔE ≥ 7.9 under protanopia and
 * deuteranopia), every hue is at least 30° from the status colours (green for
 * healthy, red for errors, amber for warnings; 45° from amber), and each clears
 * 3:1 on the chart surface. A hash can still give two models one colour, so a
 * colour never stands alone: a model's name is always printed beside it
 * (docs/decisions/0019).
 */
export const MODEL_PALETTE = [
  "#5598f9", // blue
  "#7f52db", // violet
  "#16b09b", // teal
  "#d961d2", // orchid
  "#14759f", // deep cyan
  "#9b506d", // plum
] as const;

/** FNV-1a: a small, stable string hash. */
function hash(text: string): number {
  let value = 0x811c9dc5;
  for (let i = 0; i < text.length; i++) {
    value ^= text.charCodeAt(i);
    value = Math.imul(value, 0x01000193);
  }

  return value >>> 0;
}

/** The colour of a model, by name; the provider is not part of the key. */
export function modelColor(model: string): string {
  return MODEL_PALETTE[hash(model.trim().toLowerCase()) % MODEL_PALETTE.length]!;
}
