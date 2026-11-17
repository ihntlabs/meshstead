# Dev workspaces: probe results for H1 (DP1) and H3 (DP5)

Run on APPSVR2 (10.0.0.11) on 2026-11-17 between 01:44 and 01:52 EST, as the login user `jeff` with passwordless
`sudo`, under Jeff's go for H1 and H3 only. H2 and H6 were not run. Nothing touched the porchlight compose stack, its
volumes, Postgres or networks, the sandbox user, its Podman storage, or `/srv/porchlight`. The probe plan is the
host-change table in `2026-11-17-dev-workspaces-reconciliation.md` (H1, H3) and its DP1 and DP5 rows.

Output is verbatim except where cut with "…" (snapd loop devices, long debug lines). `run` is a wrapper that echoes
the command and appends `[rc=N]`.

## 1. Results in one place

| Question | Answer |
|---|---|
| Does an XFS loop file mounted with `prjquota` work on this host? | **Yes.** `mkfs.xfs` on a sparse 8 GB file, `mount -o loop,prjquota`; project accounting and enforcement ON |
| Does rootless Podman accept a size option on that XFS mount? | **No, both refused.** Volume: `volume options size and inodes not supported. Filesystem does not support Project Quota`. Container: `storage options overlay.size and overlay.inodes not supported. Filesystem does not support Project Quota: failed to mknod …/overlay/backingFsBlockDev.tmp: operation not permitted` |
| Can a root helper cap a rootless volume directory? | **Yes.** `xfs_quota project -s` + `limit -p bhard=100m ihard=10000`: inside the container `df -h /w` shows `100M`, `dd` stops at 100 MiB with `No space left on device`; the inode limit stops `touch` at file 9998; a subdirectory made in the container inherits the project |
| Can a root helper cap a rootless container's writable layer? | **Yes, if the project is set on the whole layer directory** (`overlay/<id>/`, holding `diff` and `work`) before first start: `df -h /` shows `50M`, `dd` stops at 49 MiB. Set on `diff` alone, the container does not start: `creating /etc/mtab symlink: invalid cross-device link` |
| Does C4.3's "XFS with `prjquota`" hold? | **Yes, as the filesystem choice.** The quotas on it come only from a root helper setting project ids (W2), never from Podman's `--storage-opt size` or `volume create --opt o=size`, rootless |
| Is `runsc` in the distribution's repositories? | **Yes.** `runsc 0.0~20240729.0-7` from `resolute/universe` |
| Is gVisor usable rootless on this host? | **No, not for workspaces.** It starts only with `--runtime-flag ignore-cgroups --runtime-flag network=none` on the default `systrap` platform, which drops every cgroup limit (`--memory 256m` not enforced: 600 MB allocated). The sentry panics (`assertTaskGoroutine`) on multi-process work: 10 of 10 runs failed for 20 `spawnSync("true")` calls and for `echo; node; npm --version; pip --version`. `ptrace` panics; `kvm` is refused (`/dev/kvm` permission denied) |
| Start-time cost of gVisor versus runc | **None measurable for `true`** (runc 292-337 ms, gVisor 301-345 ms, 5 runs each); **about +50 ms for `node -e 1+1`** (runc 307-357 ms, gVisor 374-381 ms) |

## 2. Host state before

```
$ date -Is; df -h /
2026-11-17T01:44:53-05:00
Filesystem      Size  Used Avail Use% Mounted on
/dev/nvme0n1p2  937G  693G  197G  78% /
$ losetup -a | grep -v snapd
/dev/loop31: []: (/var/lib/incus/disks/taos.img)
$ mount | grep -i xfs
(nothing)
$ dpkg -l | grep -E 'xfsprogs|runsc'
(nothing)
$ lsmod | grep -w xfs; grep -w xfs /proc/filesystems
(nothing)
$ podman ps -a
CONTAINER ID  IMAGE       COMMAND     CREATED     STATUS      PORTS       NAMES
$ podman volume ls
DRIVER      VOLUME NAME
$ podman images
REPOSITORY                           TAG             IMAGE ID      CREATED       SIZE
localhost/meshstead-sandbox-runtime  test            3d59ac739d54  5 days ago    380 MB
<none>                               <none>          52612f700172  5 days ago    380 MB
docker.io/library/node               24-trixie-slim  acc4f266fe18  5 days ago    239 MB
<none>                               <none>          c8b5e02b208a  5 days ago    439 MB
docker.io/library/alpine             latest          3ea06e4cb95e  11 days ago   8.73 MB
docker.io/library/debian             bookworm-slim   43f84a0b210f  12 days ago   78 MB
docker.io/library/debian             trixie-slim     596c6d80c879  12 days ago   81.3 MB
docker.io/library/alpine             3.20            bf8527eb54c3  7 months ago  8.1 MB
$ ls /etc/containers/; ls ~/.config/containers/
policy.json  registries.conf  registries.conf.d  systemd
ls: cannot access '/home/jeff/.config/containers/': No such file or directory
$ apt-cache policy xfsprogs runsc
xfsprogs:  Installed: (none)  Candidate: 6.18.0-3          500 http://us.archive.ubuntu.com/ubuntu resolute/main amd64 Packages
runsc:     Installed: (none)  Candidate: 0.0~20240729.0-7  500 http://us.archive.ubuntu.com/ubuntu resolute/universe amd64 Packages
$ apt-get -s install xfsprogs runsc | grep -E '^Inst|^Conf'
Inst runsc (0.0~20240729.0-7 Ubuntu:26.04/resolute [amd64])
Inst xfsprogs (6.18.0-3 Ubuntu:26.04/resolute [amd64])
Conf runsc (0.0~20240729.0-7 Ubuntu:26.04/resolute [amd64])
Conf xfsprogs (6.18.0-3 Ubuntu:26.04/resolute [amd64])
```

Free space was 197 GB (78 %), not the 217 GB (76 %) in the reconciliation. `/run/user/1000/runsc` did not exist.

## 3. The two packages

```
$ sudo DEBIAN_FRONTEND=noninteractive apt-get install -y xfsprogs
Get:1 http://us.archive.ubuntu.com/ubuntu resolute/main amd64 xfsprogs amd64 6.18.0-3 [1,106 kB]
…
Setting up xfsprogs (6.18.0-3)…
update-initramfs: deferring update (trigger activated)
Created symlink '/etc/systemd/system/system.slice.wants/system-xfs_scrub.slice' → '/usr/lib/systemd/system/system-xfs_scrub.slice'.
Unit /usr/lib/systemd/system/system-xfs_scrub.slice is added as a dependency to a non-existent unit system.slice.
Created symlink '/etc/systemd/system/timers.target.wants/xfs_scrub_all.timer' → '/usr/lib/systemd/system/xfs_scrub_all.timer'.
Processing triggers for libc-bin (2.43-2ubuntu2.7)…
Processing triggers for man-db (2.13.1-1build1)…
Processing triggers for dracut (110-11ubuntu0.1)…
update-initramfs: Generating /boot/initrd.img-7.0.0-43-generic
rc=0
$ systemctl list-timers xfs_scrub_all.timer
NEXT                          LEFT LAST PASSED UNIT                ACTIVATES
Sun 2026-11-22 03:10:15 EST 5 days -         - xfs_scrub_all.timer xfs_scrub_all.service
```

I did not run an install of `runsc`. While the H1 probe was running, `runsc` was installed by another command; the
apt and dpkg logs show it, and the controller relayed that Jeff reports installing both packages. I can only state
what the logs show: I ran the `xfsprogs` install (01:45:06, `-y`); the `runsc` install (01:46:09, no `-y`) was not
mine, and I cannot tell from the host who typed it beyond the uid.

```
$ grep -E ' install (xfsprogs|runsc)' /var/log/dpkg.log
2026-11-17 01:45:06 install xfsprogs:amd64 <none> 6.18.0-3
2026-11-17 01:46:09 install runsc:amd64 <none> 0.0~20240729.0-7
$ grep -A4 -E 'runsc|xfsprogs' /var/log/apt/history.log
Start-Date: 2026-11-17  01:45:06
Commandline: apt-get install -y xfsprogs
Requested-By: jeff (1000)
Install: xfsprogs:amd64 (6.18.0-3)
End-Date: 2026-11-17  01:45:20

Start-Date: 2026-11-17  01:46:09
Commandline: apt-get install runsc
Requested-By: jeff (1000)
Install: runsc:amd64 (0.0~20240729.0-7)
End-Date: 2026-11-17  01:46:09
$ dpkg -l | grep -E 'xfsprogs|runsc'
ii  runsc     0.0~20240729.0-7   amd64   gVisor container sandbox runtime
ii  xfsprogs  6.18.0-3           amd64   Utilities for managing the XFS filesystem
$ apt-cache policy runsc xfsprogs
runsc:
  Installed: 0.0~20240729.0-7
 *** 0.0~20240729.0-7 500
        500 http://us.archive.ubuntu.com/ubuntu resolute/universe amd64 Packages
        100 /var/lib/dpkg/status
xfsprogs:
  Installed: 6.18.0-3
 *** 6.18.0-3 500
        500 http://us.archive.ubuntu.com/ubuntu resolute/main amd64 Packages
        100 /var/lib/dpkg/status
$ dpkg -L runsc
/usr/bin/runsc
/usr/share/doc/runsc/changelog.Debian.gz
/usr/share/doc/runsc/copyright
$ runsc --version
runsc version 0.0~20240729.0
spec: 1.2.1
$ systemctl list-unit-files | grep -iE 'runsc|gvisor|xfs'
xfs_scrub@.service … static        (and xfs_scrub_all, _fail, _media, _media_fail: static)
system-xfs_scrub.slice     enabled  enabled
xfs_scrub_all.timer        enabled  enabled
```

`runsc` adds one binary and no unit, daemon or config. `xfsprogs` adds the XFS tools, enables
`xfs_scrub_all.timer` (weekly; it scrubs mounted XFS filesystems, of which the host has none) and its slice, and its
dracut trigger regenerated `/boot/initrd.img-7.0.0-43-generic` (01:45:20). Both stay installed (controller's
instruction). Removal, if wanted: `sudo apt-get remove -y runsc xfsprogs` (xfsprogs' removal runs the initramfs
trigger again and removes the two symlinks).

## 4. H1 / DP1: XFS project quotas under rootless Podman

### Set-up (adapted: the loop file is sparse and in the login user's home, not `fallocate` in `/var/tmp`)

```
$ truncate -s 8G ~/dws-probe-xfs.img
$ ls -ls --block-size=1M ~/dws-probe-xfs.img
0 -rw-rw-r-- 1 jeff jeff 8192 Nov 17 01:45 /home/jeff/dws-probe-xfs.img
$ sudo mkfs.xfs -q ~/dws-probe-xfs.img
$ sudo mkdir /mnt/dws-probe-xfs
$ sudo mount -o loop,prjquota ~/dws-probe-xfs.img /mnt/dws-probe-xfs
$ findmnt -o TARGET,SOURCE,FSTYPE,OPTIONS /mnt/dws-probe-xfs
TARGET             SOURCE      FSTYPE OPTIONS
/mnt/dws-probe-xfs /dev/loop25 xfs    rw,relatime,inode64,logbufs=8,logbsize=32k,prjquota
$ losetup -a | grep dws
/dev/loop25: []: (/home/jeff/dws-probe-xfs.img)
$ sudo install -d -o jeff -g jeff /mnt/dws-probe-xfs/s
$ sudo xfs_quota -x -c state /mnt/dws-probe-xfs
…
Project quota state on /mnt/dws-probe-xfs (/dev/loop25)
  Accounting: ON
  Enforcement: ON
  Inode: #131 (1 blocks, 1 extents)
Blocks grace time: [7 days]
…
$ df -h /mnt/dws-probe-xfs; du -sh --apparent-size ~/dws-probe-xfs.img; du -sh ~/dws-probe-xfs.img
/dev/loop25     8.0G  188M  7.8G   3% /mnt/dws-probe-xfs
8.0G	/home/jeff/dws-probe-xfs.img
65M	/home/jeff/dws-probe-xfs.img
```

The throwaway store (adapted: its own `--tmpdir` and an explicit driver, so it shares nothing with the real store):

```
R="--root /mnt/dws-probe-xfs/s/root --runroot /run/user/1000/dws-probe/run --tmpdir /run/user/1000/dws-probe/tmp --storage-driver overlay"
$ podman $R info --format "graphRoot=… runRoot=… volumePath=… driver=… backingFs=… dbBackend=…"
graphRoot=/mnt/dws-probe-xfs/s/root runRoot=/run/user/1000/dws-probe/run volumePath=/mnt/dws-probe-xfs/s/root/volumes driver=overlay backingFs=xfs dbBackend=sqlite
$ podman save localhost/meshstead-sandbox-runtime:test | podman $R load
…
Loaded image: localhost/meshstead-sandbox-runtime:test
$ podman save docker.io/library/node:24-trixie-slim | podman $R load
…
Loaded image: docker.io/library/node:24-trixie-slim
```

`IMG=localhost/meshstead-sandbox-runtime:test` (Debian 13, runs as `uid=10001(agent)`, has `node`, `npm`, `python3`,
`pip`). Every run used `--network none`.

### (a) Size options, rootless, on XFS with `prjquota`

```
$ podman $R volume create --opt o=size=100m q1
Error: volume options size and inodes not supported. Filesystem does not support Project Quota
[rc=125]
$ podman $R run --rm --network none --storage-opt size=200M $IMG sh -c "df -h /; dd if=/dev/zero of=/f bs=1M count=300; echo dd_rc=\$?; df -h /"
Error: configure storage: storage options overlay.size and overlay.inodes not supported. Filesystem does not support Project Quota: failed to mknod /mnt/dws-probe-xfs/s/root/overlay/backingFsBlockDev.tmp: operation not permitted
[rc=125]
```

On ext4 (the reconciliation's DP1 rootless part) the container error was `only supported for backingFS XFS. Found
extfs`; on XFS it gets past that check and fails on the `mknod` of the block device node it needs for
`quotactl`, which a rootless user cannot make. The volume message is the same on both. An unlimited volume, for
comparison (created implicitly by `-v q1:/w`):

```
$ podman $R run --rm --network none -v q1:/w $IMG sh -c "df -h /w; dd if=/dev/zero of=/w/f bs=1M count=200; echo dd_rc=\$?; ls -l /w/f; df -h /w"
/dev/loop25     8.0G  1.1G  7.0G  13% /w
209715200 bytes (210 MB, 200 MiB) copied, 0.511766 s, 410 MB/s
dd_rc=0
-rw-r--r-- 1 agent agent 209715200 Nov 17 06:46 /w/f
/dev/loop25     8.0G  1.1G  6.9G  14% /w
```

### (b) A root helper caps a volume directory

```
$ podman $R volume create q2
q2
d=/mnt/dws-probe-xfs/s/root/volumes/q2/_data
$ ls -ld $d
drwxr-xr-x 2 jeff jeff 6 Nov 17 01:46 /mnt/dws-probe-xfs/s/root/volumes/q2/_data
$ sudo xfs_quota -x -c "project -s -p $d 4242" -c "limit -p bhard=100m ihard=10000 4242" /mnt/dws-probe-xfs
Setting up project 4242 (path /mnt/dws-probe-xfs/s/root/volumes/q2/_data)...
Processed 1 (/etc/projects and cmdline) paths for project 4242 with recursion depth infinite (-1).
[rc=0]
$ sudo xfs_io -c lsattr -c stat $d | grep -iE 'projid|xflags|-P'
--------P-------X /mnt/dws-probe-xfs/s/root/volumes/q2/_data
fsxattr.xflags = 0x80000200 [--------P-------X]
fsxattr.projid = 4242
$ podman $R run --rm --network none -v q2:/w $IMG sh -c "df -h /w; df -i /w; dd if=/dev/zero of=/w/f bs=1M count=200; echo dd_rc=\$?; ls -l /w/f; df -h /w"
Filesystem      Size  Used Avail Use% Mounted on
/dev/loop25     100M     0  100M   0% /w
Filesystem     Inodes IUsed IFree IUse% Mounted on
/dev/loop25     10000     1  9999    1% /w
dd: error writing '/w/f': No space left on device
101+0 records in
100+0 records out
104857600 bytes (105 MB, 100 MiB) copied, 0.42931 s, 244 MB/s
dd_rc=1
-rw-r--r-- 1 agent agent 104857600 Nov 17 06:46 /w/f
Filesystem      Size  Used Avail Use% Mounted on
/dev/loop25     100M  100M     0 100% /w
```

The inode flood (12 000 empty files against `ihard=10000`):

```
$ podman $R run --rm --network none -v q2:/w $IMG sh -c "rm -f /w/f; mkdir /w/many; i=0; while [ \$i -lt 12000 ]; do : > /w/many/\$i || …; i=\$((i+1)); done; df -i /w"
sh: 1: cannot create /w/many/9998: No space left on device
[rc=2]
```

A subdirectory made inside the container is in the same project (the `P`, project-inherit, flag):

```
$ podman $R run --rm --network none -v q2:/w $IMG sh -c "rm -rf /w/many; mkdir /w/sub; dd if=/dev/zero of=/w/sub/g bs=1M count=150 2>&1 | tail -2; echo dd_rc=\$?"
100+0 records out
104857600 bytes (105 MB, 100 MiB) copied, 0.405727 s, 258 MB/s
```

(`dd_rc` there is `tail`'s; the 100 MiB stop is the limit.) Moving the volume mount itself from inside fails
(`mv: cannot move '/w' to '/w2': Device or resource busy`). Whether container root can clear the project id was not
probed: the image has no `chattr` or `xfs_io` (`sh: 1: chattr: not found`).

### (b2) A root helper caps a container's writable layer

Project set on the overlay `diff` directory only, after `podman create`:

```
UpperDir=/mnt/dws-probe-xfs/s/root/overlay/f62c668c…/diff
$ sudo xfs_quota -x -c "project -s -p $UpperDir 4243" -c "limit -p bhard=50m ihard=5000 4243" /mnt/dws-probe-xfs
$ podman $R start -a dws-probe-c1
Error: unable to start container 7b4ce9f1…: creating /etc/mtab symlink: invalid cross-device link
[rc=125]
```

Project set on the whole layer directory (`diff`, `work`, `merged`, `link`, `lower`), after `podman create` and
before first start, container user `0:0`:

```
LayerDir=/mnt/dws-probe-xfs/s/root/overlay/5b2a06c8…
$ sudo xfs_quota -x -c "project -s -p $LayerDir 4245" -c "limit -p bhard=50m ihard=5000 4245" /mnt/dws-probe-xfs
$ podman $R start -a dws-probe-c3
Filesystem      Size  Used Avail Use% Mounted on
overlay          50M  8.0K   50M   1% /
copy-up-ok
dd: error writing '/f': No space left on device
50+0 records in
49+0 records out
51576832 bytes (52 MB, 49 MiB) copied, 0.0365611 s, 1.4 GB/s
dd_rc=1
Filesystem      Size  Used Avail Use% Mounted on
overlay          50M   50M  824K  99% /
```

(An earlier run of the same as uid 10001 only showed `df` at `50M` and `Permission denied` writing `/f` and
`/etc/x`, the image's own permissions.)

### (c) The project quota report

After (b) and after (b2):

```
$ sudo xfs_quota -x -c "report -p -b -i -h" /mnt/dws-probe-xfs
Project quota on /mnt/dws-probe-xfs (/dev/loop25)
                        Blocks                            Inodes
Project ID   Used   Soft   Hard Warn/Grace     Used   Soft   Hard Warn/Grace
---------- --------------------------------- ---------------------------------
#0         733.4M      0      0  00 [------]  14.9k      0      0  00 [------]
#4242        100M      0   100M  00 [------]      2      0    10k  00 [------]
…(after the inode flood)
#4242        328K      0   100M  00 [------]    10k      0    10k  00 [------]
…(after the layer runs)
#0         733.4M      0      0  00 [------]  14.9k      0      0  00 [------]
#4242           0      0   100M  00 [------]      1      0    10k  00 [------]
#4243           0      0    50M  00 [------]      0      0     5k  00 [------]
#4244           0      0    50M  00 [------]      0      0     5k  00 [------]
#4245       49.2M      0    50M  00 [------]     14      0     5k  00 [------]
```

No `/etc/projects` or `/etc/projid` was written (`ls: cannot access '/etc/projects': No such file or directory`).

### What H1 settles

- C4.3 holds as a filesystem choice: an XFS loop file with `prjquota` mounts and enforces on this kernel.
- Rootless Podman refuses both size options on XFS too, for a different reason than on ext4 (no `mknod`). The quota
  design therefore cannot use `--storage-opt size` or `volume create --opt o=size` with the rootless sandbox. It needs
  the root helper (W2) to assign a project id and limits to each workspace volume directory, and, if the container
  layer is capped, to the whole `overlay/<id>/` directory after `create` and before the first start. Setting it on
  `diff` alone breaks the container start (`EXDEV`).
- Inside the container the cap reads as the filesystem size (`df` shows `100M` / `50M`) and a write past it fails
  with `ENOSPC`; the inode limit works the same way. The admin's numbers can come from `xfs_quota report -p`.
- `fallocate` in the plan is not needed: a sparse file (`truncate`) holds only what is written (65 MB after
  `mkfs`).

## 5. H3 / DP5: gVisor (`runsc`) rootless

All in the same throwaway store, same image, `--network none`. `G="--runtime /usr/bin/runsc --runtime-flag
ignore-cgroups --runtime-flag network=none"`.

### Which flags start a container

```
$ podman $R run --rm --network none --runtime /usr/bin/runsc $IMG echo hello
Error: OCI runtime error: /usr/bin/runsc: creating container: systemd error: Access denied as the requested operation requires interactive authentication. However, interactive authentication has not been enabled by the calling program.
[rc=126]
$ podman $R run --rm --network none --runtime /usr/bin/runsc --runtime-flag ignore-cgroups $IMG echo hello
starting container: setting up network: creating interfaces from net namespace "/proc/3115449/ns/net": cannot run with network enabled in root network namespace
Error: `/usr/bin/runsc --ignore-cgroups start dae4f2eb…` failed: exit status 128
[rc=126]
  (the same error with --runtime-flag platform=systrap and with platform=ptrace)
$ podman $R run --rm --network none --runtime /usr/bin/runsc --runtime-flag rootless --runtime-flag ignore-cgroups $IMG echo hello
Error: OCI runtime error: /usr/bin/runsc: Rootless mode not supported with "create"
[rc=126]
$ podman $R --cgroup-manager cgroupfs run --rm --network none --runtime /usr/bin/runsc --runtime-flag network=none $IMG echo hello-cgroupfs
Error: /usr/bin/runsc: creating container: cannot set up cgroup for root: configuring cgroup: open /sys/fs/cgroup/cgroup.subtree_control: permission denied: OCI permission denied
[rc=126]
$ podman $R run --rm --network none --runtime /usr/bin/runsc --runtime-flag network=none $IMG echo hello-systemd
Error: OCI runtime error: /usr/bin/runsc: creating container: systemd error: Access denied as the requested operation requires interactive authentication. …
[rc=126]
$ podman $R run --rm --network none $G $IMG sh -c "echo hello; uname -a; dmesg 2>&1 | head -3"
hello
Linux 7eb377f3bafa 4.4.0 #1 SMP Sun Jan 10 15:06:54 PST 2016 x86_64 GNU/Linux
[    0.000000] Starting gVisor...
[    0.230561] Searching for needles in stacks...
[    0.275244] Granting licence to kill(2)...
[rc=0]
$ podman $R run --rm --network none $G --runtime-flag platform=ptrace … $IMG echo hello-ptrace
[rc=2]
  debug log: panic: ptrace set regs failed: no such process
$ podman $R run --rm --network none $G --runtime-flag platform=kvm $IMG echo hello-kvm
Error: /usr/bin/runsc: creating container: cannot create sandbox: cannot create sandbox process: opening device file for platform "kvm": error opening KVM device file (/dev/kvm): permission denied: OCI permission denied
$ ls -l /dev/kvm; getfacl -p /dev/kvm | grep -v '^#'; id -nG
crw-rw----+ 1 root kvm 10, 232 Nov 11 18:52 /dev/kvm
user::rw-   user:gdm-greeter:rw-   group::rw-   mask::rw-   other::---
jeff adm cdrom sudo dip plugdev users lpadmin lxd docker
```

The only working shape: `podman run --network none --runtime /usr/bin/runsc --runtime-flag ignore-cgroups
--runtime-flag network=none` (platform `systrap`, the default). Every cgroup-using path fails rootless: the systemd
path asks the system bus (polkit, interactive), cgroupfs cannot write the root `cgroup.subtree_control`.

### Limits with `ignore-cgroups`

```
$ podman $R run --rm --network none --memory 256m --pids-limit 100 $G $IMG sh -c 'head -1 /proc/meminfo; cat /sys/fs/cgroup/memory.max; cat /sys/fs/cgroup/pids.max'
MemTotal:       29870624 kB
cat: /sys/fs/cgroup/memory.max: No such file or directory
cat: /sys/fs/cgroup/pids.max: No such file or directory
### --memory 256m, node allocates 600 MB in 10 MB buffers
-- runc
[rc=137]
-- gvisor
allocated 600 MB
[rc=0]
### --pids-limit 50, node spawns 200 `sleep 3`
-- runc
spawn ok 200 error events 157
[rc=0]
-- gvisor
[rc=2]          (sentry panic, below)
```

`--memory` is accepted and not enforced under gVisor; the guest sees the host's 28.5 GiB.

### Workloads

Single commands work:

```
$ podman $R run --rm --network none $G $IMG node -e 'console.log(process.version)'
v24.22.3
$ … node -e 'const os=require("os"); console.log(os.cpus().length+" cpus", (os.totalmem()/2**30).toFixed(1)+" GiB")'
24 cpus 28.5 GiB
$ … npm --version
11.19.1
$ … sh -c 'python3 --version; pip --version'
Python 3.13.5
pip 25.1.1 from /usr/lib/python3/dist-packages/pip (python 3.13)
$ … id
uid=10001(agent) gid=10001(agent) groups=10001(agent)
$ … sh -c 'unshare -U true; echo "unshare rc=$?"; echo after'
unshare rc=0
after
$ … sh -c 'grep -E "^(Seccomp|NoNewPrivs|CapEff)" /proc/self/status'
CapEff:	0000000000000000
Seccomp:	0
$ … sh -c 'mount | head -5'
none on / type overlay (rw)
none on /dev type tmpfs (rw,mode=0755)
none on /sys type sysfs (ro,noexec,dentry_cache_limit=1000)
none on /proc type proc (rw,noexec,dentry_cache_limit=1000)
none on /dev/pts type devpts (rw,noexec)
inotify (fs.watch): inotify event ok
loopback TCP on 127.0.0.1: loopback tcp pong
-v q2:/w (the 100 MiB project from H1): none 100M 0 100M 0% /w; dd stopped at 104857600 bytes
```

Work that starts several processes crashes the sentry. Ten runs each:

```
workload A under gVisor: ok=9 failed=1
workload B under gVisor: ok=0 failed=10
workload C under gVisor: ok=0 failed=10
workload A under runc:   ok=10 failed=0
workload B under runc:   ok=10 failed=0
workload C under runc:   ok=10 failed=0
workload A: echo hi > /tmp/f; rm -f /tmp/f; echo ok
workload B: node -e 'const {spawnSync}=require("child_process"); for(let i=0;i<20;i++) spawnSync("true"); console.log("ok")'
workload C: echo hello; node -e "console.log(process.version)"; npm --version; pip --version; echo ok
```

Workload C under gVisor with the debug log:

```
hello
v24.22.3
[rc=2]
D1117 01:51:08.183375  3167951 task_acct.go:138] [   9:  15] Set thread name to "SignalInspector"
panic: running on goroutine 0 (task goroutine for kernel.Task 0xc000575508 is 824641065344)

goroutine 87 gp=0xc000701340 m=24 mp=0xc000900008 [running]:
panic({0x11295c0?, 0xc0003c4ad0?})
	runtime/panic.go:802 +0x168 fp=0xc00090ee58 sp=0xc00090eda8 pc=0x47fd88
gvisor.dev/gvisor/pkg/sentry/kernel.(*Task).assertTaskGoroutine(0xc000575508)
	gvisor.dev/gvisor/pkg/sentry/kernel/task_run.go:362 +0xd4 fp=0xc00090eec8 sp=0xc00090ee58 pc=0xa61b74
```

The same panic is in the logs of the failed `rm` on a bind volume and of both `spawn` runs. The debug logs also
show `Unsupported syscall rseq(…)` on every run (gVisor says it is safe to ignore). The panic's root cause was not
investigated; it was seen only with this 2024-07 build on this kernel (7.0.0-43).

### Start time, 5 runs each, same store, same image, `--network none`

```
runc   run 1: 315 ms   run 2: 337 ms   run 3: 292 ms   run 4: 304 ms   run 5: 299 ms     (command: true)
gvisor run 1: 301 ms   run 2: 308 ms   run 3: 345 ms   run 4: 312 ms   run 5: 328 ms
runc   node 1: 325 ms  node 2: 357 ms  node 3: 344 ms  node 4: 320 ms  node 5: 307 ms    (command: node -e 1+1)
gvisor node 1: 381 ms  node 2: 376 ms  node 3: 377 ms  node 4: 377 ms  node 5: 374 ms
in-container work, 200 MB write+read and 2000 small files on the container layer: runc work_ms=257, gvisor work_ms=157
```

Wall time of the whole `podman run --rm`, measured from the host shell.

### Not run

The seal suite and a timed `npm install` and build under gVisor (the plan's H3 line): the seal suite was not
available in this probe, and `network=none` was required to start at all, so `npm install` from a registry could
not run. Neither changes the result: the runtime crashes on multi-process work before either would matter.

### What H3 settles

- `runsc` is in Ubuntu 26.04's `universe` (0.0~20240729.0-7); no third-party repository is needed to install it.
- Rootless on this host it is **not usable for workspaces**: it runs only without cgroups (so no memory or pids
  limit, the floor C6.3 relies on) and without its own network stack, and its sentry panics on ordinary
  multi-process work (`node` spawning children, a shell running `node`, `npm` and `pip` in turn).
- Start time is not the obstacle: about the same as runc for `true`, about 50 ms more for `node`.
- W4's gVisor option would need, at least, a newer `runsc` than the distribution's and a cgroup path that works
  for a rootless caller, or a rootful runtime, before it is worth probing again. `kvm` would also need the
  sandbox user given access to `/dev/kvm`.

## 6. Rollback and its verification

```
$ podman $R ps -a --format '{{.Names}}'; podman $R volume ls -q; podman $R images --format '{{.Repository}}:{{.Tag}}'
q1
q2
localhost/meshstead-sandbox-runtime:test
docker.io/library/node:24-trixie-slim
$ podman $R rm -af
[rc=0]
$ podman $R volume rm -af
q1
q2
$ podman $R rmi -af
Untagged: localhost/meshstead-sandbox-runtime:test
Untagged: docker.io/library/node:24-trixie-slim
Deleted: 3d59ac739d54…
Deleted: acc4f266fe18…
$ podman $R ps -aq | wc -l; podman $R volume ls -q | wc -l; podman $R images -q | wc -l
0
0
0
$ podman $R unshare rm -rf /mnt/dws-probe-xfs/s
rm: cannot remove '/mnt/dws-probe-xfs/s/root/overlay': Device or resource busy
[rc=1]
$ rm -rf /run/user/1000/dws-probe
$ rmdir /run/user/1000/runsc          (made by runsc during the probe; empty)
$ sudo umount /mnt/dws-probe-xfs
[rc=0]
$ sudo rmdir /mnt/dws-probe-xfs
$ rm ~/dws-probe-xfs.img
$ sudo modprobe -r xfs                (the probe loaded it; not loaded before)
[rc=0]
```

`podman system reset` was not used, to avoid any chance of it touching user-level paths it shares with the real
store; deleting by name was enough. The `rm -rf` inside the store failed on the overlay
driver's own mount, so the remaining store files went with the filesystem: the `umount`, the deleted image and the
successful `modprobe -r xfs` (which fails while any XFS superblock is alive in any mount namespace) show nothing is
left of it.

```
$ losetup -a | grep -v snapd
/dev/loop31: []: (/var/lib/incus/disks/taos.img)
$ losetup -a | grep -c dws
0
$ mount | grep -iE 'xfs|dws'
(nothing) [rc=1]
$ findmnt -t xfs
(nothing)
$ findmnt /mnt/dws-probe-xfs
[rc=1]
$ ls -ld /mnt/dws-probe-xfs ~/dws-probe-xfs.img /run/user/1000/dws-probe /run/user/1000/runsc
ls: cannot access '/mnt/dws-probe-xfs': No such file or directory
ls: cannot access '/home/jeff/dws-probe-xfs.img': No such file or directory
ls: cannot access '/run/user/1000/dws-probe': No such file or directory
ls: cannot access '/run/user/1000/runsc': No such file or directory
$ lsmod | grep -w xfs
[rc=1]
$ ls -l /etc/projects /etc/projid
ls: cannot access '/etc/projects': No such file or directory
ls: cannot access '/etc/projid': No such file or directory
$ grep -l dws /proc/*/mountinfo          (as jeff; includes both rootless pause processes)
(nothing)
$ ps -u jeff -o args | grep -E 'dws-probe|runsc' | grep -v grep
(only the rollback shell itself)
$ df -h /
/dev/nvme0n1p2  937G  696G  194G  79% /
$ docker ps --format '{{.Names}} {{.Status}}' | grep -i porchlight
porchlight-core-1 Up 3 hours (healthy)
porchlight-sandbox-1 Up 3 hours (healthy)
porchlight-postgres-1 Up 5 days (healthy)
```

The login user's real store: `podman images` is identical to before. `podman ps -a` and `podman volume ls` were not
empty afterwards, because a Meshstead test run (`timeout 1500 dotnet test --project tests/Meshstead.Sandbox.Tests`,
started by someone else through `remote-test.sh`) was using that store at the same time:

```
$ podman ps -a
6010edd47667  localhost/meshstead-sandbox-runtime:test  tail -f /dev/null  55 seconds ago  Up 55 seconds  mstest-1ad3c49e-orphan-ws
e8605f2b04eb  localhost/meshstead-sandbox-runtime:test  tail -f /dev/null  8 seconds ago   Up 8 seconds   mstest-3fbfecbb-r-bbd3e29b56ff49a6b0c43d709c65914d
$ podman volume ls
local       mstest-3fbfecbb-r-bbd3e29b56ff49a6b0c43d709c65914d
```

The probe touched the real store only with `podman save` (a read); every probe container, volume and image was in
the throwaway `--root`. The free-space drop (197 GB to 194 GB) is the same concurrent activity; the loop file is
gone. Seen in passing, not caused by the probe: about 850-930 `conmon` processes belonging to `jeff`, all with `-b
/home/jeff/.local/share/containers/storage/overlay-containers/…` (the real store), started from 01:46 onward while
that test run was going.

## 7. Host state left behind

- `xfsprogs 6.18.0-3` (installed by this probe) and `runsc 0.0~20240729.0-7` (installed by Jeff at 01:46:09, not by
  this probe): both stay, per the controller. With xfsprogs: `xfs_scrub_all.timer` and `system-xfs_scrub.slice`
  enabled (symlinks in `/etc/systemd/system/timers.target.wants/` and `system.slice.wants/`), and
  `/boot/initrd.img-7.0.0-43-generic` regenerated at 01:45:20. Removal: `sudo apt-get remove -y runsc xfsprogs`.
- Nothing else: no loop device, mount, mount point, loop file, throwaway store, runroot, runsc state directory,
  `/etc/projects`, or loaded `xfs` module.
