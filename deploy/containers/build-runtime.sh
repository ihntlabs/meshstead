#!/usr/bin/env bash
# The container backend's build (frozen; microVMs are built by deploy/vm/build-images.sh): the runtime image
# (meshstead-sandbox-runtime:local), one image for every container workspace, into the sandbox account's rootless Podman:
#   deploy/containers/build-runtime.sh
# Run it again after every upgrade that changes sandbox-runtime.Dockerfile or deploy/workspace/. The account can't read deploy/, so
# the files the build reads are copied into a temporary folder it owns, and built from there.
#
# Run as a user that may `sudo -u <the sandbox account>`; the account comes from MESHSTEAD_SANDBOX_UID in deploy/.env.
set -euo pipefail

die() { echo "build-runtime.sh: $*" >&2; exit 1; }

[ $# -eq 0 ] || die "unknown argument: $1"

deploy=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# The sandbox account runs podman and tar from the folder this is run in, which is the repository's and which it cannot read, so
# they fail from it. Every path below is absolute, so the work is done from /.
cd /
env_file=$deploy/.env
[ -r "$env_file" ] || die "cannot read $env_file (run this as the user that owns the deploy files, or with sudo)"
# One value of deploy/.env, read as a plain KEY=value line (the file is never executed).
env_value() { sed -n "s/^$1=//p" "$env_file" | tail -n 1; }
uid=$(env_value MESHSTEAD_SANDBOX_UID)
# [[:digit:]], not [0-9]: under a UTF-8 locale [0-9] also matches other scripts' digits (٣, ３), which arithmetic then refuses.
[[ $uid =~ ^[[:digit:]]+$ ]] || die "MESHSTEAD_SANDBOX_UID is not set in $env_file"
user=$(id -nu "$uid") || die "no account has uid $uid (MESHSTEAD_SANDBOX_UID)"

as_sandbox() { sudo -u "$user" "XDG_RUNTIME_DIR=/run/user/$uid" "$@"; }

ctx=$(as_sandbox mktemp -d)
trap 'as_sandbox rm -rf "$ctx"' EXIT
tar -C "$deploy" -cf - sandbox-runtime.Dockerfile egress-forwarder.py workspace vm/guest-init vm/guest-sleep vm/guest-busy \
  | as_sandbox tar -C "$ctx" -xf -
as_sandbox podman build -t meshstead-sandbox-runtime:local -f "$ctx/sandbox-runtime.Dockerfile" "$ctx"
echo "build-runtime.sh: done"
