# Builds one Pulse .NET service into a small, distroless, non-root image.
#
#   docker build --build-arg PROJECT=Pulse.Api    -t pulse-api .
#   docker build --build-arg PROJECT=Pulse.Worker -t pulse-worker .
#
# Base images are pinned by digest; Dependabot keeps them current.

FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble@sha256:8c6edfb26c85153f236d26efebd9ad349aec403583f343f201ee67838b23658d AS build
ARG PROJECT
WORKDIR /src

# Restore from project and lock files only, so this layer survives source edits.
# .editorconfig carries the analyzer and generated-code rules: without it the
# image would compile under different rules than CI.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Pulse.Core/Pulse.Core.csproj src/Pulse.Core/packages.lock.json src/Pulse.Core/
COPY src/Pulse.Data/Pulse.Data.csproj src/Pulse.Data/packages.lock.json src/Pulse.Data/
COPY src/Pulse.Hosting/Pulse.Hosting.csproj src/Pulse.Hosting/packages.lock.json src/Pulse.Hosting/
COPY src/Pulse.Api/Pulse.Api.csproj src/Pulse.Api/packages.lock.json src/Pulse.Api/
COPY src/Pulse.Worker/Pulse.Worker.csproj src/Pulse.Worker/packages.lock.json src/Pulse.Worker/
RUN test -n "$PROJECT" || { echo "Set --build-arg PROJECT=Pulse.Api or Pulse.Worker" >&2; exit 1; } \
 && dotnet restore "src/$PROJECT/$PROJECT.csproj" --locked-mode

COPY src/ src/
# The apphost has its assembly name embedded, so renaming it gives every image
# the same entry point (/app/pulse) without needing a shell in the runtime image.
RUN dotnet publish "src/$PROJECT/$PROJECT.csproj" --configuration Release --no-restore --output /app \
 && mv "/app/$PROJECT" /app/pulse

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled@sha256:9ff147edbb811d8943cef69d05ede5b54f1420e90e3485e2a09150b7ebc0a832 AS runtime
WORKDIR /app
COPY --from=build --chown=root:root --chmod=0555 /app ./

# Chiseled images already run as the unprivileged `app` user; state it explicitly.
USER 1654
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_NOLOGO=true
EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=5s --start-period=20s --retries=5 \
  CMD ["/app/pulse", "--probe", "http://127.0.0.1:8080/readyz"]

ENTRYPOINT ["/app/pulse"]
