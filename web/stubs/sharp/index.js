// Next.js loads sharp only to optimise images, which the dashboard turns off
// (images.unoptimized in next.config.ts). Loading this means something changed.
throw new Error("sharp is not installed: the Pulse dashboard does not optimise images (see web/stubs/sharp).");
