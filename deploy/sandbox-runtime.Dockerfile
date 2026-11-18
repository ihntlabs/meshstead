# The image every workspace container runs. Built for the host's own architecture (arm64 or amd64): the base is a
# multi-arch manifest and every package comes from Debian or the official Node image, so nothing here is pinned to one architecture.
#
#   podman build -f deploy/sandbox-runtime.Dockerfile -t localhost/meshstead-sandbox-runtime:local deploy
#
# The sandbox service creates each container from it with its own flags (no network, read-only root, every
# capability dropped, user 10001:10001, one volume at /workspace); nothing in this file loosens them.
# Node comes from the official image (the current LTS line), not Debian's package, which trails by years (bookworm
# shipped an end-of-life Node 18). Both images are multi-arch.
FROM docker.io/library/node:24-trixie-slim AS node

FROM docker.io/library/debian:trixie-slim

# procps gives pgrep and ps, which agents (and the seal suite) use to see what is still running.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      bash coreutils findutils tar gzip python3 python3-venv python3-pip git curl jq ca-certificates procps \
 && rm -rf /var/lib/apt/lists/*

COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx \
 && node --version && npm --version \
 # npm leaves a compile cache in /tmp, and the container's /tmp tmpfs copies the image's /tmp up: a new workspace must
 # start with an empty /tmp.
 && rm -rf /tmp/* /tmp/.[!.]* /root/.npm

# The sandbox user. A new named volume mounted at /workspace takes this folder's ownership the first time.
RUN groupadd --gid 10001 agent \
 && useradd --uid 10001 --gid 10001 --home-dir /workspace --no-create-home --shell /bin/bash agent \
 && mkdir /workspace \
 && chown 10001:10001 /workspace \
 && printf 'meshstead-sandbox-runtime\n' > /etc/meshstead-sandbox-image

# The network forwarder: the workspace profile's command (a later change), listening on 127.0.0.1:3128 and copying bytes to
# the workspace's own socket. It is not run by anything in this file. The file is root-owned and read-only to the sandbox
# user. meshstead-egress is a symlink to python3, so the process has a name of its own and `pkill python` does not match it.
RUN mkdir -p /usr/local/libexec/meshstead \
 && ln -s /usr/bin/python3 /usr/local/libexec/meshstead/meshstead-egress
COPY --chown=0:0 --chmod=0444 egress-forwarder.py /usr/local/libexec/meshstead/egress.py
LABEL meshstead.egress-forwarder="1"

USER 10001:10001
WORKDIR /workspace
