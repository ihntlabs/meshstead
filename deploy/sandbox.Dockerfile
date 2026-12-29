# syntax=docker/dockerfile:1
# The Meshstead sandbox service: the HTTP API in front of cloud-hypervisor microVMs or in-sandbox container workspaces.
# Build from the repo root:  docker build -f deploy/sandbox.Dockerfile -t meshstead-sandbox:local .

# --- .NET ---------------------------------------------------------------------------------------
# mcr.microsoft.com/dotnet/sdk:10.0 (multi-arch index digest; update tag comment and digest together).
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
# Only the sandbox and the projects it references (its protocol, the backend seam, the microVM backend, the guest
# protocol): it shares no other project with the core. Every project the sandbox references is copied
# (tests/Meshstead.Sandbox.Tests/BackendLayoutTests.cs).
COPY src/Meshstead.SandboxProtocol/Meshstead.SandboxProtocol.csproj src/Meshstead.SandboxProtocol/
COPY src/Meshstead.GuestProtocol/Meshstead.GuestProtocol.csproj src/Meshstead.GuestProtocol/
COPY src/Meshstead.Sandbox.Abstractions/Meshstead.Sandbox.Abstractions.csproj src/Meshstead.Sandbox.Abstractions/
COPY src/Meshstead.Sandbox.MicroVm/Meshstead.Sandbox.MicroVm.csproj src/Meshstead.Sandbox.MicroVm/
COPY src/Meshstead.Sandbox/Meshstead.Sandbox.csproj src/Meshstead.Sandbox/
RUN dotnet restore src/Meshstead.Sandbox/Meshstead.Sandbox.csproj
COPY src/Meshstead.SandboxProtocol/ src/Meshstead.SandboxProtocol/
COPY src/Meshstead.GuestProtocol/ src/Meshstead.GuestProtocol/
COPY src/Meshstead.Sandbox.Abstractions/ src/Meshstead.Sandbox.Abstractions/
COPY src/Meshstead.Sandbox.MicroVm/ src/Meshstead.Sandbox.MicroVm/
COPY src/Meshstead.Sandbox/ src/Meshstead.Sandbox/
RUN dotnet publish src/Meshstead.Sandbox/Meshstead.Sandbox.csproj -c Release -o /app /p:UseAppHost=false

# Multi-arch toolchains for container workspace mode (pinned by digest, matching deploy/sandbox-runtime.Dockerfile).
FROM docker.io/library/node@sha256:af02d57b57719b9657a45199a79264a9437940cd55b3c7b3fc99615654f124a0 AS node
FROM ghcr.io/astral-sh/uv@sha256:d3b601f0c7b118bc1753febf7c41cc80981df678445e0254284eecf84db79a7d AS uv

# --- runtime ------------------------------------------------------------------------------------
# mcr.microsoft.com/dotnet/aspnet:10.0 (multi-arch index digest; update tag comment and digest together).
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb AS runtime
WORKDIR /app
# e2fsprogs + zstd for microVM workspace disks; workspace toolchains (python3, git, ripgrep, etc.) for in-sandbox container mode.
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        ca-certificates bash coreutils findutils tar gzip python3 python3-venv python3-pip git curl jq procps \
        build-essential ripgrep sqlite3 socat openssh-client unzip xz-utils less file e2fsprogs zstd \
    && rm -rf /var/lib/apt/lists/*

COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
    && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
    && npm install -g --no-fund --no-audit --no-update-notifier pnpm@12.21.0 \
    && rm -rf /tmp/* /tmp/.[!.]* /root/.npm

# Headless Chromium, web fonts, and @playwright/mcp for Playwright MCP (`--executable-path /usr/bin/chromium`)
# in container workspace mode (avoiding Ubuntu's non-functional snap stub).
ENV PLAYWRIGHT_BROWSERS_PATH=/opt/playwright-browsers
RUN apt-get update \
    && apt-get install -y --no-install-recommends fonts-liberation fonts-dejavu-core fonts-noto-color-emoji \
        xvfb openbox x11vnc novnc websockify \
    && npm install -g --no-fund --no-audit --no-update-notifier @playwright/mcp@0.0.88 \
    && node "$(npm root -g)/@playwright/mcp/node_modules/playwright-core/cli.js" install --with-deps chromium \
    && CHROME_BIN="$(find /opt/playwright-browsers -type f -path '*/chrome-linux*/chrome' | head -n1)" \
    && test -n "$CHROME_BIN" \
    && ln -sf "$CHROME_BIN" /usr/bin/chromium \
    && chmod -R a+rX /opt/playwright-browsers \
    && /usr/bin/chromium --headless --no-sandbox --version \
    && rm -rf /var/lib/apt/lists/* /tmp/* /tmp/.[!.]* /root/.npm

COPY --from=build /usr/share/dotnet /usr/share/dotnet
COPY --from=uv /uv /uvx /usr/local/bin/
RUN ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet

ARG GH_VERSION=2.105.0
ARG GH_SHA256_AMD64=79e7ab5db738c48777b696e374f8b428f0647debfb424f44d2f426370407fe2f
ARG GH_SHA256_ARM64=b1278c75107423d818f1937fd92cafc9e5e9b606631568f68d7fb816f5885a02
RUN set -eu; \
    arch="$(dpkg --print-architecture)"; \
    case "$arch" in \
      amd64) sum="$GH_SHA256_AMD64" ;; \
      arm64) sum="$GH_SHA256_ARM64" ;; \
      *) echo "no gh build for this architecture" >&2; exit 1 ;; \
    esac; \
    mkdir /tmp/gh; \
    curl -fsSL -o /tmp/gh/gh.tar.gz "https://github.com/cli/cli/releases/download/v${GH_VERSION}/gh_${GH_VERSION}_linux_${arch}.tar.gz"; \
    echo "${sum}  /tmp/gh/gh.tar.gz" | sha256sum -c -; \
    tar -C /tmp/gh -xzf /tmp/gh/gh.tar.gz --strip-components=2 "gh_${GH_VERSION}_linux_${arch}/bin/gh"; \
    install -D -o 0 -g 0 -m 0755 /tmp/gh/gh /usr/local/libexec/meshstead/gh; \
    rm -rf /tmp/gh

COPY deploy/workspace/gh /usr/local/bin/gh
COPY deploy/workspace/ssh /usr/local/bin/ssh
COPY deploy/workspace/scp /usr/local/bin/scp
COPY deploy/workspace/sftp /usr/local/bin/sftp
COPY deploy/workspace/meshstead-screen /usr/local/bin/meshstead-screen
COPY deploy/workspace/meshstead-browser-mcp /usr/local/bin/meshstead-browser-mcp
COPY deploy/workspace/ssh-config /etc/ssh/ssh_config.d/meshstead.conf
RUN chmod 0755 /usr/local/bin/gh /usr/local/bin/ssh /usr/local/bin/scp /usr/local/bin/sftp /usr/local/bin/meshstead-screen /usr/local/bin/meshstead-browser-mcp \
    && chmod 0644 /etc/ssh/ssh_config.d/meshstead.conf

COPY --from=build /app .
# The base image's /etc/localtime is a symlink naming UTC: compose's bind of the host's file would land on the file it points to, and .NET
# takes the zone from the symlink's name, so the nightly backups would run at their hour in UTC. Without it the bind lands here instead.
RUN groupadd --gid 10002 sandbox \
    && useradd --uid 10002 --gid 10002 --home-dir /data/sandbox --no-create-home --shell /bin/bash sandbox \
    && rm -f /etc/localtime \
    && mkdir -p /data/sandbox /run/meshstead-secrets \
    && chown -R app:app /data /run/meshstead-secrets \
    && chmod 0700 /data/sandbox /run/meshstead-secrets
# Compose runs it as the host user that owns the data folder; `app` is only the default.
USER app
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_URLS=http://+:8090 \
    DOTNET_gcServer=0
EXPOSE 8090
ENTRYPOINT ["dotnet", "Meshstead.Sandbox.dll"]
