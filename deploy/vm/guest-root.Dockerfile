# The microVM guest's image: the runtime image (deploy/sandbox-runtime.Dockerfile) plus what only a microVM runs, the guest agent
# and catatonit. deploy/vm/root-image.Dockerfile turns it into the VMs' read-only root image. A container-only install never builds it,
# so its runtime image and its build stay exactly what they are without microVMs. deploy/vm/build-images.sh builds it:
#
#   DOCKER_BUILDKIT=0 docker build -f deploy/vm/guest-root.Dockerfile --build-arg RUNTIME_IMAGE=meshstead-sandbox-runtime:local \
#     -t meshstead-guest-root:local .
#
# The build context is the repository's root, of which it reads only Directory.Build.props, nuget.config and the sources of
# src/Meshstead.GuestProtocol/ and src/Meshstead.GuestAgent/ (never their bin/ or obj/). Rebuild it after the runtime image, and
# after every upgrade that changes this file or src/Meshstead.Guest*.
ARG RUNTIME_IMAGE=meshstead-sandbox-runtime:local

# The guest agent (src/Meshstead.GuestAgent), NativeAOT for this architecture, in the SDK image that carries the native toolchain:
# mcr.microsoft.com/dotnet/sdk:10.0.404-noble-aot (= the tag 10.0-noble-aot on 2026-11-19). It links against Ubuntu 24.04's glibc
# (2.39), so it runs on the runtime image's (Debian 13, 2.41). Only the one binary is copied out. Restoring the NativeAOT compiler
# package needs network. NuGet's audit is off for this publish only: an advisory published after the pin must not break the
# guest's build (development builds keep the audit).
FROM mcr.microsoft.com/dotnet/sdk@sha256:e96336b35b4d989e13fa701b84dbf7b1a751368352714ed2c869327130f09770 AS guest-agent
WORKDIR /src
COPY Directory.Build.props nuget.config ./
COPY src/Meshstead.GuestProtocol/ src/Meshstead.GuestProtocol/
COPY src/Meshstead.GuestAgent/ src/Meshstead.GuestAgent/
RUN set -eu; \
    case "$(uname -m)" in \
      x86_64) rid=linux-x64 ;; \
      aarch64) rid=linux-arm64 ;; \
      *) echo "no guest agent for $(uname -m)" >&2; exit 1 ;; \
    esac; \
    DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet publish src/Meshstead.GuestAgent/Meshstead.GuestAgent.csproj \
      -c Release -r "$rid" -p:NuGetAudit=false -o /out; \
    test -x /out/Meshstead.GuestAgent

# catatonit, the guest's PID 1 (deploy/vm/guest-init), from Debian's package in a stage of its own: only the binary is copied
# out, to /usr/local/libexec/meshstead/, where rootless Podman does not look for one (found, it would name the pause process
# `catatonit -P`, which guest-busy and the idle pass do not count as idle). It must be static: guest-init runs it from the
# read-only lower, where a dynamic binary would take its loader from the machine's writable root.
FROM docker.io/library/debian@sha256:a72b4433de1cf7d6bae0c4cee74d0547f58601a643b3375f070c51600d63b6b2 AS catatonit
RUN apt-get update \
 && apt-get install -y --no-install-recommends catatonit file \
 && file -L /usr/bin/catatonit \
 && file -L /usr/bin/catatonit | grep -Eq 'statically linked|static-pie linked'

FROM ${RUNTIME_IMAGE}
# The runtime image ends as 10001: root from here on, so the RUN after each COPY can make what it copied root's (the legacy
# builder has no COPY --chown/--chmod).
USER 0:0
COPY --from=guest-agent /out/Meshstead.GuestAgent /usr/local/libexec/meshstead/guest-agent
COPY --from=catatonit /usr/bin/catatonit /usr/local/libexec/meshstead/catatonit
RUN cd /usr/local/libexec/meshstead && chown 0:0 guest-agent catatonit && chmod 0755 guest-agent catatonit
# The guest's name service configuration: only `files` and `dns`, which glibc has built in, so no lookup ever loads a module
# (guest-init binds this file over the layer's at every boot). Debian's default also names `db` and `nis`, which would load
# libnss_db or libnss_nis from the machine's writable root. Checked here, so a base image that changes it fails the build.
RUN printf '%s\n' 'passwd: files' 'group: files' 'shadow: files' 'gshadow: files' 'hosts: files dns' 'networks: files' \
      'protocols: files' 'services: files' 'ethers: files' 'rpc: files' 'netgroup: files' > /etc/nsswitch.conf \
 && chmod 0644 /etc/nsswitch.conf \
 && ! grep -Ev '^[a-z]+:( (files|dns))+$' /etc/nsswitch.conf
# The agent runs the forwarder as the lower's /usr/bin/python3 and /usr/local/libexec/meshstead/egress.py (Heads.Python and
# Heads.ForwarderScript in src/Meshstead.GuestAgent/ExecHost.cs). Both names must resolve inside the lower: the script is a file,
# and python3 a link to a file beside it by a relative name. An absolute link would resolve in the machine's writable root.
RUN target="$(readlink /usr/bin/python3)" \
 && case "$target" in ''|*/*) false ;; esac \
 && test -f "/usr/bin/$target" && ! test -L "/usr/bin/$target" \
 && test -f /usr/local/libexec/meshstead/egress.py && ! test -L /usr/local/libexec/meshstead/egress.py
# Containers the normal way in a guest (T12): an overlay store (deploy/vm/guest-storage.conf, over the runtime image's vfs one),
# `docker` as Podman, and compose through deploy/vm/meshstead-compose (Debian's podman-compose 1.3.0 with every service on the
# machine's network and its names on 127.0.0.1; a guest kernel has no bridge). Debian's podman-compose is diverted to
# podman-compose.real, which the wrapper never runs: it imports the same module. All root-owned in the read-only lower.
COPY deploy/vm/guest-storage.conf /etc/containers/storage.conf
COPY deploy/vm/docker deploy/vm/meshstead-compose /usr/bin/
RUN chown 0:0 /etc/containers/storage.conf /usr/bin/docker /usr/bin/meshstead-compose && chmod 0644 /etc/containers/storage.conf && chmod 0755 /usr/bin/docker /usr/bin/meshstead-compose
RUN dpkg-divert --quiet --local --rename --divert /usr/bin/podman-compose.real /usr/bin/podman-compose \
 && ln -s meshstead-compose /usr/bin/podman-compose \
 && ln -s meshstead-compose /usr/bin/docker-compose \
 && test -f /usr/bin/podman-compose.real \
 && /usr/bin/python3 -I -c 'import podman_compose, sys; sys.exit(podman_compose.__version__ != "1.3.0")'
# Neither the agent nor catatonit adds a setuid bit or a file capability: the runtime image's check, again over the result.
RUN test "$(find / -xdev -perm /6000 -type f)" = /usr/bin/sudo \
 && test "$(find / -xdev -type f -exec getcap {} + | LC_ALL=C sort)" \
       = "$(printf '%s\n' '/usr/bin/newgidmap cap_setgid=ep' '/usr/bin/newuidmap cap_setuid=ep')"
USER 10001:10001
LABEL meshstead.guest-root="1"
# This guest runs compose stacks on its own network (deploy/vm/meshstead-compose): the core says so to agents and on the admin page.
LABEL meshstead.guest-compose="1"
# The guest protocol this image's agent speaks (GuestWire.Version in src/Meshstead.GuestProtocol): build-images.sh copies the labels into
# root.json, where the doctor reads it (check 5) and compares it with the probe boot's Hello (check 7). A test pins it to GuestWire.Version.
LABEL meshstead.guest-protocol="1"
