# syntax=docker/dockerfile:1
# Meshstead: one image for the API, the hub and the built web app.
# Build from the repo root:  docker build -f deploy/Dockerfile -t meshstead:local .

# --- web app ------------------------------------------------------------------------------------
# node:24-bookworm-slim (multi-arch index digest; update tag comment and digest together).
FROM node:24-bookworm-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS web
WORKDIR /src
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml web/
RUN cd web && pnpm install --frozen-lockfile
COPY web/ web/
# vite emits to ../src/Meshstead.Web/wwwroot
RUN mkdir -p src/Meshstead.Web && cd web && pnpm build

# --- .NET ---------------------------------------------------------------------------------------
# mcr.microsoft.com/dotnet/sdk:10.0 (multi-arch index digest; update tag comment and digest together).
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
ARG SOURCE_REVISION=""
COPY global.json nuget.config Directory.Build.props Directory.Packages.props Meshstead.slnx REVISION* ./
COPY src/Meshstead.Abstractions/ src/Meshstead.Abstractions/
COPY src/Meshstead.Agent/ src/Meshstead.Agent/
COPY src/Meshstead.Channels.Discord/ src/Meshstead.Channels.Discord/
COPY src/Meshstead.Channels.Slack/ src/Meshstead.Channels.Slack/
COPY src/Meshstead.Channels.Telegram/ src/Meshstead.Channels.Telegram/
COPY src/Meshstead.Core/ src/Meshstead.Core/
COPY src/Meshstead.Identity/ src/Meshstead.Identity/
COPY src/Meshstead.Messages/ src/Meshstead.Messages/
COPY src/Meshstead.NodeProtocol/ src/Meshstead.NodeProtocol/
COPY src/Meshstead.Plugins.GitHub/ src/Meshstead.Plugins.GitHub/
COPY src/Meshstead.Plugins.HomeAssistant/ src/Meshstead.Plugins.HomeAssistant/
COPY src/Meshstead.SandboxProtocol/ src/Meshstead.SandboxProtocol/
COPY src/Meshstead.Tools/ src/Meshstead.Tools/
COPY src/Meshstead.Web/ src/Meshstead.Web/
COPY templates/ templates/
# Pre-generate Wolverine's handler and endpoint code so production runs in Static mode, without Roslyn.
RUN cd src/Meshstead.Web && dotnet run -- codegen write
COPY --from=web /src/src/Meshstead.Web/wwwroot src/Meshstead.Web/wwwroot
RUN REV="${SOURCE_REVISION}"; \
    if [ -z "$REV" ] && [ -f REVISION ]; then REV="$(tr -d '[:space:]' < REVISION)"; fi; \
    if [ -n "$REV" ]; then \
      dotnet publish src/Meshstead.Web/Meshstead.Web.csproj -c Release -o /app /p:UseAppHost=false "/p:SourceRevisionId=${REV}"; \
    else \
      dotnet publish src/Meshstead.Web/Meshstead.Web.csproj -c Release -o /app /p:UseAppHost=false; \
    fi

# --- runtime ------------------------------------------------------------------------------------
# mcr.microsoft.com/dotnet/aspnet:10.0 (multi-arch index digest; update tag comment and digest together).
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates openssh-client && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
RUN mkdir -p /data /run/meshstead-secrets && chown app:app /data /run/meshstead-secrets && chmod 0700 /run/meshstead-secrets
USER app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8080 \
    Meshstead__DataDir=/data \
    DOTNET_gcServer=0
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "Meshstead.Web.dll"]
