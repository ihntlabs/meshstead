#!/usr/bin/env bash
# Puts the pinned cloud-hypervisor and guest kernel (deploy/vm/versions.env) into <vm-dir>/shared/bin, checked by SHA-256:
#   deploy/vm/fetch.sh <vm-dir> [--from <dir>]
# <vm-dir>/shared/bin/cloud-hypervisor, .../vmlinux and a copy of the versions.env they match, .../versions.env. shared/ holds what
# every VM shares; the sandbox service gets it read-only (nothing a VMM runs as may rewrite it).
# Run as the sandbox account (the VM folder is its own, 0700). A file that is already there with the right checksum is kept;
# anything else is downloaded over https (or taken from --from <dir>, which holds the release assets under their upstream
# names: cloud-hypervisor-static or cloud-hypervisor-static-aarch64, vmlinux-x86_64 or Image-arm64). A checksum that differs
# stops the script and installs nothing. Idempotent.
set -euo pipefail
umask 077

die() { echo "fetch.sh: $*" >&2; exit 1; }
[ $# -ge 1 ] || die "usage: fetch.sh <vm-dir> [--from <dir>]"
vm=$1; shift
from=
while [ $# -gt 0 ]; do
  case $1 in
    --from) [ $# -ge 2 ] || die "--from needs a folder"; from=$2; shift 2 ;;
    *) die "unknown argument: $1" ;;
  esac
done
case $vm in /*) ;; *) die "the VM folder must be a full path: $vm" ;; esac
[ "$(id -u)" != 0 ] || die "run this as the sandbox account, not as root"

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
versions=$here/versions.env
# The pins, read as plain KEY=value lines (the file is never executed).
pin() {
  local v
  v=$(/usr/bin/sed -n "s/^$1=\([A-Za-z0-9._-]*\)\$/\1/p" "$versions")
  [ -n "$v" ] || die "$1 is missing from $versions"
  printf '%s' "$v"
}
ch_version=$(pin CH_VERSION); kernel_version=$(pin KERNEL_VERSION)
case $(uname -m) in
  x86_64) ch_asset=cloud-hypervisor-static; kernel_asset=vmlinux-x86_64
          ch_sum=$(pin CH_SHA256_X86_64); kernel_sum=$(pin KERNEL_SHA256_X86_64) ;;
  aarch64) ch_asset=cloud-hypervisor-static-aarch64; kernel_asset=Image-arm64
           ch_sum=$(pin CH_SHA256_AARCH64); kernel_sum=$(pin KERNEL_SHA256_AARCH64) ;;
  *) die "no microVM build for this architecture: $(uname -m)" ;;
esac

bin=$vm/shared/bin
/usr/bin/mkdir -p "$vm" "$vm/shared" "$bin"
/usr/bin/chmod 0700 "$vm" "$vm/shared" "$bin"
tmp=$(/usr/bin/mktemp -d "$bin/.fetch.XXXXXX")
trap '/usr/bin/rm -rf "$tmp"' EXIT

sum_of() { /usr/bin/sha256sum "$1" | /usr/bin/cut -d' ' -f1; }

# get <asset> <url> <sha256> <installed name> <mode>
get() {
  local asset=$1 url=$2 sum=$3 name=$4 mode=$5
  if [ -f "$bin/$name" ] && [ "$(sum_of "$bin/$name")" = "$sum" ]; then
    echo "$name: kept ($sum)"
    return
  fi
  if [ -n "$from" ]; then
    [ -f "$from/$asset" ] || die "$asset is not in $from"
    /usr/bin/cp -- "$from/$asset" "$tmp/$name"
  else
    /usr/bin/curl -fsSL --proto '=https' --tlsv1.2 -o "$tmp/$name" -- "$url" || die "could not download $url"
  fi
  local got
  got=$(sum_of "$tmp/$name")
  [ "$got" = "$sum" ] || die "$asset has SHA-256 $got, not the pinned $sum; nothing was installed"
  /usr/bin/chmod "$mode" "$tmp/$name"
  echo "$name: $asset ($sum)"
}

get "$ch_asset" "https://github.com/cloud-hypervisor/cloud-hypervisor/releases/download/$ch_version/$ch_asset" "$ch_sum" cloud-hypervisor 0700
get "$kernel_asset" "https://github.com/cloud-hypervisor/linux/releases/download/$kernel_version/$kernel_asset" "$kernel_sum" vmlinux 0600

# Install what was fetched only once both are verified, then the pins they match.
for name in cloud-hypervisor vmlinux; do
  if [ -f "$tmp/$name" ]; then /usr/bin/mv -f -- "$tmp/$name" "$bin/$name"; fi
done
/usr/bin/cp -- "$versions" "$tmp/versions.env"
/usr/bin/mv -f -- "$tmp/versions.env" "$bin/versions.env"
echo "fetch.sh: $bin holds cloud-hypervisor $ch_version and kernel $kernel_version"
