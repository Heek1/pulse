# Builds the Pulse dashboard (Next.js) into a small, distroless, non-root image.
#
#   docker build -t pulse-web web
#   docker run -p 3000:3000 -e PULSE_API_URL=http://host.docker.internal:8080 pulse-web
#
# The server forwards /auth/* and /v1/* to PULSE_API_URL (read at run time) and
# serves every page with a fresh CSP nonce (proxy.app.ts). Base images are pinned by
# digest; Dependabot keeps them current.

FROM node:24.23.0-alpine3.24@sha256:da569d43a16b0fb87cfd57abdbf55e8bf7175a19683ebca4328bbddb68061a4c AS build
WORKDIR /app
ENV NEXT_TELEMETRY_DISABLED=1

# Install from the lock file only, without running package scripts, so this
# layer survives source edits and no dependency runs code at install time.
COPY package.json package-lock.json ./
COPY stubs ./stubs
RUN npm ci --ignore-scripts --no-audit --no-fund

COPY . .
RUN npm run build

FROM gcr.io/distroless/nodejs24-debian13:nonroot@sha256:8beef58914f2d015cc01f24e8b004761363b7613163049cb7b751eb475cfe5a7 AS runtime
WORKDIR /app
ENV NODE_ENV=production \
    NEXT_TELEMETRY_DISABLED=1 \
    PORT=3000 \
    HOSTNAME=0.0.0.0

# The standalone output holds the server and only the dependencies it uses.
COPY --from=build --chown=root:root --chmod=0555 /app/.next/standalone ./
COPY --from=build --chown=root:root --chmod=0555 /app/.next/static ./.next/static
COPY --chown=root:root --chmod=0555 docker/healthcheck.mjs ./healthcheck.mjs

# The distroless "nonroot" user.
USER 65532
EXPOSE 3000

HEALTHCHECK --interval=10s --timeout=5s --start-period=10s --retries=5 \
  CMD ["/nodejs/bin/node", "/app/healthcheck.mjs"]

CMD ["server.js"]
