/**
 * Model colours: the same model has the same colour on every page and in every
 * chart. Colours come from a palette kept apart from the status colours (green
 * for healthy, red for errors, amber for warnings), chosen for at least 4.5:1
 * contrast on the dashboard's surfaces.
 */
export const MODEL_PALETTE = [
  "#64d2ff", // cyan
  "#bf5af2", // violet
  "#7d7aff", // indigo
  "#63e6e2", // teal
  "#5fa8ff", // blue
  "#da8fff", // lavender
  "#f7a8c8", // rose
  "#d4be98", // sand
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
