# SPIKE (spike/dev-workspace): the image a *dev* workspace runs in. Built on top of the runtime image, in the sandbox
# user's Podman storage, the same way as the runtime image (README, "The sandbox", step 4):
#
#   podman build -t meshstead-sandbox-dev:local -f Dockerfile <ctx>
#
# What an agent gets: Node 24 + npm + pnpm, Python 3 + uv, the .NET 10 SDK, git, build-essential, ripgrep, jq, sqlite3,
# curl, socat (the preview tunnel uses it) and mise (a user-space version manager: its tools land under
# /workspace/.local/share/mise, so they persist with the workspace).
#
# apt for the agent: a dev workspace runs as root *inside* the container (rootless Podman maps it to the unprivileged
# sandbox host user) with a writable root filesystem and only CHOWN, DAC_OVERRIDE, FOWNER, FSETID, SETUID and SETGID, so
# `apt-get install ffmpeg` works, through the egress proxy (deb.debian.org and security.debian.org are allowlisted).
# The root filesystem is lost when the container is replaced (idle stop, restart), so a dpkg hook records the packages
# installed beyond this image's own in /workspace/.meshstead/packages.txt, and the sandbox service runs
# meshstead-replay-packages when it creates the container. User-space installs (npm/pnpm/uv/mise/dotnet tool) live in
# /workspace and need no replay.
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
 && printf 'meshstead-sandbox-dev\n' > /etc/meshstead-sandbox-image \
 && mkdir -p /etc/meshstead \
 && printf '%s\n' '#!/bin/sh' \
      '# Records the packages installed beyond the image'"'"'s own, so a new container can install them again.' \
      'mkdir -p /workspace/.meshstead' \
      'apt-mark showmanual 2>/dev/null | sort -u | comm -13 /etc/meshstead/base-packages.txt - > /workspace/.meshstead/packages.txt.new \' \
      '  && mv /workspace/.meshstead/packages.txt.new /workspace/.meshstead/packages.txt' \
      > /usr/local/sbin/meshstead-record-packages \
 && printf '%s\n' '#!/bin/sh' \
      '# Run by the sandbox service when it creates a dev container: installs the recorded packages again.' \
      'f=/workspace/.meshstead/packages.txt; log=/workspace/.meshstead/replay.log' \
      '[ -s "$f" ] || exit 0' \
      'export DEBIAN_FRONTEND=noninteractive' \
      '{ date -u; apt-get update -qq && xargs -a "$f" apt-get install -y -qq; rc=$?; date -u; echo "exit $rc"; } > "$log" 2>&1' \
      'exit $rc' \
      > /usr/local/sbin/meshstead-replay-packages \
 && chmod 755 /usr/local/sbin/meshstead-record-packages /usr/local/sbin/meshstead-replay-packages \
 && printf 'DPkg::Post-Invoke { "/usr/local/sbin/meshstead-record-packages || true"; };\n' > /etc/apt/apt.conf.d/99meshstead-record \
 && printf 'export DEBIAN_FRONTEND=noninteractive\n' >> /etc/profile.d/meshstead-dev.sh \
 && apt-mark showmanual | sort -u > /etc/meshstead/base-packages.txt

ENV PATH=/workspace/.local/bin:/workspace/.local/share/mise/shims:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin

USER 10001:10001
WORKDIR /workspace
