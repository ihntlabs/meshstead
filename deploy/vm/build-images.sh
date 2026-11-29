#!/usr/bin/env bash
# Builds what microVM workspaces boot from, with the container engine (Docker, or rootful Podman), as root:
#   deploy/vm/build-images.sh <sandbox-dir> [--from <dir>]
# deploy/setup.sh runs it; run it again after every upgrade that changes the images. In order:
#   1. the pinned cloud-hypervisor and kernel into <sandbox-dir>/vm/shared/bin (deploy/vm/fetch.sh, run as the sandbox's number;
#      --from <dir> takes them from a folder instead of the network);
#   2. the runtime image (meshstead-sandbox-runtime:local, deploy/sandbox-runtime.Dockerfile);
#   3. the guest image on it (meshstead-guest-root:local, deploy/vm/guest-root.Dockerfile);
#   4. the root image's builder (meshstead-root-builder:local, deploy/vm/root-image.Dockerfile), from `save` of the guest image;
#   5. root.img and root.json copied out of the builder by a container with no network, running as the sandbox's number, into
#      <sandbox-dir>/vm/shared (as .partial, then renamed: a running VM keeps the old file open). The builder is then removed.
# The engine is MESHSTEAD_ENGINE (docker, the default, or podman: only the CLI changes). The sandbox's number is
# MESHSTEAD_SANDBOX_UID:MESHSTEAD_SANDBOX_GID (default 10002:10002); it needs no account, so it is taken with setpriv, never sudo.
# Every build uses the legacy builder (DOCKER_BUILDKIT=0): nothing here needs buildx.
set -euo pipefail
umask 077

die() { echo "build-images.sh: $*" >&2; exit 1; }

[ $# -ge 1 ] || die "usage: build-images.sh <sandbox-dir> [--from <dir>]"
sandbox=$1; shift
from=
while [ $# -gt 0 ]; do
  case $1 in
    --from) [ $# -ge 2 ] || die "--from needs a folder"; from=$2; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done
case $sandbox in /*) ;; *) die "the sandbox folder must be a full path: $sandbox" ;; esac
case $from in '' | /*) ;; *) from=$PWD/$from ;; esac
if [ -n "$from" ]; then [ -d "$from" ] || die "--from $from is not a folder"; fi

engine=${MESHSTEAD_ENGINE:-docker}
case $engine in docker | podman) ;; *) die "MESHSTEAD_ENGINE must be docker or podman, not $engine" ;; esac
uid=${MESHSTEAD_SANDBOX_UID:-10002} gid=${MESHSTEAD_SANDBOX_GID:-10002}
[[ $uid =~ ^[0-9]+$ && $gid =~ ^[0-9]+$ ]] || die "MESHSTEAD_SANDBOX_UID and MESHSTEAD_SANDBOX_GID must be numbers"
if [ "$uid" = 0 ] || [ "$gid" = 0 ]; then die "the sandbox's number must not be root's (0)"; fi
export DOCKER_BUILDKIT=0

deploy=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
repo=$(cd "$deploy/.." && pwd)
vm=$sandbox/vm
cd /

# work: root's build contexts. stage: what the sandbox's number runs (fetch.sh, versions.env, the --from files), which it can read.
# work is in /var/tmp, not /tmp: it holds the guest image's archive (gigabytes), and /tmp is a tmpfs of half the RAM on Debian 13
# and Fedora. /var/tmp is on disk on every distribution (FHS), and needs no folder of ours beside the sandbox's to exist.
work=$(mktemp -d -p /var/tmp)
stage=$(mktemp -d)
trap 'rm -rf -- "$work" "$stage"' EXIT

# 1. The pinned VMM and kernel (a no-op while their checksums match).
mkdir "$stage/vm"
cp -- "$deploy/vm/fetch.sh" "$deploy/vm/versions.env" "$stage/vm/"
if [ -n "$from" ]; then mkdir "$stage/from" && cp -R -- "$from/." "$stage/from/"; fi
chmod -R go-rwx "$stage"
chown -R "$uid:$gid" "$stage"
setpriv --reuid="$uid" --regid="$gid" --clear-groups /bin/bash "$stage/vm/fetch.sh" "$vm" ${from:+--from "$stage/from"}

# 2. The runtime image, from exactly the files it reads (never deploy/.env).
mkdir "$work/runtime"
tar -C "$deploy" -cf - sandbox-runtime.Dockerfile egress-forwarder.py workspace vm/guest-init vm/guest-sleep vm/guest-busy \
  | tar -C "$work/runtime" -xf -
"$engine" build -t meshstead-sandbox-runtime:local -f "$work/runtime/sandbox-runtime.Dockerfile" "$work/runtime"

# 3. The guest image: its context is the repository's root, of which it reads only what guest-root.Dockerfile names.
mkdir "$work/guest"
tar -C "$repo" --exclude=bin --exclude=obj -cf - Directory.Build.props nuget.config src/Meshstead.GuestProtocol src/Meshstead.GuestAgent \
  deploy/vm/guest-root.Dockerfile deploy/vm/guest-storage.conf deploy/vm/docker deploy/vm/meshstead-compose \
  | tar -C "$work/guest" -xf -
"$engine" build -f "$work/guest/deploy/vm/guest-root.Dockerfile" --build-arg RUNTIME_IMAGE=meshstead-sandbox-runtime:local \
  -t meshstead-guest-root:local "$work/guest"

# 4. The builder: the guest image's archive, and root.json (its id without sha256:, its labels and its environment).
guest=meshstead-guest-root:local
id=$("$engine" image inspect --format '{{.Id}}' "$guest")
id=${id#sha256:}
[[ $id =~ ^[0-9a-f]{64}$ ]] || die "unexpected image id for $guest: $id"
labels=$("$engine" image inspect --format '{{json .Config.Labels}}' "$guest")
env=$("$engine" image inspect --format '{{json .Config.Env}}' "$guest")
mkdir "$work/root"
cp -- "$deploy/vm/root-image.Dockerfile" "$deploy/vm/build-root.sh" "$work/root/"
printf '{"imageId":"%s","labels":%s,"env":%s}\n' "$id" "$labels" "$env" > "$work/root/root.json"
"$engine" save -o "$work/root/guest.tar" "$guest"
"$engine" build -t meshstead-root-builder:local -f "$work/root/root-image.Dockerfile" "$work/root"
rm -f -- "$work/root/guest.tar"

# 5. Copied out as the sandbox's number, so the files are its own, mode 0600.
"$engine" run --rm --network none --user "$uid:$gid" -v "$vm/shared:/dest" meshstead-root-builder:local /bin/sh -c \
  'umask 077 && cp /out/root.img /dest/root.img.partial && cp /out/root.json /dest/root.json.partial \
   && chmod 0600 /dest/root.img.partial /dest/root.json.partial && sync /dest/root.img.partial \
   && mv -f /dest/root.img.partial /dest/root.img && mv -f /dest/root.json.partial /dest/root.json'
"$engine" image rm meshstead-root-builder:local >/dev/null
echo "build-images.sh: $vm/shared/root.img from ${id:0:12}"
