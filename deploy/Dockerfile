# syntax=docker/dockerfile:1
# Meshstead: one image for the API, the hub and the built web app.
# Build from the repo root:  docker build -f deploy/Dockerfile -t meshstead:local .

# --- web app ------------------------------------------------------------------------------------
FROM node:24-bookworm-slim AS web
WORKDIR /src
RUN corepack enable
COPY web/package.json web/pnpm-lock.yaml web/
RUN cd web && pnpm install --frozen-lockfile
COPY web/ web/
# vite emits to ../src/Meshstead.Web/wwwroot
RUN mkdir -p src/Meshstead.Web && cd web && pnpm build

# --- .NET ---------------------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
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
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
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
