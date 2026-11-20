#!/usr/bin/env python3
"""Makes Meshstead's pinned seccomp profile from Podman's default profile.

  python3 -I make-profile.py podman-default.json > seccomp.json
  python3 -I make-profile.py --machine podman-default.json > seccomp-machine.json

--machine makes the profile of a machine that may run containers inside it: the pinned profile with mount, umount2 and
pivot_root allowed, clone and unshare allowed with CLONE_NEWUSER and CLONE_NEWNS (a nested rootless container needs a user
namespace, its own mounts and pivot_root), and setns allowed (podman joins its namespaces). A new cgroup or network
namespace stays refused, by clone, unshare and setns alike: a cgroup2 mount needs CAP_SYS_ADMIN over the user namespace
that owns the cgroup namespace, which a child user namespace never has unless it made its own cgroup namespace (with one,
root there could mount cgroup2 read-write and raise the machine's own memory.max on a host without nsdelegate); and a
network namespace of its own would give it CAP_NET_ADMIN over a network stack (nf_tables) and a sysfs to mount. Nested
podman runs with cgroupns, netns and utsns "host" (deploy/workspace/containers/containers.conf), so it needs neither.
setns with nstype 0 ("any type") stays allowed: podman needs it, and the only cgroup and network namespaces a machine can
name are its own, which it cannot join (its owner is the machine's user namespace, not one of the agent's).
Everything else is as in the pinned profile. Without the flag the output is the pinned profile, byte for byte.

Input: containers/container-libs, tag common/v0.66.0, common/pkg/seccomp/seccomp.json
(sha256 886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75; the same bytes as
Ubuntu 26.04's /usr/share/containers/seccomp.json), committed beside this file as podman-default.json.
Output is deterministic. Derived from containers/container-libs, Apache-2.0 (the license text is the LICENSE file
beside this one); the changes are listed below.
"""
import hashlib
import json
import sys

PINNED = "886ae167646b7e5db381ecf7c31e6de720a8e8da15cf3202fe1f67f424af2b75"
EPERM, ENOSYS = 1, 38
CLONE_NEWUSER = 0x10000000
CLONE_NEWCGROUP = 0x02000000
CLONE_NEWNET = 0x40000000

# Answer "not permitted" (EPERM), whatever capabilities the container holds.
DENIED = sorted([
    "setns", "bpf", "userfaultfd", "keyctl", "add_key", "request_key", "perf_event_open",
    "mount", "umount", "umount2", "fsopen", "fsconfig", "fsmount", "fspick", "open_tree",
    "move_mount", "mount_setattr", "pivot_root", "open_by_handle_at",
])
# Allowed only when the flags argument (index 0 on amd64 and arm64) has no CLONE_NEWUSER; EPERM when it has.
FILTERED = ["clone", "unshare"]
# "Not implemented", so glibc falls back to clone, whose flags can be filtered.
NOT_IMPLEMENTED = ["clone3"]
# Allowed in a machine's profile (--machine) whatever the capabilities: they act only in namespaces the machine's own user made.
MACHINE_ALLOWED = ["mount", "pivot_root", "umount2"]
# In a machine's profile, allowed unless they would make or join a cgroup or network namespace (flags: clone and unshare's
# argument 0, setns's argument 1).
MACHINE_NO_NEW = [(["clone", "unshare"], 0), (["setns"], 1)]
MACHINE_REFUSED_NAMESPACES = [(CLONE_NEWCGROUP, "cgroup"), (CLONE_NEWNET, "network")]
# Never listed, so they get the default action (ENOSYS), as in Podman's default.
UNLISTED = ["io_uring_setup", "io_uring_enter", "io_uring_register"]
ARCHES = {"SCMP_ARCH_X86_64", "SCMP_ARCH_AARCH64"}
# The rules that apply only to architectures the profile no longer lists are dropped.
KEPT_ARCHES = {"amd64", "x32", "x86", "arm", "arm64"}

args = sys.argv[1:]
machine = args[:1] == ["--machine"]
if machine:
    args = args[1:]
if len(args) != 1:
    sys.exit("usage: make-profile.py [--machine] podman-default.json")
raw = open(args[0], "rb").read()
if hashlib.sha256(raw).hexdigest() != PINNED:
    sys.exit("not the pinned containers-common v0.66.0 profile")
profile = json.loads(raw)

profile["archMap"] = [a for a in profile["archMap"] if a["architecture"] in ARCHES]
removed = set(DENIED + FILTERED + NOT_IMPLEMENTED + UNLISTED)
rules = []
for rule in profile["syscalls"]:
    only = (rule.get("includes") or {}).get("arches")
    if only and not set(only) & KEPT_ARCHES:
        continue
    rule["names"] = [n for n in rule["names"] if n not in removed]
    if rule["names"]:
        rules.append(rule)
rules.append({"names": [n for n in DENIED if not (machine and (n in MACHINE_ALLOWED or n == "setns"))], "action": "SCMP_ACT_ERRNO",
              "errnoRet": EPERM, "args": [], "comment": "meshstead: refused whatever the capabilities"})
if machine:
    rules.append({"names": MACHINE_ALLOWED, "action": "SCMP_ACT_ALLOW", "args": [],
                  "comment": "meshstead machine: mounts in namespaces of its own"})
    both = CLONE_NEWCGROUP | CLONE_NEWNET
    for names, index in MACHINE_NO_NEW:
        rules.append({"names": names, "action": "SCMP_ACT_ALLOW",
                      "args": [{"index": index, "value": both, "valueTwo": 0, "op": "SCMP_CMP_MASKED_EQ"}],
                      "comment": "meshstead machine: allowed without a new cgroup or network namespace"})
        for flag, kind in MACHINE_REFUSED_NAMESPACES:
            rules.append({"names": names, "action": "SCMP_ACT_ERRNO", "errnoRet": EPERM,
                          "args": [{"index": index, "value": flag, "valueTwo": flag, "op": "SCMP_CMP_MASKED_EQ"}],
                          "comment": f"meshstead machine: no {kind} namespace"})
else:
    rules.append({"names": FILTERED, "action": "SCMP_ACT_ALLOW",
                  "args": [{"index": 0, "value": CLONE_NEWUSER, "valueTwo": 0, "op": "SCMP_CMP_MASKED_EQ"}],
                  "comment": "meshstead: allowed without CLONE_NEWUSER"})
    rules.append({"names": FILTERED, "action": "SCMP_ACT_ERRNO", "errnoRet": EPERM,
                  "args": [{"index": 0, "value": CLONE_NEWUSER, "valueTwo": CLONE_NEWUSER, "op": "SCMP_CMP_MASKED_EQ"}],
                  "comment": "meshstead: no new user namespace"})
rules.append({"names": NOT_IMPLEMENTED, "action": "SCMP_ACT_ERRNO", "errnoRet": ENOSYS, "args": [],
              "comment": "meshstead: glibc falls back to clone"})
profile["syscalls"] = rules
sys.stdout.write(json.dumps(profile, indent=2) + "\n")
