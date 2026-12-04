// Container health check: the dashboard's server answers a static request.
// The image has no shell, so Docker runs this file with Node itself.
const response = await fetch("http://127.0.0.1:3000/icon.svg", { signal: AbortSignal.timeout(4000) }).catch(() => null);
process.exit(response?.ok ? 0 : 1);
