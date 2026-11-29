#!/usr/bin/env bash
# Builds the microVMs' shared read-only root image (an ext4 file) from the guest image (deploy/vm/guest-root.Dockerfile: the
# runtime image plus the guest agent and catatonit). Two ways:
#
#   build-root.sh --from-archive <guest.tar> <out.img>
#     The install's way: run as root inside the builder (deploy/vm/root-image.Dockerfile, which deploy/vm/build-images.sh builds),
#     from `docker save` (or `podman save`) of the guest image. skopeo rewrites the archive as a plain OCI layout (umoci refuses
#     Docker's media types; the layers are unchanged) and `umoci raw unpack` applies the layers, whiteouts and all, with every
#     file's owner, mode and extended attributes as the image has them.
#
#   build-root.sh --podman-for-tests <image> <vm-dir>
#     The microVM tests' way only (tests/Meshstead.Sandbox.MicroVm.Tests/KvmFixture.cs): run as a rootless account whose Podman
#     holds <image>. Inside the account's own user namespace (podman unshare) the image is mounted as it is, so every file shows
#     its owner as the image has it. Writes <vm-dir>/shared/root.img.partial and root.json.partial, then renames both over
#     root.img and root.json. One build at a time ($vm/.build-root.lock).
#
# Either way mkfs.ext4 -d copies the tree with its owners, modes and extended attributes, the file capabilities of newuidmap and
# newgidmap among them, and the result is checked after (debugfs: those capabilities, as plain v2 capabilities a guest's own
# kernel honours). Nothing is mounted on the host.
set -euo pipefail
umask 077

die() { echo "build-root.sh: $*" >&2; exit 1; }

# make_image <rootfs> <out.img>: the ext4 image of the tree at <rootfs>, checked.
make_image() {
  local rootfs=$1 out=$2 f
  for f in guest-init guest-agent catatonit; do
    [ -x "$rootfs/usr/local/libexec/meshstead/$f" ] || die "the guest image has no /usr/local/libexec/meshstead/$f"
  done
  # Size: the image's bytes plus a fifth and 256 MiB of room; inodes: its entries plus a quarter. No journal (the root is never
  # written) and no reserved blocks.
  local kb entries size_kb inodes
  kb=$(/usr/bin/du -sxk --apparent-size -- "$rootfs" | /usr/bin/cut -f1)
  entries=$(/usr/bin/find "$rootfs" -xdev | /usr/bin/wc -l)
  size_kb=$(( (kb + kb / 5 + 262144 + 4095) / 4096 * 4096 ))
  inodes=$(( entries + entries / 4 + 4096 ))
  /usr/bin/rm -f -- "$out"
  /usr/sbin/mkfs.ext4 -q -F -L meshstead-root -O ^has_journal -m 0 -b 4096 -I 256 -N "$inodes" -d "$rootfs" -- "$out" "${size_kb}k" \
    || die "mkfs.ext4 failed"

  # The file capabilities must be in the image, as v2 capabilities (magic 0x02000001, no root id): `setcap cap_setuid=ep` and
  # `cap_setgid=ep` in the Dockerfile. A v3 capability (with the account's uid as its root id) would mean nothing in a guest.
  # debugfs prints `security.capability (20) = 01 00 00 02 80 00 …`: the hex after the '='.
  cap_of() { /usr/sbin/debugfs -R "ea_get -x $1 security.capability" -- "$out" 2>/dev/null | /usr/bin/sed -n 's/^.*= *//p' | /usr/bin/tr -d ' \n'; }
  [ "$(cap_of /usr/bin/newuidmap)" = 0100000280000000000000000000000000000000 ] \
    || die "newuidmap lost its file capability (cap_setuid=ep) in the image: got '$(cap_of /usr/bin/newuidmap)'"
  [ "$(cap_of /usr/bin/newgidmap)" = 0100000240000000000000000000000000000000 ] \
    || die "newgidmap lost its file capability (cap_setgid=ep) in the image: got '$(cap_of /usr/bin/newgidmap)'"
  /usr/bin/sync -f -- "$out"
  echo "build-root.sh: $out: $entries entries, $((size_kb / 1024)) MiB"
}

[ $# -eq 3 ] || die "usage: build-root.sh --from-archive <guest.tar> <out.img> | --podman-for-tests <image> <vm-dir>"
mode=$1; shift

case $mode in
  --from-archive)
    archive=$1 out=$2
    [ "$(id -u)" = 0 ] || die "--from-archive runs as root, in the builder (deploy/vm/root-image.Dockerfile)"
    work=$(/usr/bin/mktemp -d)
    trap '/usr/bin/rm -rf -- "$work"' EXIT
    # --insecure-policy: the builder has no policy.json, and skopeo reads only this local file.
    /usr/bin/skopeo --insecure-policy copy --quiet "docker-archive:$archive" "oci:$work/oci:guest" || die "skopeo could not read $archive"
    /usr/bin/umoci raw unpack --image "$work/oci:guest" "$work/rootfs" || die "umoci could not unpack the guest image"
    make_image "$work/rootfs" "$out"
    ;;

  --podman-for-tests)
    image=$1 vm=$2
    case $vm in /*) ;; *) die "the VM folder must be a full path: $vm" ;; esac
    if [ "${MESHSTEAD_BUILD_ROOT_IN_USERNS:-}" != 1 ]; then
      [ "$(id -u)" != 0 ] || die "run this as a rootless account, not as root"
      [ -d "$vm/shared" ] || die "no VM folder at $vm (run deploy/vm/fetch.sh first)"
      # One build at a time: the lock is held on fd 9 across the re-exec into the user namespace.
      exec 9> "$vm/.build-root.lock"
      /usr/bin/flock -w 600 9 || die "another build-root.sh holds $vm/.build-root.lock"
      exec /usr/bin/podman unshare /usr/bin/env MESHSTEAD_BUILD_ROOT_IN_USERNS=1 /bin/bash "$(/usr/bin/readlink -f "${BASH_SOURCE[0]}")" "$mode" "$@"
    fi
    podman=/usr/bin/podman
    label() { "$podman" image inspect --format "{{index .Labels \"$1\"}}" -- "$image"; }
    id=$("$podman" image inspect --format '{{.Id}}' -- "$image") || die "no image $image in this account's Podman"
    [[ $id =~ ^[0-9a-f]{64}$ ]] || die "unexpected image id: $id"
    [ "$(label meshstead.guest)" = 1 ] || die "$image is not a runtime image with the guest kit (no label meshstead.guest=1); rebuild it"
    [ "$(label meshstead.system-paths)" = root ] || die "$image does not say its system paths are root's (meshstead.system-paths=root)"
    [ "$(label meshstead.guest-root)" = 1 ] || die "$image has no guest agent (no label meshstead.guest-root=1); build deploy/vm/guest-root.Dockerfile on it"
    labels=$("$podman" image inspect --format '{{json .Labels}}' -- "$image")
    env=$("$podman" image inspect --format '{{json .Config.Env}}' -- "$image")
    [[ $env == \[*\] ]] || die "unexpected image environment: $env"
    mnt=$("$podman" image mount -- "$image")
    trap '"$podman" image unmount -- "$image" >/dev/null 2>&1 || true' EXIT
    shared=$vm/shared
    /usr/bin/rm -f -- "$shared/root.json.partial"
    make_image "$mnt" "$shared/root.img.partial"
    printf '{"imageId":"%s","labels":%s,"env":%s}\n' "$id" "$labels" "$env" > "$shared/root.json.partial"
    /usr/bin/mv -f -- "$shared/root.img.partial" "$shared/root.img"
    /usr/bin/mv -f -- "$shared/root.json.partial" "$shared/root.json"
    echo "build-root.sh: $shared/root.img from ${id:0:12}"
    ;;

  *) die "unknown mode: $mode" ;;
esac
