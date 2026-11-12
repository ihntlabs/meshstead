# SPIKE (spike/dev-workspace): the image a *dev* workspace runs in. Built on top of the runtime image, in the sandbox
# user's Podman storage, the same way as the runtime image (README, "The sandbox", step 4):
#
#   podman build -t meshstead-sandbox-dev:local -f Dockerfile <ctx>
#
# What an agent gets: Node 24 + npm + pnpm, Python 3 + uv, the .NET 10 SDK, git, build-essential, ripgrep, jq, sqlite3,
# curl, socat (the preview tunnel uses it) and mise (a user-space version manager: its tools land under
# /workspace/.local/share/mise, so they persist with the workspace).
#
# There is NO apt for the agent: the container runs as 10001 with a read-only root and no capabilities, so the system
# set is fixed here. Anything else is installed into /workspace (npm/pnpm/uv/pip --user/mise/dotnet tool), through the
# egress proxy's allowlist.
#
# Only PATH may be set with ENV: the sandbox seals each container's environment to an exact list, and image ENV entries
# are merged into it. Everything else a shell needs is in /etc/profile.d (commands run as `bash -lc`).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet
FROM ghcr.io/astral-sh/uv:0.8.22 AS uv

FROM localhost/meshstead-sandbox-runtime:local

USER 0:0
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      build-essential ripgrep sqlite3 socat unzip xz-utils libicu76 less file \
 && rm -rf /var/lib/apt/lists/*

COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
COPY --from=uv /uv /uvx /usr/local/bin/
RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
 && npm install -g pnpm@10 \
 && curl -fsSL https://mise.run | MISE_INSTALL_PATH=/usr/local/bin/mise sh \
 && printf '%s\n' \
      'export PATH="$HOME/.local/bin:$HOME/.local/share/mise/shims:$HOME/.dotnet/tools:$PATH"' \
      'export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 npm_config_update_notifier=false' \
      'export UV_PYTHON_PREFERENCE=only-system' \
      > /etc/profile.d/meshstead-dev.sh \
 && dotnet --version && pnpm --version && uv --version && mise --version && socat -V | head -1 \
 && rm -rf /tmp/* /tmp/.[!.]* /root/.npm /root/.cache \
 && printf 'meshstead-sandbox-dev\n' > /etc/meshstead-sandbox-image

ENV PATH=/workspace/.local/bin:/workspace/.local/share/mise/shims:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

USER 10001:10001
WORKDIR /workspace
