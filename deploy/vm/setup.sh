#!/usr/bin/env bash
# The one host step for microVMs (run with sudo; safe to run again):
#   sudo deploy/vm/setup.sh
# It gives the sandbox service what microVMs need and nothing else on the host:
#   1. checks /dev/kvm and the architecture; refuses a /dev/kvm that belongs to group 0 (root's group is never given to the service);
#   2. writes to deploy/.env: MESHSTEAD_KVM_GID (the group that owns /dev/kvm, every run), and while unset or 0 the machines' memory
#      (MESHSTEAD_SANDBOX_MEMORY_MB: half this computer's memory, in whole GB) and CPUs (MESHSTEAD_SANDBOX_CPUS: this computer's CPUs
#      less one, at least one), MESHSTEAD_SANDBOX_LIMIT_MB (that memory plus 512), and the compose override (COMPOSE_FILE) that gives the
#      service /dev/kvm and the kvm group, caps its memory and CPUs, and hides the container engine's socket from it;
#   3. makes the microVM folder <MESHSTEAD_EGRESS_DIR>/vm, its shared/ and the empty shared/empty/ (0700), as the sandbox account itself;
#      it refuses, changing nothing, if any of the three is a link, not a folder, or not that account's;
#   4. runs deploy/containers/build-runtime.sh, which builds the runtime image (until deploy/setup.sh replaces this script, the root
#      image is built by deploy/vm/build-images.sh, run as root).
# A second run changes nothing in .env unless /dev/kvm's group changed. It does not stop, start or recreate anything: the sandbox
# service takes the new settings when you recreate it (the last line says how), which ends every running machine. It touches no
# account or group, and no container.
set -euo pipefail

die() { echo "setup.sh: $*" >&2; exit 1; }

deploy=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
env_file=$deploy/.env
# Tests give another device and architecture; the defaults are the real ones.
kvm=${MESHSTEAD_KVM_DEVICE:-/dev/kvm}
arch=${MESHSTEAD_SETUP_ARCH:-$(uname -m)}

[ -e "$kvm" ] || die "$kvm is missing: this computer has no KVM (or its module is not loaded), so it cannot run microVMs."
[ "$arch" = x86_64 ] || die "microVMs run only on x86_64 for now; this computer is $arch."
kvm_gid=$(stat -c %g "$kvm")
[ "$kvm_gid" != 0 ] || die "/dev/kvm belongs to group 0, not a kvm group; giving the sandbox root's group is not allowed. Give /dev/kvm a kvm group (your distribution's KVM setup does) and run this again."
[ -f "$env_file" ] || die "no $env_file: the sandbox's settings are written there first (README, \"The sandbox\")."

# The edits are made on a copy, which replaces .env only if it differs, so a run that changes nothing leaves the file as it was.
work=$(mktemp)
trap 'rm -f -- "$work"' EXIT
cp -- "$env_file" "$work"

get() { sed -n "s/^$1=//p" "$work" | tail -n 1; }
set_var() {
  local key=$1 value=$2
  if grep -q "^$key=" "$work"; then
    [ "$(get "$key")" = "$value" ] || sed -i "s|^$key=.*|$key=$(printf '%s' "$value" | sed 's/[\\&|]/\\&/g')|" "$work"
  else
    [ -z "$(tail -c 1 "$work")" ] || echo >> "$work"
    printf '%s=%s\n' "$key" "$value" >> "$work"
  fi
}

sandbox_uid=$(get MESHSTEAD_SANDBOX_UID)
sandbox_gid=$(get MESHSTEAD_SANDBOX_GID)
egress=$(get MESHSTEAD_EGRESS_DIR)
[[ $sandbox_uid =~ ^[0-9]+$ && $sandbox_gid =~ ^[0-9]+$ ]] || die "MESHSTEAD_SANDBOX_UID and MESHSTEAD_SANDBOX_GID must be set in $env_file."
case $egress in /*) ;; *) die "MESHSTEAD_EGRESS_DIR must be set in $env_file, to a full path." ;; esac

# The egress folder and the folders below it are the sandbox account's, so that account can swap any of them for a link. This script runs as
# root, so it first refuses a link, a file or another owner at any of the three paths, before it changes anything, and then makes them AS the
# account (below): a link swapped in after this check can then only lead where the account itself can already write, never to a folder that
# root would give away.
for folder in "$egress/vm" "$egress/vm/shared" "$egress/vm/shared/empty"; do
  if [ -L "$folder" ] || { [ -e "$folder" ] && { [ ! -d "$folder" ] || [ "$(stat -c %u -- "$folder")" != "$sandbox_uid" ]; }; }; then
    die "$folder is a link, is not a folder, or does not belong to the sandbox account (uid $sandbox_uid); nothing was changed. Look at what it is, remove it if it should not be there, and run this again."
  fi
done

set_var MESHSTEAD_KVM_GID "$kvm_gid"
memory=$(get MESHSTEAD_SANDBOX_MEMORY_MB)
if ! [[ $memory =~ ^[0-9]+$ ]] || [ "$memory" -eq 0 ]; then
  gb=$(( $(awk '/^MemTotal:/ {print $2}' /proc/meminfo) / 1024 / 1024 / 2 ))
  [ "$gb" -ge 1 ] || die "this computer has too little memory for microVMs (they get half of it, in whole GB)."
  memory=$(( gb * 1024 ))
  set_var MESHSTEAD_SANDBOX_MEMORY_MB "$memory"
fi
cpus=$(get MESHSTEAD_SANDBOX_CPUS)
if ! [[ $cpus =~ ^[0-9]+$ ]] || [ "$cpus" -eq 0 ]; then
  cpus=$(( $(nproc) - 1 ))
  [ "$cpus" -ge 1 ] || cpus=1
  set_var MESHSTEAD_SANDBOX_CPUS "$cpus"
fi
set_var MESHSTEAD_SANDBOX_LIMIT_MB "$(( memory + 512 ))"
compose=$(get COMPOSE_FILE)
case $compose in
  '') set_var COMPOSE_FILE compose.yaml:compose.microvm.yaml ;;
  *compose.microvm.yaml*) ;;
  *) set_var COMPOSE_FILE "$compose:compose.microvm.yaml" ;;
esac

# The folders first, then .env: nothing is written to .env if the folders cannot be made.
# As the sandbox account, never as root: `install -d -o` run by root follows a link and gives its target away.
sudo -u "#$sandbox_uid" install -d -m 0700 "$egress/vm" "$egress/vm/shared" "$egress/vm/shared/empty" \
  || die "the sandbox account (uid $sandbox_uid) could not make the microVM folders under $egress; nothing in $env_file was changed."
if cmp -s -- "$work" "$env_file"; then
  echo "setup.sh: $env_file is already as it should be."
else
  cat -- "$work" > "$env_file"
  echo "setup.sh: updated $env_file (MESHSTEAD_KVM_GID=$kvm_gid, memory ${memory} MB, ${cpus} CPUs, compose override on)."
fi

"$deploy/containers/build-runtime.sh"

echo "setup.sh: done. To use microVMs, recreate the sandbox service (this ends every running workspace machine):"
echo "  docker compose --project-directory $deploy up -d --force-recreate sandbox"
