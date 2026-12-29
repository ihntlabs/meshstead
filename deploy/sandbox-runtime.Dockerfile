# The one image every workspace container runs. Built for the host's own architecture (arm64 or amd64): every base is a
# multi-arch manifest list, pinned by digest, so nothing here is pinned to one architecture. To move a pin, change the digest
# and the comment beside it together.
#
#   podman build -f deploy/sandbox-runtime.Dockerfile -t localhost/meshstead-sandbox-runtime:local deploy
#
# The sandbox service creates each container from it with its own flags (no network interface, every capability dropped but
# the ones a workspace kind keeps, one volume at /workspace); nothing in this file loosens them. The toolchains, sudo and the
# apt settings are here; `deploy/workspace/` holds the small files this image copies in.
#
# Node comes from the official image (the current LTS line), not Debian's package, which trails by years. The .NET SDK is
# copied from Microsoft's image, and uv from its own.

# node:24-trixie-slim, 2026-11-18
FROM docker.io/library/node@sha256:af02d57b57719b9657a45199a79264a9437940cd55b3c7b3fc99615654f124a0 AS node

# mcr.microsoft.com/dotnet/sdk:10.0.404-noble (= the tag 10.0 on 2026-11-18; SDK 10.0.404, runtime 10.0.15). Ubuntu 24.04 build:
# Microsoft publishes no generally available Debian 13 SDK tag, and a plain copy of the SDK folder runs on Debian 13 with ICU and OpenSSL.
FROM mcr.microsoft.com/dotnet/sdk@sha256:fe0fd4e93bd2fbb47c883b7a6369e5c8d3db8bf01cdc5981f6ee35fbdf3ff4fb AS dotnet

# ghcr.io/astral-sh/uv:0.13.9 (= the tag latest on 2026-11-18)
FROM ghcr.io/astral-sh/uv@sha256:d3b601f0c7b118bc1753febf7c41cc80981df678445e0254284eecf84db79a7d AS uv

# debian:trixie-slim, 2026-11-18
FROM docker.io/library/debian@sha256:a72b4433de1cf7d6bae0c4cee74d0547f58601a643b3375f070c51600d63b6b2

# ca-certificates first, over http; then every apt source becomes https, so apt (and a workspace's apt, through its proxy)
# needs only CONNECT to 443. procps gives pgrep and ps, which agents (and the seal suite) use to see what is still running.
# libicu76 is what `dotnet` needs to start; libssl3t64 and zlib1g are what it links against.
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates \
 && sed -i '/^URIs:/ s#http://#https://#g' /etc/apt/sources.list.d/debian.sources \
 && apt-get update \
 && apt-get install -y --no-install-recommends \
      bash coreutils findutils tar gzip python3 python3-venv python3-pip git curl jq procps \
      build-essential ripgrep sqlite3 socat openssh-client unzip xz-utils less file sudo \
      libicu76 libssl3t64 zlib1g \
 && rm -rf /var/lib/apt/lists/*

COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
# pnpm by exact version, installed while npm's prefix is still /usr/local (workspace/npmrc, copied below, moves it).
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && node --version && npm --version \
 && npm install -g --no-fund --no-audit --no-update-notifier pnpm@12.21.0 \
 && pnpm --version \
 # npm leaves a compile cache in /tmp, and the container's /tmp tmpfs copies the image's /tmp up: a new workspace must
 # start with an empty /tmp.
 && rm -rf /tmp/* /tmp/.[!.]* /root/.npm

# The .NET SDK (the whole folder: the host finds the SDK and the runtime beside itself) and uv. Telemetry and the welcome text
# are off for the build's own check; the workspace's environment sets them (the sandbox service's seal).
COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
COPY --from=uv /uv /uvx /usr/local/bin/
RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
 && DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet --version \
 && uv --version \
 && rm -rf /root/.dotnet /root/.nuget /root/.local /tmp/* /tmp/.[!.]*

# mise, as a release binary checked against its published SHA-256 (there is no `curl | sh` in this build). The sums come from the
# same release as the binary (SHASUMS256.txt), so they are trust on first use: when the pin moves, also verify the release's
# GPG-signed SHASUMS256.asc.
ARG MISE_VERSION=v2026.11.9
ARG MISE_SHA256_AMD64=f13f3e5ec88807e0161669b3aa07a91d84478cdf1e95b5b92b63f85a25d42395
ARG MISE_SHA256_ARM64=b8dd05af6447cee933928664982a8cb2fa646e6951cfc8539db23ce2554a7b04
RUN set -eu; \
    case "$(dpkg --print-architecture)" in \
      amd64) asset=linux-x64; sum="$MISE_SHA256_AMD64" ;; \
      arm64) asset=linux-arm64; sum="$MISE_SHA256_ARM64" ;; \
      *) echo "no mise build for this architecture" >&2; exit 1 ;; \
    esac; \
    curl -fsSL -o /usr/local/bin/mise "https://github.com/jdx/mise/releases/download/${MISE_VERSION}/mise-${MISE_VERSION}-${asset}"; \
    echo "${sum}  /usr/local/bin/mise" | sha256sum -c -; \
    chmod 0755 /usr/local/bin/mise; \
    mise --version

# gh, GitHub's command line, as a release archive checked against its published SHA-256 (the release's gh_<version>_checksums.txt, trust on
# first use as above). It is not on PATH: workspace/gh, copied below, stands there and runs it with the settings a workspace needs.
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
    rm -rf /tmp/gh; \
    GH_NO_UPDATE_NOTIFIER=1 GH_TELEMETRY=false GH_CONFIG_DIR=/tmp/gh-config /usr/local/libexec/meshstead/gh --version; \
    rm -rf /tmp/gh-config /root/.local /root/.config /root/.cache

# Rootless Podman, for containers inside a person's machine: nothing runs it unless an admin turns containers on for the agent,
# and the sandbox service then makes that machine with the flags it needs. After the toolchains and the downloads above, so a
# change here rebuilds none of them; before the package list below, which must follow every install. netavark is one of podman's own Depends, named so apt
# picks it for "a container network stack" instead of pulling the CNI plugins and iptables as well. libcap2-bin is for the
# setcap below. podman-compose runs a compose file with every service on the machine's network (network_mode: host). No
# Docker tools: the Docker-compatible API of `podman system service` serves a client that wants one.
RUN apt-get update \
 && apt-get install -y --no-install-recommends podman crun netavark uidmap libcap2-bin podman-compose \
 && rm -rf /var/lib/apt/lists/*

# The microVM guest kit's packages (deploy/vm/): e2fsprogs, for a guest to check its own disks; iproute2, for guest-init to bring
# up lo. A container machine does not use them. Not catatonit: once it is installed, rootless Podman's pause process in a
# container machine is `catatonit -P` instead of `podman`, and the idle pass (IdleProcesses.Pause) would never let it sleep.
RUN apt-get update \
 && apt-get install -y --no-install-recommends e2fsprogs iproute2 \
 && rm -rf /var/lib/apt/lists/*

# Headless Chromium and web fonts for Playwright MCP (`@playwright/mcp --executable-path /usr/bin/chromium`) without
# runtime browser downloads. Debian's `chromium` package is multi-arch (amd64/arm64) and pulls its required shared libraries
# via Depends; `--no-install-recommends` omits fonts, so Liberation, DejaVu, and Noto Color Emoji are installed explicitly.
# Any setuid helper added by its dependencies (e.g. dbus-daemon-launch-helper) is stripped by the final setuid check below.
RUN apt-get update \
 && apt-get install -y --no-install-recommends chromium fonts-liberation fonts-dejavu-core fonts-noto-color-emoji \
      xvfb openbox x11vnc novnc websockify \
 && /usr/bin/chromium --headless --no-sandbox --version \
 && NPM_CONFIG_PREFIX=/usr/local npm install -g --no-fund --no-audit --no-update-notifier @playwright/mcp@0.0.88 \
 && which playwright-mcp \
 && rm -rf /var/lib/apt/lists/* /tmp/* /tmp/.[!.]* /root/.npm

# The sandbox user. A new named volume mounted at /workspace takes this folder's ownership the first time.
RUN groupadd --gid 10001 agent \
 && useradd --uid 10001 --gid 10001 --home-dir /workspace --no-create-home --shell /bin/bash agent \
 && mkdir /workspace \
 && chown 10001:10001 /workspace \
 && printf 'meshstead-sandbox-runtime\n' > /etc/meshstead-sandbox-image

# What the packages above were, so the list a workspace keeps (record-packages) holds only what was added by hand. Written last
# among the installs, and before the apt proxy file below: the build itself has no proxy.
RUN mkdir -p /etc/meshstead && apt-mark showmanual | LC_ALL=C sort -u > /etc/meshstead/base-packages.txt

# Settings as files, never image ENV: the sandbox service's seal compares the whole environment of a container, and an image
# ENV would appear in it. The one exception is PATH, which the seal reads from the image. The workspace folders come after the
# system ones, so nothing under /workspace can shadow a system command. (/usr/local/bin is root's in the image; a person's own
# workspace is given it at start, see the pip step below, which adds nothing there because it has sudo.)
COPY workspace/sudoers-agent /etc/sudoers.d/agent
COPY workspace/apt-proxy.conf /etc/apt/apt.conf.d/95meshstead-proxy
COPY workspace/apt-record.conf /etc/apt/apt.conf.d/96meshstead-record
COPY workspace/policy-rc.d /usr/sbin/policy-rc.d
COPY workspace/record-packages workspace/replay-packages /usr/local/libexec/meshstead/
COPY workspace/hosts /etc/hosts
COPY workspace/hostname /etc/hostname
COPY workspace/npmrc /usr/local/etc/npmrc
COPY workspace/pip.conf /etc/pip.conf
COPY workspace/gh /usr/local/bin/gh
COPY workspace/ssh /usr/local/bin/ssh
COPY workspace/scp /usr/local/bin/scp
COPY workspace/sftp /usr/local/bin/sftp
COPY workspace/meshstead-screen /usr/local/bin/meshstead-screen
COPY workspace/meshstead-browser-mcp /usr/local/bin/meshstead-browser-mcp
COPY workspace/ssh-config /etc/ssh/ssh_config.d/meshstead.conf
RUN chown root:root /usr/local/bin/gh /usr/local/bin/ssh /usr/local/bin/scp /usr/local/bin/sftp /usr/local/bin/meshstead-screen /usr/local/bin/meshstead-browser-mcp /etc/ssh/ssh_config.d/meshstead.conf \
      /etc/sudoers.d/agent /etc/apt/apt.conf.d/95meshstead-proxy /etc/apt/apt.conf.d/96meshstead-record \
      /usr/sbin/policy-rc.d /usr/local/libexec/meshstead/record-packages /usr/local/libexec/meshstead/replay-packages /etc/hosts /etc/hostname /usr/local/etc/npmrc /etc/pip.conf \
 && chmod 0440 /etc/sudoers.d/agent \
 && chmod 0644 /etc/ssh/ssh_config.d/meshstead.conf /etc/apt/apt.conf.d/95meshstead-proxy /etc/apt/apt.conf.d/96meshstead-record /etc/hosts /etc/hostname \
      /usr/local/etc/npmrc /etc/pip.conf \
 && chmod 0755 /usr/sbin/policy-rc.d /usr/local/libexec/meshstead /usr/local/libexec/meshstead/record-packages \
      /usr/local/libexec/meshstead/replay-packages /usr/local/bin/gh /usr/local/bin/ssh /usr/local/bin/scp /usr/local/bin/sftp \
      /usr/local/bin/meshstead-screen /usr/local/bin/meshstead-browser-mcp \
 && visudo -c

# `pip install` as typed, as the agent, in a person's own workspace. Every workspace runs with PYTHONNOUSERSITE=1 (nothing the
# agent plants under /workspace may run when Python starts), so pip has no user site to fall back on and installs into the
# system folders: /usr/local/bin (its scripts) and Python's purelib folder (= platlib, asserted below, so a Python or scheme
# change breaks this build and not the grant). Both are root's here, 0755, explicitly: in the image every system path belongs
# to root, so a room's agent, whose root may be writable (the label below), can plant nothing in a path another member's
# command runs (/usr/local/bin is on PATH before /usr/bin; a .pth in purelib runs in every python3).
#
# The sandbox gives the two folders (the folders only, not what is in them) to 10001 each time it starts a PERSON'S OWN
# workspace, as container root, by running /usr/local/libexec/meshstead/agent-dirs (root's, by its absolute path), and never in
# a room's or a scratch workspace. That is safe there because the agent has passwordless sudo anyway. Packages installed as
# typed last while the machine is kept and are not in the package list. A package that installs data files (Jupyter's) still
# fails as the agent: /usr/local/share and /usr/local/etc stay root's; use a venv under /workspace or `sudo pip install`.
#
# The root-owned file in the site is deliberate (empty, never imported, and not a .pth). When a single-module package is the
# only thing in the site, pip's uninstall (reinstall, upgrade, remove) moves the whole site folder aside: a rename inside root's
# python3.13 folder, which the agent cannot write ("[Errno 13] Permission denied"). /usr/local/bin already holds other files.
COPY workspace/agent-dirs /usr/local/libexec/meshstead/agent-dirs
RUN chown 0:0 /usr/local/libexec/meshstead/agent-dirs && chmod 0755 /usr/local/libexec/meshstead/agent-dirs \
 && site="$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("purelib"))')" \
 && test "$site" = "$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("platlib"))')" \
 && test "$(python3 -I -S -c 'import sysconfig; print(sysconfig.get_path("scripts"))')" = /usr/local/bin \
 && install -d -o 0 -g 0 -m 0755 "$site" \
 && chown 0:0 "$site" /usr/local/bin && chmod 0755 "$site" /usr/local/bin \
 && touch "$site/.meshstead-keep"
# The image's system paths are root's: the sandbox may give a room a writable root only on an image that says so.
LABEL meshstead.system-paths="root"

ENV PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/workspace/.local/bin:/workspace/.npm-global/bin:/workspace/.local/share/mise/shims:/workspace/.dotnet/tools

LABEL meshstead.workspace-image="1"

# The network forwarder: the workspace profile's command (a later change), listening on 127.0.0.1:3128 and copying bytes to
# the workspace's own socket. It is not run by anything in this file. The file is root-owned and read-only to the sandbox
# user. meshstead-egress is a symlink to python3, so the process has a name of its own and `pkill python` does not match it.
RUN mkdir -p /usr/local/libexec/meshstead \
 && ln -s /usr/bin/python3 /usr/local/libexec/meshstead/meshstead-egress
COPY egress-forwarder.py /usr/local/libexec/meshstead/egress.py
RUN chown 0:0 /usr/local/libexec/meshstead/egress.py && chmod 0444 /usr/local/libexec/meshstead/egress.py
LABEL meshstead.egress-forwarder="1"

# Containers inside a machine, as the agent (the packages are installed above). The settings: every container on the
# machine's own network and host name, crun without a keyring of its own (the machine's seccomp profile refuses keyctl), and the
# store in the machine's writable layer (vfs: native overlay refuses an overlayfs layer). newuidmap and newgidmap get file
# capabilities instead of their setuid bit: the setuid-root copy cannot write a nested container's id map without SYS_ADMIN.
# The agent's sub-ids lie inside the container's own map (0-65535). The label tells the service the image can run them.
COPY workspace/containers/containers.conf workspace/containers/storage.conf /etc/containers/
COPY workspace/containers/crun-nokeyring /usr/local/libexec/meshstead/crun-nokeyring
RUN chown root:root /etc/containers/containers.conf /etc/containers/storage.conf /usr/local/libexec/meshstead/crun-nokeyring \
 && chmod 0644 /etc/containers/containers.conf /etc/containers/storage.conf \
 && chmod 0755 /usr/local/libexec/meshstead/crun-nokeyring \
 && chmod u-s /usr/bin/newuidmap /usr/bin/newgidmap \
 && setcap cap_setuid=ep /usr/bin/newuidmap \
 && setcap cap_setgid=ep /usr/bin/newgidmap \
 && printf 'agent:20000:40000\n' > /etc/subuid \
 && printf 'agent:20000:40000\n' > /etc/subgid \
 && install -d -o 10001 -g 10001 -m 0755 /var/lib/meshstead-containers
LABEL meshstead.containers="1"

# The microVM guest kit (deploy/vm/): guest-init is a microVM's PID 1, guest-sleep and guest-busy are what the host runs in it as
# root. Root's, read-only to the agent. A container machine never runs them. The label says the image can be a microVM's root.
COPY vm/guest-init vm/guest-sleep vm/guest-busy /usr/local/libexec/meshstead/
RUN cd /usr/local/libexec/meshstead && chown 0:0 guest-init guest-sleep guest-busy && chmod 0755 guest-init guest-sleep guest-busy
LABEL meshstead.guest="1"

# No setuid or setgid program but sudo, after every install. A person's own workspace does all of their work through sudo, as root;
# a scratch workspace and a room's without containers have no-new-privileges, under which they could not elevate anyway; a room's
# machine with containers has no-new-privileges off (for newuidmap's file capabilities), and there any bug in a setuid program
# (su, mount, umount, newgrp, passwd, chfn, chsh, gpasswd; the setgid shadow helpers chage, expiry, unix_chkpwd) would run as root
# over a writable root that root owns. sudo stays setuid for a person's own workspace, and a room machine binds an empty file over
# it. The file capabilities of newuidmap and newgidmap stay (above), and they are the only file capabilities in the image: a
# capability on any other file (a package may set one) is a privilege a room member could reach. The build fails if anything
# else is left.
RUN find / -xdev -perm /6000 -type f ! -path /usr/bin/sudo -exec chmod ug-s {} + \
 && test "$(find / -xdev -perm /6000 -type f)" = /usr/bin/sudo \
 && test "$(find / -xdev -type f -exec getcap {} + | LC_ALL=C sort)" \
       = "$(printf '%s\n' '/usr/bin/newgidmap cap_setgid=ep' '/usr/bin/newuidmap cap_setuid=ep')"

USER 10001:10001
WORKDIR /workspace
