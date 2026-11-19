#!/usr/bin/env bash
# D3 gate: FAILED 2026-11-19 against the Docker-hosted service; superseded by option B (direct child). Kept only as a record.
# (Docker's default AppArmor profile denies the session bus; the container's PID namespace breaks the user manager's private
# socket. The output is in the T1 PR body.)
#
# The D3 gate of the microVM plan (T1 row 10): can the sandbox service, in its Docker container as it runs today (the sandbox
# account's uid, every capability dropped, no-new-privileges, a read-only root, Docker's default AppArmor profile), drive that
# account's own systemd user manager through the account's runtime folder mounted at /run/meshstead-user?
#
#   1. As the account (its rootless Podman), make the client: the service image's base with systemd's tools, as a folder.
#        bash tests/deploy/service-bus-check.sh prepare <client-dir>
#   2. As the user who deploys (in the docker group), run the check in a throwaway container of the service's image:
#        bash tests/deploy/service-bus-check.sh run <uid> <client-dir> [image]      (image: meshstead-sandbox:local)
#
# The service image does not have systemd's tools yet (the microVM backend's own change adds them), so the container runs
# systemd-run and systemctl from <client-dir>, mounted read-only, through that folder's own loader and libraries. Everything
# else is the service's: its image, its flags, its mount, its two variables. The container is named mvm-t1-gate-* and removed.
#
# The steps, each checked: a transient unit with MemoryMax and TasksMax is started; it is active; a second unit run with
# --wait --pipe prints its output back and reads its own limits from inside its cgroup (enforced, not read back from systemd);
# the first unit is killed and is then gone. A control step proves the check can fail (a runtime folder that does not exist).
# Exit 0 only when every step passes.
set -uo pipefail

die() { echo "service-bus-check.sh: $*" >&2; exit 2; }

# mcr.microsoft.com/dotnet/aspnet:10.0 (Ubuntu 24.04), the manifest list on 2026-11-19: the sandbox service image's base.
BASE=mcr.microsoft.com/dotnet/aspnet@sha256:12b1135f5f8b3c0a214f2a680ff2033dff4f684f445d6c697d9524ceeb303586

case ${1:-} in
  prepare)
    dir=${2:?usage: service-bus-check.sh prepare <client-dir>}
    case $dir in /*) ;; *) die "the client folder must be a full path" ;; esac
    [ ! -e "$dir" ] || die "$dir exists; remove it first"
    tag=localhost/mvm-t1-gate-client:1
    printf 'FROM %s\nUSER root\nRUN apt-get update && apt-get install -y --no-install-recommends systemd && rm -rf /var/lib/apt/lists/*\n' "$BASE" \
      | podman build -q -t "$tag" -f - . >/dev/null || die "podman build failed"
    name=mvm-t1-gate-export-$$
    podman create --name "$name" "$tag" /bin/true >/dev/null || die "podman create failed"
    mkdir -p "$dir"
    podman export "$name" | tar -x --no-same-owner -C "$dir" 2>/dev/null
    podman rm "$name" >/dev/null
    podman rmi "$tag" >/dev/null
    [ -x "$dir/usr/bin/systemd-run" ] || die "the client has no systemd-run"
    echo "client: $dir ($("$dir/usr/lib/x86_64-linux-gnu/ld-linux-x86-64.so.2" --library-path "$dir/usr/lib/x86_64-linux-gnu/systemd:$dir/usr/lib/x86_64-linux-gnu" "$dir/usr/bin/systemd-run" --version | head -1))"
    ;;
  run)
    uid=${2:?usage: service-bus-check.sh run <uid> <client-dir> [image]}
    dir=${3:?usage: service-bus-check.sh run <uid> <client-dir> [image]}
    image=${4:-meshstead-sandbox:local}
    [[ $uid =~ ^[0-9]+$ ]] || die "the uid must be a number"
    [ -d "/run/user/$uid" ] || die "/run/user/$uid does not exist (is the account's user manager running? loginctl enable-linger)"
    gid=$(getent passwd "$uid" | cut -d: -f4)
    [ -n "$gid" ] || die "no account with uid $uid"
    read -r -d '' inner <<'INNER'
G=/opt/meshstead-gate
L=$G/usr/lib/x86_64-linux-gnu
sd() { "$L/ld-linux-x86-64.so.2" --library-path "$L/systemd:$L" "$G/usr/bin/$1" "${@:2}"; }
pass=0 fail=0
check() { if [ "$1" = "$2" ]; then pass=$((pass + 1)); echo "  PASS $3"; else fail=$((fail + 1)); echo "  FAIL $3 (expected '$2', got '$1')"; fi; }
echo "== the container: $(id); AppArmor: $(cat /proc/self/attr/current); $(grep -E '^(CapEff|NoNewPrivs)' /proc/self/status | tr '\t\n' '  ')"
echo "   root file system: $(grep ' / ' /proc/mounts | cut -d' ' -f4 | cut -d, -f1); XDG_RUNTIME_DIR=$XDG_RUNTIME_DIR; DBUS_SESSION_BUS_ADDRESS=$DBUS_SESSION_BUS_ADDRESS"
echo "   client: $(sd systemd-run --version | head -1)"
unit=mvm-t1-gate-$(od -An -N4 -tx4 /dev/urandom | tr -d ' ').service

echo "== 1. systemd-run --user: a transient unit with MemoryMax=64M and TasksMax=16"
out=$(sd systemd-run --user --unit="$unit" --collect --property=MemoryMax=64M --property=TasksMax=16 /bin/sleep 300 2>&1); rc=$?
echo "$out" | sed 's/^/   /'
check "$rc" 0 "the unit started"

echo "== 2. systemctl --user is-active"
out=$(sd systemctl --user is-active "$unit" 2>&1); rc=$?
echo "   $out"
check "$out" active "the unit is active"

echo "== 3. systemd-run --user --wait --pipe: output comes back, and the limits are read from inside the unit's own cgroup"
out=$(sd systemd-run --user --wait --pipe --collect --quiet --property=MemoryMax=64M --property=TasksMax=16 \
  /bin/sh -c 'echo hello-from-a-unit; cg=$(cut -d: -f3 /proc/self/cgroup); echo "cgroup $cg"; echo "memory.max $(cat /sys/fs/cgroup$cg/memory.max)"; echo "pids.max $(cat /sys/fs/cgroup$cg/pids.max)"' 2>&1); rc=$?
echo "$out" | sed 's/^/   /'
check "$rc" 0 "--wait --pipe returned the unit's exit"
check "$(echo "$out" | grep -c '^hello-from-a-unit$')" 1 "the unit's output came back through --pipe"
check "$(echo "$out" | sed -n 's/^memory.max //p')" 67108864 "memory.max inside the unit is 64 MiB"
check "$(echo "$out" | sed -n 's/^pids.max //p')" 16 "pids.max inside the unit is 16"

echo "== 4. systemctl --user kill --signal=KILL, then the unit is gone"
out=$(sd systemctl --user kill --signal=KILL "$unit" 2>&1); rc=$?
[ -z "$out" ] || echo "   $out"
check "$rc" 0 "kill was accepted"
sleep 1
out=$(sd systemctl --user is-active "$unit" 2>&1)
echo "   is-active: $out"
# Only an answer from the manager counts: a bus error is not "gone".
check "$(case $out in inactive|unknown|failed) echo gone ;; *) echo "not gone" ;; esac)" gone "the unit is no longer active (the manager says so)"

echo "== control: the same call through a runtime folder that does not exist must fail"
out=$(XDG_RUNTIME_DIR=/nonexistent DBUS_SESSION_BUS_ADDRESS=unix:path=/nonexistent/bus sd systemctl --user is-active "$unit" 2>&1); rc=$?
echo "   $out (exit $rc)"
check "$([ "$rc" != 0 ] && echo failed)" failed "the control failed, so the checks above can fail"

echo "== $pass passed, $fail failed"
[ "$fail" = 0 ]
INNER
    name=mvm-t1-gate-$$
    echo "docker run --rm --name $name --user $uid:$gid --cap-drop ALL --security-opt no-new-privileges:true --read-only --tmpfs /tmp --network none"
    echo "  --mount type=bind,source=/run/user/$uid,target=/run/meshstead-user --mount type=bind,source=$dir,target=/opt/meshstead-gate,readonly"
    echo "  -e XDG_RUNTIME_DIR=/run/meshstead-user -e DBUS_SESSION_BUS_ADDRESS=unix:path=/run/meshstead-user/bus --entrypoint /bin/bash $image"
    docker run --rm --name "$name" --user "$uid:$gid" --cap-drop ALL --security-opt no-new-privileges:true --read-only --tmpfs /tmp --network none \
      --mount "type=bind,source=/run/user/$uid,target=/run/meshstead-user" \
      --mount "type=bind,source=$dir,target=/opt/meshstead-gate,readonly" \
      -e XDG_RUNTIME_DIR=/run/meshstead-user -e DBUS_SESSION_BUS_ADDRESS=unix:path=/run/meshstead-user/bus \
      --entrypoint /bin/bash "$image" -c "$inner"
    ;;
  *) die "usage: service-bus-check.sh prepare <client-dir> | run <uid> <client-dir> [image]" ;;
esac
