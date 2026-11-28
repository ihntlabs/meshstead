#!/usr/bin/env bash
# Builds what the sandbox runs workspaces from, into the sandbox account's rootless Podman (step 4 of "The sandbox" in the README):
#   deploy/build-runtime.sh [--from <dir>]
# Run it again after every upgrade that changes sandbox-runtime.Dockerfile or deploy/workspace/ (or the guest kit below).
#
# 1. The runtime image (meshstead-sandbox-runtime:local): one image for every container workspace. The account can't read deploy/,
#    so the files the build reads are copied into a temporary folder it owns, and built from there.
# 2. Only where the microVM folder exists (<MESHSTEAD_EGRESS_DIR>/vm, which deploy/vm/setup.sh makes), also what microVMs boot from: the
#    pinned cloud-hypervisor and kernel (deploy/vm/fetch.sh; --from <dir> takes them from a folder instead of the network), the guest
#    image (the runtime image plus the guest agent) and the root image built from it (deploy/vm/build-root.sh). The runtime image
#    is built first. Then, where that folder is not there: if deploy/.env configures microVMs (compose.microvm.yaml in COMPOSE_FILE, or
#    MESHSTEAD_SANDBOX_BACKEND=microvm) it fails, with the runtime image already replaced; otherwise it is done.
#
# Run as a user that may `sudo -u <the sandbox account>`; the account comes from MESHSTEAD_SANDBOX_UID in deploy/.env.
set -euo pipefail

die() { echo "build-runtime.sh: $*" >&2; exit 1; }

from=
while [ $# -gt 0 ]; do
  case $1 in
    --from) [ $# -ge 2 ] || die "--from needs a folder"; from=$2; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done

deploy=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
# The sandbox account runs podman, tar and the kit's scripts from the folder this is run in, which is the repository's and which it cannot
# read, so they fail from it (the README's old step began with cd /tmp). Every path below is absolute, so the work is done from /.
case $from in '' | /*) ;; *) from=$PWD/$from ;; esac
cd /
env_file=$deploy/.env
[ -r "$env_file" ] || die "cannot read $env_file (run this as the user that owns the deploy files, or with sudo)"
# One value of deploy/.env, read as a plain KEY=value line (the file is never executed).
env_value() { sed -n "s/^$1=//p" "$env_file" | tail -n 1; }
uid=$(env_value MESHSTEAD_SANDBOX_UID)
[[ $uid =~ ^[0-9]+$ ]] || die "MESHSTEAD_SANDBOX_UID is not set in $env_file"
user=$(id -nu "$uid") || die "no account has uid $uid (MESHSTEAD_SANDBOX_UID)"
egress=$(env_value MESHSTEAD_EGRESS_DIR)

as_sandbox() { sudo -u "$user" "XDG_RUNTIME_DIR=/run/user/$uid" "$@"; }

ctx=
cleanup() { if [ -n "$ctx" ]; then as_sandbox rm -rf "$ctx"; fi; }
trap cleanup EXIT
new_context() { cleanup; ctx=$(as_sandbox mktemp -d); }

# 1. The runtime image.
new_context
tar -C "$deploy" -cf - sandbox-runtime.Dockerfile egress-forwarder.py workspace vm/guest-init vm/guest-sleep vm/guest-busy \
  | as_sandbox tar -C "$ctx" -xf -
as_sandbox podman build -t meshstead-sandbox-runtime:local -f "$ctx/sandbox-runtime.Dockerfile" "$ctx"

# 2. The microVM kit, only where its folder exists.
# Asked as the sandbox account: the folder is its own, mode 0700, and the user that runs this may not see it.
if [ -n "$egress" ] && as_sandbox test -d "$egress/vm"; then
  vm=$egress/vm
  guest=localhost/meshstead-guest-root:local
  # The pinned cloud-hypervisor and kernel (a no-op while their checksums match), then the scripts' own folder for build-root.sh.
  new_context
  tar -C "$deploy" -cf - vm/fetch.sh vm/build-root.sh vm/versions.env | as_sandbox tar -C "$ctx" -xf -
  as_sandbox bash "$ctx/vm/fetch.sh" "$vm" ${from:+--from "$from"}
  # The guest image: the build context is the repository's root, of which it reads only what guest-root.Dockerfile names.
  gctx=$ctx
  tar -C "$deploy/.." --exclude=bin --exclude=obj -cf - Directory.Build.props nuget.config src/Meshstead.GuestProtocol src/Meshstead.GuestAgent deploy/vm/guest-root.Dockerfile \
    deploy/vm/guest-storage.conf deploy/vm/docker deploy/vm/meshstead-compose \
    | as_sandbox tar -C "$gctx" -xf -
  as_sandbox podman build -f "$gctx/deploy/vm/guest-root.Dockerfile" --build-arg RUNTIME_IMAGE=localhost/meshstead-sandbox-runtime:local -t "$guest" "$gctx"
  as_sandbox bash "$gctx/vm/build-root.sh" "$guest" "$vm"
else
  # Never a silent skip where microVMs are configured: they would go on booting the old root.
  case "$(env_value COMPOSE_FILE) $(env_value MESHSTEAD_SANDBOX_BACKEND)" in
    *compose.microvm.yaml* | *" microvm") die "microVMs are configured, but $egress/vm is not there (run deploy/vm/setup.sh)" ;;
  esac
  echo "build-runtime.sh: no microVM folder, so only the runtime image was built"
fi
echo "build-runtime.sh: done"
